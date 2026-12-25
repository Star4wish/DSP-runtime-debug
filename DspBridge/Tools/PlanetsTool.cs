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
	internal sealed class PlanetsTool : IGameToolHandler
	{
		public string Name => "game_get_planets";

		public int TimeoutMs => 20000;

		public IGameToolJob Start(JsonValue args)
		{
			return new OneShotJob(() => Build(args));
		}

		private static GameToolJobResult Build(JsonValue args)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			GameData data = GameMain.data;
			GalaxyData val = data?.galaxy;
			if (val == null || val.stars == null)
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("display", "银河数据尚未加载");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			int num = ((data.history != null) ? data.history.universeObserveLevel : 0);
			PlanetData localPlanet = GameMain.localPlanet;
			StarData localStar = GameMain.localStar;
			VectorLF3 val2 = (VectorLF3)((data.mainPlayer != null) ? data.mainPlayer.uPosition : new VectorLF3(0f, 0f, 0f));
			bool flag = args["includeVeins"].AsBool(fallback: true);
			JsonValue jsonValue2 = JsonValue.NewArray();
			int num2 = 0;
			int num3 = 0;
			for (int i = 0; i < val.stars.Length; i++)
			{
				StarData val3 = val.stars[i];
				if (val3 == null || val3.planets == null)
				{
					continue;
				}
				for (int j = 0; j < val3.planets.Length; j++)
				{
					PlanetData val4 = val3.planets[j];
					if (val4 == null)
					{
						continue;
					}
					int num4;
					if (val4 != localPlanet)
					{
						if (val4.star != localStar)
						{
							VectorLF3 val5 = val2 - val4.uPosition;
							num4 = ((val5.magnitude < 14400000.0) ? 3 : 4);
						}
						else
						{
							num4 = 2;
						}
					}
					else
					{
						num4 = 1;
					}
					int num5 = num4;
					bool flag2 = num >= num5 || (val4.factory != null && num >= 1);
					if (flag2)
					{
						num2++;
					}
					JsonValue jsonValue3 = JsonValue.NewObject();
					jsonValue3.Set("id", val4.id);
					jsonValue3.Set("name", val4.displayName ?? val4.name ?? string.Empty);
					jsonValue3.Set("starId", val3.id);
					jsonValue3.Set("starName", val3.displayName ?? val3.name ?? string.Empty);
					jsonValue3.Set("type", ((object)val4.type/*cast due to constrained. prefix*/).ToString());
					jsonValue3.Set("orbitRadiusAu", GameToolFormat.Round(val4.orbitRadius, 3));
					jsonValue3.Set("orbitIndex", val4.orbitIndex);
					jsonValue3.Set("orbitalPeriod", GameToolFormat.Round(val4.orbitalPeriod));
					jsonValue3.Set("rotationPeriod", GameToolFormat.Round(val4.rotationPeriod));
					jsonValue3.Set("radius", GameToolFormat.Round(val4.radius, 0));
					jsonValue3.Set("theme", val4.theme);
					jsonValue3.Set("scanned", val4.scanned);
					jsonValue3.Set("observed", flag2);
					jsonValue3.Set("requiredObserveLevel", num5);
					jsonValue3.Set("observeLevel", num);
					bool flag3 = val4.factory != null;
					jsonValue3.Set("hasFactory", flag3);
					jsonValue3.Set("factoryLoaded", val4.factoryLoaded);
					if (flag3)
					{
						num3++;
						jsonValue3.Set("buildingCount", CountBuildings(val4.factory));
						JsonValue jsonValue4 = PowerSummary(val4.factory);
						if (jsonValue4 != null)
						{
							jsonValue3.Set("power", jsonValue4);
						}
					}
					if (flag)
					{
						if (flag2 && val4.scanned)
						{
							jsonValue3.Set("veins", VeinSummary(val4));
						}
						else
						{
							jsonValue3.Set("veinsHidden", value: true);
						}
					}
					jsonValue2.Add(jsonValue3);
				}
			}
			jsonValue.Set("available", value: true);
			jsonValue.Set("observeLevel", num);
			jsonValue.Set("planetCount", jsonValue2.Count);
			jsonValue.Set("observedCount", num2);
			jsonValue.Set("factoryCount", num3);
			jsonValue.Set("planets", jsonValue2);
			jsonValue.Set("note", "未观察的星球只返回基础轨道信息；veinsHidden=true 表示受宇宙探索等级限制。");
			jsonValue.Set("display", "银河 " + jsonValue2.Count + " 颗行星 · 已观察 " + num2 + " · 有工厂 " + num3);
			return new GameToolJobResult
			{
				Data = jsonValue
			};
		}

		private static int CountBuildings(PlanetFactory factory)
		{
			if (factory.entityPool == null)
			{
				return 0;
			}
			int num = Math.Min(factory.entityCursor, factory.entityPool.Length);
			int num2 = 0;
			for (int i = 1; i < num; i++)
			{
				if (factory.entityPool[i].id == i && factory.entityPool[i].protoId > 0)
				{
					num2++;
				}
			}
			return num2;
		}

		private static JsonValue PowerSummary(PlanetFactory factory)
		{
			PowerSystem powerSystem = factory.powerSystem;
			if (powerSystem == null || powerSystem.netPool == null)
			{
				return null;
			}
			long num = 0L;
			long num2 = 0L;
			long num3 = 0L;
			for (int i = 1; i < powerSystem.netCursor && i < powerSystem.netPool.Length; i++)
			{
				PowerNetwork val = powerSystem.netPool[i];
				if (val != null)
				{
					num += Math.Max(0L, val.energyRequired);
					num2 += Math.Max(0L, val.energyServed);
					num3 += Math.Max(0L, val.energyCapacity);
				}
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("demandKw", GameToolFormat.Round(GameToolFormat.Kw(num)));
			jsonValue.Set("servedKw", GameToolFormat.Round(GameToolFormat.Kw(num2)));
			jsonValue.Set("capacityKw", GameToolFormat.Round(GameToolFormat.Kw(num3)));
			jsonValue.Set("satisfactionPct", (num <= 0) ? 100.0 : GameToolFormat.Round((double)num2 * 100.0 / (double)num));
			return jsonValue;
		}

		private static JsonValue VeinSummary(PlanetData planet)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			VeinData[] runtimeVeinPool = planet.runtimeVeinPool;
			if (runtimeVeinPool == null)
			{
				return jsonValue;
			}
			int num = Math.Min(planet.runtimeVeinCursor, runtimeVeinPool.Length);
			Dictionary<int, long> dictionary = new Dictionary<int, long>();
			Dictionary<int, int> dictionary2 = new Dictionary<int, int>();
			for (int i = 1; i < num; i++)
			{
				VeinData val = runtimeVeinPool[i];
				if (val.id != 0 && val.productId > 0)
				{
					dictionary.TryGetValue(val.productId, out var value);
					dictionary[val.productId] = value + Math.Max(0, val.amount);
					dictionary2.TryGetValue(val.productId, out var value2);
					dictionary2[val.productId] = value2 + 1;
				}
			}
			List<int> list = new List<int>(dictionary.Keys);
			list.Sort();
			foreach (int item in list)
			{
				JsonValue jsonValue2 = JsonValue.NewObject();
				jsonValue2.Set("productId", item);
				jsonValue2.Set("name", GameToolFormat.ItemName(item));
				jsonValue2.Set("iconTag", GameToolFormat.ItemIconTag(item));
				jsonValue2.Set("amount", dictionary[item]);
				jsonValue2.Set("veins", dictionary2[item]);
				jsonValue.Add(jsonValue2);
			}
			return jsonValue;
		}
	}
}
