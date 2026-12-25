using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace DspBridge.Tools
{
    /// <summary>
    /// Save enumeration, auto-load / explicit load, and restricted test-save tools.
    ///
    /// Security rules:
    ///  * list_saves  : L0 read-only, menu-capable. Zero thumbnail decoding (readImage=false).
    ///  * load_save   : L1 write-gated, menu-capable cross-frame job surviving EndGame()/GameLoader.
    ///  * save_game   : L1 write-gated, IN-GAME ONLY (must NOT implement IMenuCapableTool).
    ///                  Enforces reserved-name rejection + [Bridge] AllowedSavePrefixes whitelist.
    /// </summary>
    internal static class SaveTools
    {
        private static readonly string[] DefaultAllowedPrefixes =
            { "test_", "qs_", "mh_", "pse_", "mut_", "py_", "rs_", "md_", "_bridge_" };

        private static readonly HashSet<string> ReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            GameSave.LastExit,
            GameSave.AutoSave0,
            GameSave.AutoSave1,
            GameSave.AutoSave2,
            GameSave.AutoSave3,
            GameSave.AutoSaveErrored,
            GameSave.AutoSaveTmp
        };

        private static volatile string[] _allowedPrefixes = DefaultAllowedPrefixes;

        internal static void SetAllowedPrefixes(string csv)
        {
            if (string.IsNullOrWhiteSpace(csv))
            {
                _allowedPrefixes = new string[0];
                return;
            }
            var parts = csv.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<string>(parts.Length);
            for (var i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim();
                if (p.Length > 0) list.Add(p);
            }
            _allowedPrefixes = list.ToArray();
        }

        internal static string[] GetAllowedPrefixes() => _allowedPrefixes;

        internal sealed class SaveEntry
        {
            public string SaveName;
            public string Kind;
            public DateTime SaveTimeUtc;
            public DateTime SaveTimeLocal;
            public long GameTick;
            public long FileSize;
            public string GameVersion = "";
            public string ClusterString = "";
            public bool IsSandboxMode;
            public bool IsPeaceMode;
            public bool Corrupt;
            public bool HasModDsv;
            public bool HasDspCore;
        }

        internal static string ClassifySaveKind(string saveName)
        {
            if (string.Equals(saveName, GameSave.LastExit, StringComparison.OrdinalIgnoreCase))
                return "last_exit";
            if (string.Equals(saveName, GameSave.AutoSaveErrored, StringComparison.OrdinalIgnoreCase))
                return "errored";
            if (string.Equals(saveName, GameSave.AutoSave0, StringComparison.OrdinalIgnoreCase)
                || string.Equals(saveName, GameSave.AutoSave1, StringComparison.OrdinalIgnoreCase)
                || string.Equals(saveName, GameSave.AutoSave2, StringComparison.OrdinalIgnoreCase)
                || string.Equals(saveName, GameSave.AutoSave3, StringComparison.OrdinalIgnoreCase))
                return "autosave";
            return "user";
        }

        internal static bool IsReservedName(string saveName)
        {
            return !string.IsNullOrEmpty(saveName) && ReservedNames.Contains(saveName);
        }

        internal static bool NormalizeSaveName(string raw, out string clean, out string errorCode, out string errorMessage)
        {
            clean = null;
            errorCode = null;
            errorMessage = null;

            if (string.IsNullOrWhiteSpace(raw))
            {
                errorCode = "bad_save_name";
                errorMessage = "存档名不能为空";
                return false;
            }

            var trimmed = raw.Trim();
            if (trimmed.IndexOf('/') >= 0 || trimmed.IndexOf('\\') >= 0 || trimmed.IndexOf("..", StringComparison.Ordinal) >= 0 || trimmed.IndexOf(':') >= 0)
            {
                errorCode = "bad_save_name";
                errorMessage = "存档名不能包含路径分隔符、冒号或 '..'";
                return false;
            }

            if (trimmed.EndsWith(GameSave.saveExt, StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - GameSave.saveExt.Length);
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                errorCode = "bad_save_name";
                errorMessage = "存档名不能为空";
                return false;
            }

            var invalidChars = Path.GetInvalidFileNameChars();
            if (trimmed.IndexOfAny(invalidChars) >= 0)
            {
                errorCode = "bad_save_name";
                errorMessage = "存档名包含非法文件名字符";
                return false;
            }

            var sanitized = CommonUtils.ValidFileName(trimmed);
            if (!string.Equals(sanitized, trimmed, StringComparison.Ordinal))
            {
                errorCode = "bad_save_name";
                errorMessage = "存档名未通过 CommonUtils.ValidFileName 校验（规范化后为 '" + sanitized + "'）";
                return false;
            }

            clean = trimmed;
            return true;
        }

        internal static bool IsPrefixAllowed(string saveName)
        {
            var prefixes = _allowedPrefixes;
            if (prefixes == null || prefixes.Length == 0) return false;
            for (var i = 0; i < prefixes.Length; i++)
            {
                var p = prefixes[i];
                if (!string.IsNullOrEmpty(p) && saveName.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        internal static List<SaveEntry> EnumerateSaves(bool includeErrored)
        {
            var list = new List<SaveEntry>();
            string folder;
            try
            {
                folder = GameConfig.gameSaveFolder;
            }
            catch (Exception)
            {
                return list;
            }

            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                return list;

            var ext = GameSave.saveExt;
            var dirInfo = new DirectoryInfo(folder);
            FileInfo[] files;
            try
            {
                files = dirInfo.GetFiles("*" + ext, SearchOption.TopDirectoryOnly);
            }
            catch (Exception)
            {
                return list;
            }

            foreach (var fi in files)
            {
                var name = fi.Name;
                if (!name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) continue;
                var saveName = name.Substring(0, name.Length - ext.Length);

                // Always exclude the in-progress temp file.
                if (string.Equals(saveName, GameSave.AutoSaveTmp, StringComparison.OrdinalIgnoreCase))
                    continue;

                var kind = ClassifySaveKind(saveName);
                if (kind == "errored" && !includeErrored)
                    continue;

                var entry = new SaveEntry
                {
                    SaveName = saveName,
                    Kind = kind,
                    FileSize = fi.Length,
                    HasModDsv = File.Exists(Path.Combine(folder, saveName + ".moddsv")),
                    HasDspCore = File.Exists(Path.Combine(folder, saveName + ".dspcore"))
                };

                try
                {
                    GameSaveHeader header;
                    GameDesc desc;
                    ClusterPropertyData prop;
                    GameSave.ReadHeaderAndDescAndProperty(saveName, false, out header, out desc, out prop);

                    if (header == null || header.fileSize != fi.Length)
                    {
                        entry.Corrupt = true;
                        entry.SaveTimeUtc = fi.LastWriteTimeUtc;
                        entry.SaveTimeLocal = fi.LastWriteTime;
                    }
                    else
                    {
                        entry.GameTick = header.gameTick;
                        entry.SaveTimeUtc = header.saveTime.Kind == DateTimeKind.Utc
                            ? header.saveTime
                            : header.saveTime.ToUniversalTime();
                        entry.SaveTimeLocal = entry.SaveTimeUtc.ToLocalTime();
                        if (header.lastSaveVersion != null)
                        {
                            entry.GameVersion = header.lastSaveVersion.ToFullString();
                        }
                    }

                    if (desc != null)
                    {
                        entry.IsSandboxMode = desc.isSandboxMode;
                        entry.IsPeaceMode = desc.isPeaceMode;
                        try { entry.ClusterString = desc.clusterString ?? ""; } catch (Exception) { }
                    }
                    else
                    {
                        entry.Corrupt = true;
                    }
                }
                catch (Exception)
                {
                    entry.Corrupt = true;
                    entry.SaveTimeUtc = fi.LastWriteTimeUtc;
                    entry.SaveTimeLocal = fi.LastWriteTime;
                }

                list.Add(entry);
            }

            list.Sort((a, b) =>
            {
                var c = b.SaveTimeUtc.CompareTo(a.SaveTimeUtc);
                if (c != 0) return c;
                return string.Compare(a.SaveName, b.SaveName, StringComparison.OrdinalIgnoreCase);
            });

            return list;
        }

        internal static bool ResolveTargetSave(string selector, out string resolvedName, out string resolvedFrom, out string errorCode, out string errorMessage)
        {
            resolvedName = null;
            resolvedFrom = null;
            errorCode = null;
            errorMessage = null;

            var s = (selector ?? "").Trim();
            if (string.IsNullOrEmpty(s) || string.Equals(s, "$latest", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "latest", StringComparison.OrdinalIgnoreCase))
            {
                resolvedFrom = "latest";
                var saves = EnumerateSaves(includeErrored: false);
                foreach (var entry in saves)
                {
                    if (!entry.Corrupt)
                    {
                        resolvedName = entry.SaveName;
                        return true;
                    }
                }
                errorCode = "no_valid_save";
                errorMessage = "存档目录下没有找到任何有效的 .dsv 存档";
                return false;
            }

            if (string.Equals(s, "$continue", StringComparison.OrdinalIgnoreCase) || string.Equals(s, "continue", StringComparison.OrdinalIgnoreCase))
            {
                resolvedFrom = "continue";
                if (GameSave.SaveExist(GameSave.LastExit))
                {
                    resolvedName = GameSave.LastExit;
                }
                else if (GameSave.SaveExist(GameSave.AutoSave0))
                {
                    resolvedName = GameSave.AutoSave0;
                }
                else
                {
                    errorCode = "no_continue_save";
                    errorMessage = "原版“继续”对应的 _lastexit_ 和 _autosave_0 都不存在";
                    return false;
                }

                if (!ValidateSaveFileReadable(resolvedName, out errorCode, out errorMessage))
                    return false;
                return true;
            }

            resolvedFrom = "explicit";
            if (!NormalizeSaveName(s, out var clean, out errorCode, out errorMessage))
                return false;

            if (!GameSave.SaveExist(clean))
            {
                errorCode = "save_not_found";
                errorMessage = "找不到存档：" + clean;
                return false;
            }

            if (!ValidateSaveFileReadable(clean, out errorCode, out errorMessage))
                return false;

            resolvedName = clean;
            return true;
        }

        private static bool ValidateSaveFileReadable(string saveName, out string errorCode, out string errorMessage)
        {
            errorCode = null;
            errorMessage = null;
            try
            {
                var fullPath = Path.Combine(GameConfig.gameSaveFolder, saveName + GameSave.saveExt);
                if (!File.Exists(fullPath))
                {
                    errorCode = "save_not_found";
                    errorMessage = "找不到存档文件：" + fullPath;
                    return false;
                }
                var len = new FileInfo(fullPath).Length;
                GameSaveHeader header;
                GameSave.ReadHeader(saveName, false, out header);
                if (header == null || header.fileSize != len)
                {
                    errorCode = "save_corrupt";
                    errorMessage = "存档文件头无效或长度不匹配：" + saveName;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                errorCode = "save_corrupt";
                errorMessage = "校验存档头失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Initiates DSPGame.StartGame using the exact vanilla UIMainMenu.OnContinueButtonClick order
        /// (pitfall L-2: EndGame resets WillEnableSandboxTools and LoadWithGoalLevel).
        /// MUST be called on the Unity main thread after VFPreload.done && VFPreload.dbDone.
        /// </summary>
        internal static bool StartLoadSave(string saveName, bool discardCurrent, bool? sandboxOverride, out string errorCode, out string errorMessage)
        {
            errorCode = null;
            errorMessage = null;

            if (!VFPreload.done || !VFPreload.dbDone)
            {
                errorCode = "preload_not_done";
                errorMessage = "游戏预加载（VFPreload）尚未完成，暂不能读档";
                return false;
            }

            GameDesc desc;
            try
            {
                desc = GameSave.LoadGameDesc(saveName);
            }
            catch (Exception ex)
            {
                errorCode = "save_load_failed";
                errorMessage = "读取 GameDesc 失败：" + ex.Message;
                return false;
            }

            if (desc == null)
            {
                errorCode = "save_corrupt";
                errorMessage = "GameSave.LoadGameDesc 返回 null：" + saveName;
                return false;
            }

            var prevSuppress = BackgroundControl.SuppressSaveAsLastExit;
            if (discardCurrent) BackgroundControl.SuppressSaveAsLastExit = true;
            try
            {
                // StartGame calls EndGame() synchronously (which invokes SaveAsLastExit and resets
                // WillEnableSandboxTools / LoadWithGoalLevel), then creates GameLoader.
                DSPGame.StartGame(saveName);
            }
            catch (Exception ex)
            {
                errorCode = "save_load_failed";
                errorMessage = "DSPGame.StartGame 异常：" + ex.Message;
                return false;
            }
            finally
            {
                BackgroundControl.SuppressSaveAsLastExit = prevSuppress;
            }

            // Pitfall L-2: MUST assign AFTER StartGame returns!
            DSPGame.WillEnableSandboxTools = sandboxOverride.HasValue ? sandboxOverride.Value : desc.isSandboxMode;
            DSPGame.LoadWithGoalLevel = desc.goalLevel;

            try
            {
                if (UIRoot.instance != null)
                {
                    UIRoot.instance.CloseMainMenuUI();
                }
            }
            catch (Exception) { }

            return true;
        }
    }

    // ------------------------------------------------------------------ list_saves (L0, menu-capable)

    internal sealed class ListSavesTool : IGameToolHandler, IMenuCapableTool
    {
        public string Name => "list_saves";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var includeErrored = args["includeErrored"].AsBool(false);
            var nameContains = args["nameContains"].AsString("");
            var limit = args["limit"].AsInt(50);
            if (limit <= 0) limit = 50;
            if (limit > 200) limit = 200;

            return new OneShotJob(() =>
            {
                var all = SaveTools.EnumerateSaves(includeErrored);
                string latestName = null;
                foreach (var e in all)
                {
                    if (!e.Corrupt && e.Kind != "errored")
                    {
                        latestName = e.SaveName;
                        break;
                    }
                }

                var filter = string.IsNullOrEmpty(nameContains) ? null : nameContains;
                var arr = JsonValue.NewArray();
                var matched = 0;
                var returned = 0;

                foreach (var e in all)
                {
                    if (filter != null && e.SaveName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    matched++;
                    if (returned >= limit) continue;

                    var o = JsonValue.NewObject();
                    o.Set("saveName", e.SaveName);
                    o.Set("kind", e.Kind);
                    o.Set("saveTimeUtc", e.SaveTimeUtc.ToString("o", CultureInfo.InvariantCulture));
                    o.Set("saveTimeLocal", e.SaveTimeLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                    o.Set("gameTick", e.GameTick);
                    o.Set("fileSize", e.FileSize);
                    o.Set("gameVersion", e.GameVersion);
                    o.Set("clusterString", e.ClusterString);
                    o.Set("isSandboxMode", e.IsSandboxMode);
                    o.Set("isPeaceMode", e.IsPeaceMode);
                    o.Set("corrupt", e.Corrupt);
                    o.Set("isLatest", latestName != null && string.Equals(e.SaveName, latestName, StringComparison.OrdinalIgnoreCase));
                    o.Set("hasModDsv", e.HasModDsv);
                    o.Set("hasDspCore", e.HasDspCore);
                    arr.Add(o);
                    returned++;
                }

                var root = JsonValue.NewObject();
                root.Set("saveFolder", SafeSaveFolder());
                root.Set("latestSave", latestName ?? "");
                root.Set("total", all.Count);
                root.Set("matched", matched);
                root.Set("returned", returned);
                root.Set("truncated", matched > returned);
                root.Set("saves", arr);
                root.Set("display", "共扫描 " + all.Count + " 个存档，返回 " + returned + " 个"
                                    + (string.IsNullOrEmpty(latestName) ? "" : "；最新有效档：" + latestName));
                return new GameToolJobResult { Data = root, Truncated = matched > returned };
            });
        }

        private static string SafeSaveFolder()
        {
            try { return GameConfig.gameSaveFolder ?? ""; }
            catch (Exception) { return ""; }
        }
    }

    // ------------------------------------------------------------------ load_save (L1, menu-capable cross-frame)

    internal sealed class LoadSaveTool : IGameToolHandler, IMenuCapableTool
    {
        public string Name => "load_save";
        public int TimeoutMs => 60000;

        public IGameToolJob Start(JsonValue args)
        {
            var rawName = args["saveName"].AsString("$latest");
            var waitReady = args["waitReady"].AsBool(true);
            var discardCurrent = args["discardCurrent"].AsBool(false);
            bool? sandboxOverride = null;
            var soVal = args["sandboxOverride"];
            if (soVal != null && !soVal.IsNull && soVal.Kind == JsonKind.Bool)
            {
                sandboxOverride = soVal.AsBool();
            }

            if (!SaveTools.ResolveTargetSave(rawName, out var resolvedName, out var resolvedFrom, out var errCode, out var errMsg))
            {
                throw new ToolErrorException(errCode, errMsg);
            }

            return new LoadSaveJob(resolvedName, resolvedFrom, waitReady, discardCurrent, sandboxOverride);
        }

        private sealed class LoadSaveJob : IGameToolJob
        {
            private readonly string _saveName;
            private readonly string _resolvedFrom;
            private readonly bool _waitReady;
            private readonly bool _discardCurrent;
            private readonly bool? _sandboxOverride;
            private readonly long _startedMs;

            private bool _started;
            private int _stableMenuFrames;
            private int _framesAfterStart;
            private bool _sawLoadingOrNotRunning;
            private string _failCode;
            private string _failMessage;

            public LoadSaveJob(string saveName, string resolvedFrom, bool waitReady, bool discardCurrent, bool? sandboxOverride)
            {
                _saveName = saveName;
                _resolvedFrom = resolvedFrom;
                _waitReady = waitReady;
                _discardCurrent = discardCurrent;
                _sandboxOverride = sandboxOverride;
                _startedMs = ModToolCommon.NowMs();
            }

            public bool Step(int budgetMs)
            {
                if (!_started)
                {
                    // Pitfall L-1: ensure VFPreload is completely done and not mid-load.
                    if (!VFPreload.done || !VFPreload.dbDone || GameMain.isLoading)
                    {
                        return false;
                    }
                    // If sitting at the main menu, wait until MenuDemoLoaded stabilizes for 3 frames.
                    if (GameRefs.IsMenuDemo && !DSPGame.MenuDemoLoaded)
                    {
                        _stableMenuFrames = 0;
                        return false;
                    }
                    _stableMenuFrames++;
                    if (GameRefs.IsMenuDemo && _stableMenuFrames < 3)
                    {
                        return false;
                    }

                    if (!SaveTools.StartLoadSave(_saveName, _discardCurrent, _sandboxOverride, out _failCode, out _failMessage))
                    {
                        _started = true;
                        return true;
                    }

                    _started = true;
                    _framesAfterStart = 0;
                    _sawLoadingOrNotRunning = true; // StartGame calls EndGame synchronously.

                    if (!_waitReady)
                    {
                        return true;
                    }
                    return false;
                }

                if (!_waitReady || _failCode != null) return true;

                _framesAfterStart++;
                try
                {
                    if (GameMain.loadErrored)
                    {
                        _failCode = "save_load_failed";
                        _failMessage = "GameLoader 报告加载失败（GameMain.loadErrored == true）";
                        return true;
                    }
                }
                catch (Exception) { }

                if (!GameRefs.IsRunning || GameRefs.IsLoading || GameRefs.IsMenuDemo)
                {
                    _sawLoadingOrNotRunning = true;
                    return false;
                }

                // Wait at least 2 frames after StartGame so GameLoader actually begins and finishes.
                if (_sawLoadingOrNotRunning && _framesAfterStart >= 2 && GameRefs.IsInGame)
                {
                    // Pitfall L-4: immediately refresh snapshot so the next dsp_get_state sees gameLoaded=true.
                    BridgePlugin.ForceSnapshotRefresh();
                    return true;
                }

                return false;
            }

            public GameToolJobResult Finish()
            {
                var elapsedMs = ModToolCommon.NowMs() - _startedMs;
                if (!string.IsNullOrEmpty(_failCode))
                {
                    throw new ToolErrorException(_failCode, _failMessage);
                }

                var o = JsonValue.NewObject();
                o.Set("saveName", _saveName);
                o.Set("resolvedFrom", _resolvedFrom);
                o.Set("discardCurrent", _discardCurrent);
                o.Set("waitReady", _waitReady);
                o.Set("elapsedMs", elapsedMs);
                var loaded = GameRefs.IsInGame;
                o.Set("gameLoaded", loaded);
                o.Set("gameTick", loaded ? GameMain.gameTick : 0L);

                if (loaded && GameMain.data != null)
                {
                    var lp = GameMain.localPlanet ?? GameMain.data.localPlanet;
                    o.Set("localPlanetId", lp != null ? lp.id : 0);
                    o.Set("localPlanetName", lp != null ? (lp.name ?? "") : "");
                    o.Set("isSandboxMode", GameMain.data.gameDesc != null && GameMain.data.gameDesc.isSandboxMode);
                }
                else
                {
                    o.Set("localPlanetId", 0);
                    o.Set("localPlanetName", "");
                    o.Set("isSandboxMode", false);
                }

                o.Set("display", (_waitReady ? "已读档 " : "已发起读档 ") + _saveName
                                 + " (" + _resolvedFrom + "), gameLoaded=" + (loaded ? "true" : "false")
                                 + ", elapsed=" + elapsedMs + "ms");
                return new GameToolJobResult { Data = o };
            }
        }
    }

    // ------------------------------------------------------------------ save_game (L1, IN-GAME ONLY!)

    /// <summary>
    /// Restricted test-save writer. Deliberately does NOT implement IMenuCapableTool (pitfall L-6)
    /// so GameToolDispatcher refuses calls outside an active save, and enforces both reserved-name
    /// rejection and the [Bridge] AllowedSavePrefixes whitelist.
    /// </summary>
    internal sealed class SaveGameTool : IGameToolHandler
    {
        public string Name => "save_game";
        public int TimeoutMs => 30000;

        public IGameToolJob Start(JsonValue args)
        {
            // Pitfall L-6: never save from the main menu demo scene.
            if (!GameRefs.IsInGame || GameRefs.IsMenuDemo)
            {
                throw new ToolErrorException("not_in_game", "当前不在有效存档内（禁止在主菜单 Demo 态存盘）");
            }

            var rawName = args["saveName"].AsString("");
            var overwrite = args["overwrite"].AsBool(true);

            if (!SaveTools.NormalizeSaveName(rawName, out var cleanName, out var errCode, out var errMsg))
            {
                throw new ToolErrorException(errCode, errMsg);
            }

            if (SaveTools.IsReservedName(cleanName))
            {
                throw new ToolErrorException("save_name_reserved", "禁止写入原版保留系统存档名 '" + cleanName + "'");
            }

            if (!SaveTools.IsPrefixAllowed(cleanName))
            {
                var allowed = string.Join(", ", SaveTools.GetAllowedPrefixes());
                throw new ToolErrorException("save_prefix_forbidden", "存档名 '" + cleanName + "' 不在允许的测试前缀白名单内（" + allowed + "）");
            }

            var fullPath = Path.Combine(GameConfig.gameSaveFolder, cleanName + GameSave.saveExt);
            if (!overwrite && File.Exists(fullPath))
            {
                throw new ToolErrorException("save_already_exists", "目标测试存档已存在且 overwrite=false：" + cleanName);
            }

            return new OneShotJob(() =>
            {
                // Double-check in-game state right on execution frame.
                if (!GameRefs.IsInGame || GameRefs.IsMenuDemo)
                {
                    throw new ToolErrorException("not_in_game", "当前不在有效存档内（禁止在主菜单 Demo 态存盘）");
                }

                var startedMs = ModToolCommon.NowMs();
                var ok = GameSave.SaveCurrentGame(cleanName);
                var elapsedMs = ModToolCommon.NowMs() - startedMs;

                if (!ok)
                {
                    throw new ToolErrorException("save_failed", "GameSave.SaveCurrentGame 返回 false");
                }

                var info = new FileInfo(fullPath);
                if (!info.Exists || info.Length <= 0)
                {
                    throw new ToolErrorException("save_failed", "落盘校验失败（文件不存在或为空）：" + fullPath);
                }

                var o = JsonValue.NewObject();
                o.Set("saved", true);
                o.Set("saveName", cleanName);
                o.Set("fullPath", fullPath);
                o.Set("fileSize", info.Length);
                o.Set("gameTick", GameMain.gameTick);
                o.Set("elapsedMs", elapsedMs);
                o.Set("display", "已保存测试存档 " + cleanName + " (" + info.Length + " bytes, tick=" + GameMain.gameTick + ", " + elapsedMs + "ms)");
                return new GameToolJobResult { Data = o };
            });
        }
    }
}
