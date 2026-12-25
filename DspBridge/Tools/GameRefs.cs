// Minimal adaptation of IcarusII v1.0.0 GameRefs (MIT License, from_dsp_bwiki-IcarusII).
// Only the members the ported read-only tools need are kept. See IcarusII-MIT.txt.
using System;
using System.Globalization;
using UnityEngine;

namespace DspBridge.Tools
{
    internal static class GameRefs
    {
        private const string FallbackGameVersion = "0.10.35.29151";

        private static string _gameVersion;

        public static string GameVersion
        {
            get
            {
                if (!string.IsNullOrEmpty(_gameVersion)) return _gameVersion;
                try
                {
                    var gameVersion = GameConfig.gameVersion;
                    var build = gameVersion.Build > 0 ? gameVersion.Build : GameConfig.build;
                    if (build > 0)
                    {
                        _gameVersion = gameVersion.Major.ToString(CultureInfo.InvariantCulture) + "."
                            + gameVersion.Minor.ToString(CultureInfo.InvariantCulture) + "."
                            + gameVersion.Release.ToString(CultureInfo.InvariantCulture) + "."
                            + build.ToString(CultureInfo.InvariantCulture);
                        return _gameVersion;
                    }
                }
                catch
                {
                }
                _gameVersion = FallbackGameVersion;
                return _gameVersion;
            }
        }

        public static bool IsRunning
        {
            get
            {
                try { return GameMain.isRunning; }
                catch { return false; }
            }
        }

        public static bool IsLoading
        {
            get
            {
                try { return GameMain.isLoading; }
                catch { return false; }
            }
        }

        public static bool IsMenuDemo
        {
            get
            {
                try
                {
                    if (DSPGame.IsMenuDemo) return true;
                    if (GameMain.instance != null && GameMain.instance.isMenuDemo) return true;
                    return UIRoot.instance != null && UIRoot.instance.uiMainMenu != null
                           && UIRoot.instance.uiMainMenu.active;
                }
                catch
                {
                    return true;
                }
            }
        }

        public static bool IsInGame
        {
            get
            {
                try
                {
                    return GameMain.isRunning && !GameMain.isLoading && GameMain.mainPlayer != null && !IsMenuDemo;
                }
                catch
                {
                    return false;
                }
            }
        }

        public static string CurrentSaveKey()
        {
            try
            {
                if (!GameMain.isRunning) return null;
                var data = GameMain.data;
                if (data == null) return null;
                var gameDesc = data.gameDesc;
                if (gameDesc == null) return null;
                return Fnv1a64Hex(gameDesc.creationTime.Ticks.ToString("x", CultureInfo.InvariantCulture)
                                  + ":" + gameDesc.seedKey64.ToString("x", CultureInfo.InvariantCulture));
            }
            catch
            {
                return null;
            }
        }

        public static string CurrentSaveName()
        {
            try
            {
                if (!GameMain.isRunning) return null;
                return GameMain.data != null ? GameMain.data.gameName : null;
            }
            catch
            {
                return null;
            }
        }

        private static string Fnv1a64Hex(string text)
        {
            var num = 14695981039346656037uL;
            foreach (var c in text)
            {
                num ^= (byte)(c & 0xFF);
                num *= 1099511628211L;
                num ^= (byte)(((int)c >> 8) & 0xFF);
                num *= 1099511628211L;
            }
            return num.ToString("x16", CultureInfo.InvariantCulture);
        }

        public static string LanguageCode
        {
            get
            {
                try
                {
                    if (!Localization.Loaded) return "unknown";
                    switch (Localization.CurrentLanguageLCID)
                    {
                        case 2052: return "zh-CN";
                        case 1033: return "en-US";
                        case 1036: return "fr-FR";
                        case 1031: return "de-DE";
                        case 3082: return "es-ES";
                        case 1041: return "ja-JP";
                        case 1042: return "ko-KR";
                        case 1049: return "ru-RU";
                        default: return "lcid-" + Localization.CurrentLanguageLCID;
                    }
                }
                catch
                {
                    return "unknown";
                }
            }
        }

        public static bool IsChinese
        {
            get
            {
                try { return Localization.Loaded && Localization.isZHCN; }
                catch { return false; }
            }
        }
    }
}
