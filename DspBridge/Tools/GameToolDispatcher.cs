// Ported from IcarusII v1.0.0 (MIT License, from_dsp_bwiki-IcarusII). See IcarusII-MIT.txt.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Diagnostics;
using System.Text.RegularExpressions;
using GRID = StorageComponent.GRID;
using IconConfig = UnityEngine.UI.Youthcat.TextIconMapping.IconConfig;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace DspBridge.Tools
{
	internal sealed class GameToolOutcome
	{
		public string CallId;

		public string Name;

		public bool Ok;

		public JsonValue Data;

		public string ErrorCode;

		public string ErrorMessage;

		public JsonValue Meta;

		public string Summary;

		public long ElapsedMs;

		public JsonValue Image;
	}
	internal interface IGameToolJob
	{
		bool Step(int budgetMs);

		GameToolJobResult Finish();
	}
	internal sealed class GameToolJobResult
	{
		public JsonValue Data;

		public bool Truncated;

		public int NextOffset = -1;

		public JsonValue Image;
	}
	/// <summary>Allows a tool to emit a specific structured ErrorCode instead of generic invalid_args/internal.</summary>
	internal sealed class ToolErrorException : Exception
	{
		public string Code { get; }

		public ToolErrorException(string code, string message) : base(message)
		{
			Code = string.IsNullOrEmpty(code) ? "tool_error" : code;
		}
	}
	/// <summary>Marker for tools that may start and continue stepping outside an active save (menu/loading).</summary>
	internal interface IMenuCapableTool
	{
	}
	internal interface IGameToolHandler
	{
		string Name { get; }

		int TimeoutMs { get; }

		IGameToolJob Start(JsonValue args);
	}
	internal sealed class GameToolDispatcher
	{
		private sealed class CachedResult
		{
			public GameToolJobResult Result;

			public long AtMs;

			public string SaveKey;
		}

		private sealed class ActiveCall
		{
			public string CallId;

			public string Name;

			public IGameToolJob Job;

			public int TimeoutMs;

			public long DeadlineMs;

			public long StartTick;

			public long StartMs;

			public string SaveKey;

			public string CacheKey;

			public bool MenuCapable;
		}

		private const int CacheTtlMs = 5000;

		private const int MaxActiveCalls = 4;

		private readonly Dictionary<string, IGameToolHandler> _handlers = new Dictionary<string, IGameToolHandler>(StringComparer.Ordinal);

		private readonly Dictionary<string, CachedResult> _cache = new Dictionary<string, CachedResult>(StringComparer.Ordinal);

		private readonly List<ActiveCall> _active = new List<ActiveCall>();

		private readonly ManualLogSource _log;

		public int PendingCount => _active.Count;

		public GameToolDispatcher(ManualLogSource log)
		{
			_log = log;
			// Ported IcarusII v1.0.0 L0 read-only core (12 tools). The upstream node sidecar,
			// UI and the 18 write/undo tools are deliberately NOT ported (MIT license permits
			// modification; see IcarusII-MIT.txt).
			Register(new OverviewTool());
			Register(new PlayerTool());
			Register(new PlanetTool());
			Register(new PowerTool());
			Register(new ResearchTool());
			Register(new ProductionTool());
			Register(new ExportPrototypesTool());
			Register(new EntityTool());
			Register(new EntitiesTool());
			Register(new TraceLineTool());
			Register(new PlanetsTool());
			Register(new LogisticsTool());
		}

		private static bool IsWriteTool(string name)
		{
			return DspToolCatalog.IsWriteTool(name);
		}

		private void Register(IGameToolHandler handler)
		{
			if (handler != null && !string.IsNullOrEmpty(handler.Name))
			{
				_handlers[handler.Name] = handler;
			}
		}

		/// <summary>Register an extra handler (MOD-specific tools). Call from the main thread only.</summary>
		public void RegisterTool(IGameToolHandler handler)
		{
			Register(handler);
		}

		/// <summary>True when the op table owns this tool name (closed-by-default router probe).</summary>
		public bool HasHandler(string name)
		{
			return !string.IsNullOrEmpty(name) && _handlers.ContainsKey(name);
		}

		public GameToolOutcome Begin(string callId, string name, JsonValue args, int timeoutMs)
		{
			args = ((args != null && args.IsObject) ? args : JsonValue.NewObject());
			if (!_handlers.TryGetValue(name, out var value))
			{
				return Error(callId, name, "tool_not_found", "未知工具：" + name);
			}
			bool flag = value is IMenuCapableTool;
			if (!flag && !GameRefs.IsRunning)
			{
				return Error(callId, name, "not_in_game", "当前没有进入存档（或游戏仍在加载）");
			}
			if (_active.Count >= 4)
			{
				return Error(callId, name, "busy", "同时执行的工具过多，请串行调用");
			}
			string text = (GameRefs.IsRunning ? (GameRefs.CurrentSaveKey() ?? string.Empty) : string.Empty);
			string text2 = BuildCacheKey(name, args, text);
			long num = NowMs();
			if (!flag && name != "game_export_prototypes" && name != "game_export_text" && !IsWriteTool(name) && _cache.TryGetValue(text2, out var value2) && value2.SaveKey == text && num - value2.AtMs <= 5000)
			{
				return Success(callId, name, value2.Result, 0L, GameMain.gameTick, GameMain.gameTick, cached: true);
			}
			IGameToolJob gameToolJob;
			try
			{
				gameToolJob = value.Start(args);
			}
			catch (MissingMemberException ex)
			{
				// Version drift: one tool degrades instead of taking the bridge down (doc 8.3.2).
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogWarning((object)("[tool] " + name + " 游戏 API 已变更（" + ex.GetType().Name + "）：" + ex.Message));
				}
				return Error(callId, name, "game_api_changed", ex.GetType().Name + ": " + ex.Message);
			}
			catch (ToolErrorException ex)
			{
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogWarning((object)("[tool] " + name + " (" + ex.Code + ")：" + ex.Message));
				}
				return Error(callId, name, ex.Code, ex.Message);
			}
			catch (Exception ex)
			{
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogWarning((object)("[tool] " + name + " 参数/初始化失败：" + ex.Message));
				}
				return Error(callId, name, "invalid_args", ex.Message);
			}
			if (gameToolJob == null)
			{
				return Error(callId, name, "invalid_args", "工具参数无效");
			}
			int num2 = ((timeoutMs > 0) ? timeoutMs : value.TimeoutMs);
			_active.Add(new ActiveCall
			{
				CallId = callId,
				Name = name,
				Job = gameToolJob,
				TimeoutMs = num2,
				DeadlineMs = num + num2,
				StartTick = (GameRefs.IsRunning ? GameMain.gameTick : 0L),
				StartMs = num,
				SaveKey = text,
				CacheKey = text2,
				MenuCapable = flag
			});
			ManualLogSource log2 = _log;
			if (log2 != null)
			{
				log2.LogInfo((object)$"[tool] 开始 {name} callId={callId} timeout={num2}ms");
			}
			return null;
		}

		public void Tick(int budgetMs, Action<GameToolOutcome> onDone)
		{
			if (_active.Count == 0)
			{
				return;
			}
			if (!GameRefs.IsRunning)
			{
				for (int i = _active.Count - 1; i >= 0; i--)
				{
					if (_active[i].MenuCapable)
					{
						continue;
					}
					ActiveCall activeCall = _active[i];
					_active.RemoveAt(i);
					AbortJob(activeCall, "not_in_game");
					GameToolOutcome outcome = Error(activeCall.CallId, activeCall.Name, "not_in_game", "游戏已退出存档");
					SafeDone(onDone, outcome);
				}
				if (_active.Count == 0)
				{
					return;
				}
			}
			Stopwatch stopwatch = Stopwatch.StartNew();
			for (int num = _active.Count - 1; num >= 0; num--)
			{
				ActiveCall activeCall2 = _active[num];
				if (NowMs() >= activeCall2.DeadlineMs)
				{
					_active.RemoveAt(num);
					AbortJob(activeCall2, "timeout");
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, "timeout", $"工具 {activeCall2.Name} 在 {activeCall2.TimeoutMs}ms 内未完成"));
					continue;
				}
				int num2 = budgetMs - (int)stopwatch.ElapsedMilliseconds;
				if (num2 <= 0)
				{
					break;
				}
				bool flag;
				try
				{
					flag = activeCall2.Job.Step(Math.Max(1, num2));
				}
				catch (MissingMemberException ex)
				{
					_active.RemoveAt(num);
					ManualLogSource log = _log;
					if (log != null)
					{
						log.LogWarning((object)("[tool] " + activeCall2.Name + " 游戏 API 已变更：" + ex));
					}
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, "game_api_changed", ex.GetType().Name + ": " + ex.Message));
					continue;
				}
				catch (ToolErrorException ex)
				{
					_active.RemoveAt(num);
					ManualLogSource log = _log;
					if (log != null)
					{
						log.LogWarning((object)("[tool] " + activeCall2.Name + " (" + ex.Code + ")：" + ex.Message));
					}
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, ex.Code, ex.Message));
					continue;
				}
				catch (Exception ex)
				{
					_active.RemoveAt(num);
					ManualLogSource log = _log;
					if (log != null)
					{
						log.LogError((object)$"[tool] {activeCall2.Name} 执行异常：{ex}");
					}
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, "internal", ex.Message));
					continue;
				}
				if (!flag)
				{
					continue;
				}
				_active.RemoveAt(num);
				GameToolJobResult gameToolJobResult;
				try
				{
					gameToolJobResult = activeCall2.Job.Finish();
				}
				catch (MissingMemberException ex2)
				{
					ManualLogSource log2 = _log;
					if (log2 != null)
					{
						log2.LogWarning((object)("[tool] " + activeCall2.Name + " 组装结果时游戏 API 已变更：" + ex2));
					}
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, "game_api_changed", ex2.GetType().Name + ": " + ex2.Message));
					continue;
				}
				catch (ToolErrorException ex2)
				{
					ManualLogSource log2 = _log;
					if (log2 != null)
					{
						log2.LogWarning((object)("[tool] " + activeCall2.Name + " (" + ex2.Code + ")：" + ex2.Message));
					}
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, ex2.Code, ex2.Message));
					continue;
				}
				catch (Exception ex2)
				{
					ManualLogSource log2 = _log;
					if (log2 != null)
					{
						log2.LogError((object)$"[tool] {activeCall2.Name} 组装结果异常：{ex2}");
					}
					SafeDone(onDone, Error(activeCall2.CallId, activeCall2.Name, "internal", ex2.Message));
					continue;
				}
				long num3 = NowMs() - activeCall2.StartMs;
				long tickAtEnd = (GameRefs.IsRunning ? GameMain.gameTick : 0L);
				GameToolOutcome outcome2 = Success(activeCall2.CallId, activeCall2.Name, gameToolJobResult, num3, activeCall2.StartTick, tickAtEnd, cached: false);
				ManualLogSource log3 = _log;
				if (log3 != null)
				{
					log3.LogInfo((object)($"[tool] 完成 {activeCall2.Name} callId={activeCall2.CallId} elapsed={num3}ms" + " truncated=" + (gameToolJobResult.Truncated ? "true" : "false")));
				}
				if (IsWriteTool(activeCall2.Name))
				{
					_cache.Clear();
				}
				if (!activeCall2.MenuCapable && activeCall2.Name != "game_export_prototypes" && activeCall2.Name != "game_export_text" && !IsWriteTool(activeCall2.Name))
				{
					_cache[activeCall2.CacheKey] = new CachedResult
					{
						Result = gameToolJobResult,
						AtMs = NowMs(),
						SaveKey = activeCall2.SaveKey
					};
				}
				SafeDone(onDone, outcome2);
			}
		}

		public void CancelAll(string reason, Action<GameToolOutcome> onDone = null)
		{
			if (_active.Count == 0)
			{
				return;
			}
			ActiveCall[] array = _active.ToArray();
			_active.Clear();
			ActiveCall[] array2 = array;
			foreach (ActiveCall activeCall in array2)
			{
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogInfo((object)("[tool] 取消 " + activeCall.Name + " callId=" + activeCall.CallId + "：" + reason));
				}
				AbortJob(activeCall, reason ?? "cancelled");
				if (onDone != null)
				{
					SafeDone(onDone, Error(activeCall.CallId, activeCall.Name, "cancelled", reason));
				}
			}
		}

		/// <summary>Timeout/cancel hook: lets jobs holding temporary state (step_ticks un-pause) restore it.</summary>
		private void AbortJob(ActiveCall call, string reason)
		{
			try
			{
				IGameToolAbortable abortable = call.Job as IGameToolAbortable;
				if (abortable != null)
				{
					abortable.Abort(reason);
				}
			}
			catch (Exception ex)
			{
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogWarning((object)("[tool] " + call.Name + " 清理失败：" + ex.Message));
				}
			}
		}

		/// <summary>
		/// Cancels one in-flight call (client timeout). MUST be called on the main thread.
		/// Returns true when the call was still active and was removed.
		/// </summary>
		public bool CancelCall(string callId, string reason)
		{
			if (string.IsNullOrEmpty(callId)) return false;
			for (int i = _active.Count - 1; i >= 0; i--)
			{
				ActiveCall call = _active[i];
				if (!string.Equals(call.CallId, callId, StringComparison.Ordinal)) continue;
				_active.RemoveAt(i);
				AbortJob(call, reason ?? "cancelled");
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogInfo((object)("[tool] 取消 " + call.Name + " callId=" + call.CallId + "：" + (reason ?? "cancelled")));
				}
				return true;
			}
			return false;
		}

		/// <summary>Timeout declared by the handler for this tool (0 when unknown).</summary>
		public int GetTimeoutMs(string name)
		{
			IGameToolHandler handler;
			if (!string.IsNullOrEmpty(name) && _handlers.TryGetValue(name, out handler) && handler != null)
			{
				return handler.TimeoutMs;
			}
			return 0;
		}

		/// <summary>True when this dispatcher owns a handler for the tool name.</summary>
		public bool HasHandlerPublic(string name)
		{
			return !string.IsNullOrEmpty(name) && _handlers.ContainsKey(name);
		}

		public void ClearCache()
		{
			_cache.Clear();
		}

		private void SafeDone(Action<GameToolOutcome> onDone, GameToolOutcome outcome)
		{
			try
			{
				onDone?.Invoke(outcome);
			}
			catch (Exception arg)
			{
				ManualLogSource log = _log;
				if (log != null)
				{
					log.LogError((object)$"[tool] 完成回调异常：{arg}");
				}
			}
		}

		private GameToolOutcome Success(string callId, string name, GameToolJobResult result, long elapsedMs, long tickAtStart, long tickAtEnd, bool cached)
		{
			JsonValue jsonValue = result?.Data ?? JsonValue.NewObject();
			string summary = jsonValue["display"].AsString(string.Empty);
			JsonValue jsonValue2 = BuildMeta(name, tickAtStart, tickAtEnd, result, elapsedMs);
			if (cached)
			{
				jsonValue2.Set("cached", value: true);
			}
			return new GameToolOutcome
			{
				CallId = callId,
				Name = name,
				Ok = true,
				Data = jsonValue,
				Meta = jsonValue2,
				Summary = summary,
				Image = result?.Image,
				ElapsedMs = elapsedMs
			};
		}

		private GameToolOutcome Error(string callId, string name, string code, string message)
		{
			long value = (GameRefs.IsRunning ? GameMain.gameTick : 0);
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("gameTick", value);
			jsonValue.Set("saveKey", GameRefs.CurrentSaveKey() ?? string.Empty);
			jsonValue.Set("tool", name);
			jsonValue.Set("tickAtStart", value);
			jsonValue.Set("tickAtEnd", value);
			jsonValue.Set("truncated", value: false);
			jsonValue.Set("elapsedMs", 0);
			return new GameToolOutcome
			{
				CallId = callId,
				Name = name,
				Ok = false,
				Data = JsonValue.Null,
				ErrorCode = code,
				ErrorMessage = (message ?? string.Empty),
				Meta = jsonValue,
				Summary = (message ?? string.Empty),
				ElapsedMs = 0L
			};
		}

		private static JsonValue BuildMeta(string name, long tickAtStart, long tickAtEnd, GameToolJobResult result, long elapsedMs)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("tool", name);
			jsonValue.Set("gameTick", tickAtEnd);
			jsonValue.Set("saveKey", GameRefs.CurrentSaveKey() ?? string.Empty);
			jsonValue.Set("tickAtStart", tickAtStart);
			jsonValue.Set("tickAtEnd", tickAtEnd);
			jsonValue.Set("elapsedMs", elapsedMs);
			jsonValue.Set("truncated", result?.Truncated ?? false);
			if (result != null && result.NextOffset >= 0)
			{
				jsonValue.Set("nextOffset", result.NextOffset);
			}
			return jsonValue;
		}

		private static string BuildCacheKey(string name, JsonValue args, string saveKey)
		{
			StringBuilder stringBuilder = new StringBuilder(128);
			stringBuilder.Append(saveKey).Append('|').Append(name)
				.Append('|');
			WriteCanonical(args, stringBuilder);
			return stringBuilder.ToString();
		}

		private static void WriteCanonical(JsonValue value, StringBuilder sb)
		{
			if (value == null || value.IsNull)
			{
				sb.Append("null");
				return;
			}
			switch (value.Kind)
			{
			case JsonKind.Object:
			{
				List<KeyValuePair<string, JsonValue>> list = new List<KeyValuePair<string, JsonValue>>();
				foreach (KeyValuePair<string, JsonValue> member in value.Members)
				{
					list.Add(member);
				}
				list.Sort((KeyValuePair<string, JsonValue> a, KeyValuePair<string, JsonValue> b) => string.CompareOrdinal(a.Key, b.Key));
				sb.Append('{');
				for (int num = 0; num < list.Count; num++)
				{
					if (num > 0)
					{
						sb.Append(',');
					}
					sb.Append(list[num].Key).Append(':');
					WriteCanonical(list[num].Value, sb);
				}
				sb.Append('}');
				break;
			}
			case JsonKind.Array:
			{
				sb.Append('[');
				bool flag = true;
				foreach (JsonValue item in value.Items)
				{
					if (!flag)
					{
						sb.Append(',');
					}
					flag = false;
					WriteCanonical(item, sb);
				}
				sb.Append(']');
				break;
			}
			default:
				sb.Append(value.ToJson());
				break;
			}
		}

		private static long NowMs()
		{
			return (long)((double)Stopwatch.GetTimestamp() * 1000.0 / (double)Stopwatch.Frequency);
		}
	}
}
