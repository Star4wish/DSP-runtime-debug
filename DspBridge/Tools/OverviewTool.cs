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
	internal sealed class OverviewTool : IGameToolHandler
	{
		public string Name => "game_get_overview";

		public int TimeoutMs => 5000;

		public IGameToolJob Start(JsonValue args)
		{
			return new OneShotJob(Build);
		}

		private static GameToolJobResult Build()
		{
			JsonValue jsonValue = JsonValue.NewObject();
			GameData data = GameMain.data;
			jsonValue.Set("saveName", (data != null) ? (data.gameName ?? string.Empty) : string.Empty);
			jsonValue.Set("saveKey", GameRefs.CurrentSaveKey() ?? string.Empty);
			jsonValue.Set("gameVersion", GameRefs.GameVersion);
			jsonValue.Set("gameTick", GameMain.gameTick);
			double gameTime = GameMain.gameTime;
			jsonValue.Set("gameTimeSec", GameToolFormat.Round(gameTime));
			jsonValue.Set("gameTimeDisplay", GameToolFormat.TimeDisplay(gameTime));
			jsonValue.Set("paused", GameMain.isPaused);
			PlanetData val = ((data != null) ? data.localPlanet : null);
			JsonValue jsonValue2 = JsonValue.NewObject();
			if (val != null)
			{
				jsonValue2.Set("id", val.id);
				jsonValue2.Set("name", val.displayName ?? val.name ?? string.Empty);
				jsonValue2.Set("type", ((object)val.type/*cast due to constrained. prefix*/).ToString());
				jsonValue2.Set("factoryLoaded", val.factory != null && val.factoryLoaded);
			}
			jsonValue.Set("planet", jsonValue2);
			StarData val2 = ((data != null) ? data.localStar : null);
			JsonValue jsonValue3 = JsonValue.NewObject();
			if (val2 != null)
			{
				jsonValue3.Set("id", val2.id);
				jsonValue3.Set("name", val2.name ?? string.Empty);
				jsonValue3.Set("type", ((object)val2.type/*cast due to constrained. prefix*/).ToString());
			}
			jsonValue.Set("star", jsonValue3);
			Player val3 = ((data != null) ? data.mainPlayer : null);
			JsonValue jsonValue4 = JsonValue.NewObject();
			if (val3 != null)
			{
				GameToolFormat.SetLocation(jsonValue4, data.localPlanet, val3.position);
			}
			jsonValue.Set("player", jsonValue4);
			JsonValue jsonValue5 = JsonValue.NewObject();
			GameDesc val4 = data?.gameDesc;
			if (val4 != null)
			{
				jsonValue5.Set("peace", val4.isPeaceMode);
				jsonValue5.Set("sandbox", val4.isSandboxMode);
				jsonValue5.Set("combat", val4.isCombatMode);
				jsonValue5.Set("goalLevel", ((object)val4.goalLevel/*cast due to constrained. prefix*/).ToString());
			}
			jsonValue.Set("mode", jsonValue5);
			string text = ((val != null) ? (val.displayName ?? val.name ?? "当前行星") : "未进入存档");
			jsonValue.Set("display", text + " · " + GameToolFormat.TimeDisplay(gameTime));
			return new GameToolJobResult
			{
				Data = jsonValue
			};
		}
	}
}
