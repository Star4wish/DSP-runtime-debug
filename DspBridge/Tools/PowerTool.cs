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
	internal sealed class PowerTool : IGameToolHandler
	{
		public string Name => "game_get_power";

		public int TimeoutMs => 6000;

		public IGameToolJob Start(JsonValue args)
		{
			return new OneShotJob(() => Build(args));
		}

		private static GameToolJobResult Build(JsonValue args)
		{
			PlanetData val = GameToolFormat.ResolvePlanet(args);
			if (val == null)
			{
				throw new ArgumentException("找不到行星");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("planetId", val.id);
			jsonValue.Set("planetName", val.displayName ?? val.name ?? string.Empty);
			PlanetFactory factory = val.factory;
			if (factory == null || factory.powerSystem == null)
			{
				jsonValue.Set("factoryLoaded", value: false);
				jsonValue.Set("demandKw", 0);
				jsonValue.Set("servedKw", 0);
				jsonValue.Set("capacityKw", 0);
				jsonValue.Set("storedKwh", 0);
				jsonValue.Set("accumulatorKw", 0);
				jsonValue.Set("satisfactionPct", 0);
				jsonValue.Set("nets", JsonValue.NewArray());
				jsonValue.Set("display", "工厂未加载（远程行星）");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			PowerSystem powerSystem = factory.powerSystem;
			PowerNetwork[] netPool = powerSystem.netPool;
			long num = 0L;
			long num2 = 0L;
			long num3 = 0L;
			long num4 = 0L;
			long num5 = 0L;
			JsonValue jsonValue2 = JsonValue.NewArray();
			if (netPool != null)
			{
				for (int i = 1; i < powerSystem.netCursor && i < netPool.Length; i++)
				{
					PowerNetwork val2 = netPool[i];
					if (val2 != null)
					{
						num += Math.Max(0L, val2.energyRequired);
						num2 += Math.Max(0L, val2.energyServed);
						num3 += Math.Max(0L, val2.energyCapacity);
						num4 += Math.Max(0L, val2.energyStored);
						num5 += val2.energyAccumulated;
						JsonValue jsonValue3 = JsonValue.NewObject();
						jsonValue3.Set("id", val2.id);
						jsonValue3.Set("demandKw", GameToolFormat.Round(GameToolFormat.Kw(val2.energyRequired), 2));
						jsonValue3.Set("servedKw", GameToolFormat.Round(GameToolFormat.Kw(val2.energyServed), 2));
						jsonValue3.Set("capacityKw", GameToolFormat.Round(GameToolFormat.Kw(val2.energyCapacity), 2));
						jsonValue3.Set("storedKwh", GameToolFormat.Round(GameToolFormat.Kwh(val2.energyStored), 2));
						jsonValue3.Set("accumulatorKw", GameToolFormat.Round(GameToolFormat.Kw(val2.energyAccumulated), 2));
						jsonValue3.Set("satisfactionPct", (val2.energyRequired > 0) ? GameToolFormat.Round((double)val2.energyServed * 100.0 / (double)val2.energyRequired) : 100.0);
						jsonValue2.Add(jsonValue3);
					}
				}
			}
			double num6 = GameToolFormat.Kw(num);
			double num7 = GameToolFormat.Kw(num2);
			double num8 = GameToolFormat.Kw(num3);
			double value = GameToolFormat.Kwh(num4);
			double value2 = ((num > 0) ? ((double)num2 * 100.0 / (double)num) : 100.0);
			jsonValue.Set("factoryLoaded", value: true);
			jsonValue.Set("demandKw", GameToolFormat.Round(num6, 2));
			jsonValue.Set("servedKw", GameToolFormat.Round(num7, 2));
			jsonValue.Set("capacityKw", GameToolFormat.Round(num8, 2));
			jsonValue.Set("storedKwh", GameToolFormat.Round(value, 2));
			jsonValue.Set("accumulatorKw", GameToolFormat.Round(GameToolFormat.Kw(num5), 2));
			jsonValue.Set("satisfactionPct", GameToolFormat.Round(value2));
			jsonValue.Set("demandDisplay", GameToolFormat.PowerDisplay(num6));
			jsonValue.Set("servedDisplay", GameToolFormat.PowerDisplay(num7));
			jsonValue.Set("capacityDisplay", GameToolFormat.PowerDisplay(num8));
			jsonValue.Set("nets", jsonValue2);
			jsonValue.Set("generatorCount", Math.Max(0, powerSystem.genCursor - 1));
			jsonValue.Set("consumerCount", Math.Max(0, powerSystem.consumerCursor - 1));
			jsonValue.Set("accumulatorCount", Math.Max(0, powerSystem.accCursor - 1));
			jsonValue.Set("display", "需求 " + GameToolFormat.PowerDisplay(num6) + " · 满足 " + GameToolFormat.Round(value2, 0).ToString("0", CultureInfo.InvariantCulture) + "% · 储能 " + GameToolFormat.Round(value, 0).ToString("0", CultureInfo.InvariantCulture) + " kWh");
			return new GameToolJobResult
			{
				Data = jsonValue
			};
		}
	}
}
