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
	internal sealed class PlayerTool : IGameToolHandler
	{
		public string Name => "game_get_player";

		public int TimeoutMs => 6000;

		public IGameToolJob Start(JsonValue args)
		{
			return new OneShotJob(() => Build(args));
		}

		private static GameToolJobResult Build(JsonValue args)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			Player val = ((GameMain.data != null) ? GameMain.data.mainPlayer : null);
			if (val == null)
			{
				jsonValue.Set("display", "玩家对象尚未就绪");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			Mecha mecha = val.mecha;
			JsonValue jsonValue2 = JsonValue.NewObject();
			if (mecha != null)
			{
				double coreEnergyCap = mecha.coreEnergyCap;
				double coreEnergy = mecha.coreEnergy;
				jsonValue2.Set("coreEnergy", GameToolFormat.Round(coreEnergy, 0));
				jsonValue2.Set("coreEnergyCap", GameToolFormat.Round(coreEnergyCap, 0));
				jsonValue2.Set("coreEnergyPct", (coreEnergyCap > 0.0) ? GameToolFormat.Round(coreEnergy * 100.0 / coreEnergyCap) : 0.0);
				jsonValue2.Set("reactorEnergy", GameToolFormat.Round(mecha.reactorEnergy, 0));
				jsonValue2.Set("shieldEnergy", mecha.energyShieldEnergy);
				jsonValue2.Set("shieldCapacity", mecha.energyShieldCapacity);
				jsonValue2.Set("shieldPct", (mecha.energyShieldCapacity > 0) ? GameToolFormat.Round((double)mecha.energyShieldEnergy * 100.0 / (double)mecha.energyShieldCapacity) : 0.0);
			}
			jsonValue.Set("mecha", jsonValue2);
			GameToolFormat.SetLocation(jsonValue, GameMain.localPlanet, val.position);
			List<JsonValue> list = new List<JsonValue>();
			StorageComponent package = val.package;
			if (package != null && package.grids != null)
			{
				int num = ((package.size > 0) ? Math.Min(package.size, package.grids.Length) : package.grids.Length);
				for (int i = 0; i < num; i++)
				{
					GRID val2 = package.grids[i];
					if (val2.itemId > 0 && val2.count > 0)
					{
						JsonValue jsonValue3 = JsonValue.NewObject();
						jsonValue3.Set("id", val2.itemId);
						jsonValue3.Set("name", GameToolFormat.ItemName(val2.itemId));
						jsonValue3.Set("iconTag", GameToolFormat.ItemIconTag(val2.itemId));
						jsonValue3.Set("count", val2.count);
						list.Add(jsonValue3);
					}
				}
			}
			int num2 = GameToolFormat.Offset(args);
			int num3 = GameToolFormat.Limit(args, 40);
			int count = list.Count;
			JsonValue[] array = new JsonValue[0];
			int num4 = 0;
			if (num2 < count)
			{
				num4 = Math.Min(num3, count - num2);
				array = new JsonValue[num4];
				for (int j = 0; j < num4; j++)
				{
					array[j] = list[num2 + j];
				}
			}
			JsonValue jsonValue4 = JsonValue.NewObject();
			JsonValue jsonValue5 = JsonValue.NewArray();
			JsonValue[] array2 = array;
			foreach (JsonValue value in array2)
			{
				jsonValue5.Add(value);
			}
			jsonValue4.Set("items", jsonValue5);
			jsonValue4.Set("total", count);
			jsonValue4.Set("offset", num2);
			jsonValue4.Set("limit", num3);
			jsonValue4.Set("truncated", num2 + num4 < count);
			jsonValue4.Set("nextOffset", (num2 + num4 < count) ? (num2 + num4) : (-1));
			jsonValue.Set("inventory", jsonValue4);
			double value2 = ((mecha != null && mecha.coreEnergyCap > 0.0) ? (mecha.coreEnergy * 100.0 / mecha.coreEnergyCap) : 0.0);
			jsonValue.Set("display", "能量 " + GameToolFormat.Round(value2, 0).ToString("0", CultureInfo.InvariantCulture) + "% · 背包 " + count.ToString(CultureInfo.InvariantCulture) + " 种");
			return new GameToolJobResult
			{
				Data = jsonValue,
				Truncated = (num2 + num4 < count),
				NextOffset = ((num2 + num4 < count) ? (num2 + num4) : (-1))
			};
		}
	}
}
