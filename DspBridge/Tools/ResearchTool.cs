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
	internal sealed class ResearchTool : IGameToolHandler
	{
		public string Name => "game_get_research";

		public int TimeoutMs => 5000;

		public IGameToolJob Start(JsonValue args)
		{
			return new OneShotJob(Build);
		}

		private static GameToolJobResult Build()
		{
			JsonValue jsonValue = JsonValue.NewObject();
			GameHistoryData val = ((GameMain.data != null) ? GameMain.data.history : null);
			if (val == null)
			{
				jsonValue.Set("display", "研究数据尚未就绪");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			int currentTech = val.currentTech;
			jsonValue.Set("currentTechId", currentTech);
			JsonValue jsonValue2 = JsonValue.NewObject();
			if (currentTech > 0)
			{
				if (val.techStates == null || !val.techStates.TryGetValue(currentTech, out var value))
				{
					value = val.TechState(currentTech);
				}
				long hashNeeded = value.hashNeeded;
				long hashUploaded = value.hashUploaded;
				jsonValue2.Set("id", currentTech);
				jsonValue2.Set("name", GameToolFormat.TechName(currentTech));
				jsonValue2.Set("iconTag", GameToolFormat.TechIconTag(currentTech));
				jsonValue2.Set("level", value.curLevel);
				jsonValue2.Set("hashUploaded", hashUploaded);
				jsonValue2.Set("hashNeeded", hashNeeded);
				jsonValue2.Set("progressPct", (hashNeeded > 0) ? GameToolFormat.Round((double)hashUploaded * 100.0 / (double)hashNeeded) : 0.0);
			}
			jsonValue.Set("current", jsonValue2);
			JsonValue jsonValue3 = JsonValue.NewArray();
			if (val.techQueue != null)
			{
				for (int i = 0; i < val.techQueue.Length && i < 8; i++)
				{
					int num = val.techQueue[i];
					if (num > 0)
					{
						JsonValue jsonValue4 = JsonValue.NewObject();
						jsonValue4.Set("id", num);
						jsonValue4.Set("name", GameToolFormat.TechName(num));
						jsonValue4.Set("iconTag", GameToolFormat.TechIconTag(num));
						jsonValue3.Add(jsonValue4);
					}
				}
			}
			jsonValue.Set("queue", jsonValue3);
			jsonValue.Set("techSpeed", val.techSpeed);
			int num2 = 0;
			if (val.techStates != null)
			{
				foreach (KeyValuePair<int, TechState> techState in val.techStates)
				{
					if (techState.Value.unlocked)
					{
						num2++;
					}
				}
			}
			jsonValue.Set("unlockedCount", num2);
			int value2 = 0;
			try
			{
				value2 = (((Object)(object)LDB.techs != (Object)null && ((ProtoSet<TechProto>)(object)LDB.techs).dataArray != null) ? ((ProtoSet<TechProto>)(object)LDB.techs).dataArray.Length : 0);
			}
			catch
			{
			}
			jsonValue.Set("totalTechs", value2);
			double value3 = ((currentTech > 0) ? jsonValue2["progressPct"].AsDouble() : 0.0);
			jsonValue.Set("display", (currentTech > 0) ? ("研究 " + GameToolFormat.TechName(currentTech) + " " + GameToolFormat.Round(value3, 0).ToString("0", CultureInfo.InvariantCulture) + "% · 已解锁 " + num2.ToString(CultureInfo.InvariantCulture)) : ("当前没有研究任务 · 已解锁 " + num2.ToString(CultureInfo.InvariantCulture)));
			return new GameToolJobResult
			{
				Data = jsonValue
			};
		}
	}
}
