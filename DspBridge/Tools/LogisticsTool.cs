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
	internal sealed class LogisticsTool : IGameToolHandler
	{
		private sealed class ItemAgg
		{
			public long Supply;

			public long Demand;

			public int Stations;
		}

		private sealed class SlotAgg
		{
			public long Supply;

			public long Demand;
		}

		private sealed class StationItemView
		{
			public JsonValue value;

			public Dictionary<int, SlotAgg> aggregates;
		}

		private const int MaxStations = 40;

		public string Name => "game_get_logistics";

		public int TimeoutMs => 20000;

		public IGameToolJob Start(JsonValue args)
		{
			return new OneShotJob(() => Build(args));
		}

		private static GameToolJobResult Build(JsonValue args)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			GalaxyData val = GameMain.data?.galaxy;
			if (val == null || val.stars == null)
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("display", "银河数据尚未加载");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			string text = args["itemFilter"].AsString();
			string filterLower = text?.Trim().ToLowerInvariant();
			int num = args["planetId"].AsInt();
			int num2 = Math.Max(0, args["offset"].AsInt());
			int num3 = Math.Min(40, Math.Max(1, args["limit"].AsInt(20)));
			List<JsonValue> list = new List<JsonValue>();
			Dictionary<int, ItemAgg> itemAgg = new Dictionary<int, ItemAgg>();
			int num4 = 0;
			int num5 = 0;
			for (int i = 0; i < val.stars.Length; i++)
			{
				StarData val2 = val.stars[i];
				if (val2 == null || val2.planets == null)
				{
					continue;
				}
				for (int j = 0; j < val2.planets.Length; j++)
				{
					PlanetData val3 = val2.planets[j];
					if (val3 == null || val3.factory == null || (num > 0 && val3.id != num))
					{
						continue;
					}
					PlanetTransport transport = val3.factory.transport;
					if (transport == null || transport.stationPool == null)
					{
						continue;
					}
					int num6 = Math.Min(transport.stationCursor, transport.stationPool.Length);
					for (int k = 1; k < num6; k++)
					{
						StationComponent val4 = transport.stationPool[k];
						if (val4 == null || val4.id == 0)
						{
							continue;
						}
						num4++;
						StationItemView stationItemView = StationItems(val4, filterLower);
						if (stationItemView == null || stationItemView.aggregates.Count == 0)
						{
							continue;
						}
						num5++;
						if (num5 <= num2 || list.Count >= num3)
						{
							continue;
						}
						JsonValue jsonValue2 = JsonValue.NewObject();
						jsonValue2.Set("planetId", val3.id);
						jsonValue2.Set("planetName", val3.displayName ?? val3.name ?? string.Empty);
						jsonValue2.Set("stationId", val4.id);
						jsonValue2.Set("isStellar", val4.isStellar);
						jsonValue2.Set("isCollector", val4.isCollector);
						jsonValue2.Set("warperCount", val4.warperCount);
						jsonValue2.Set("idleShipCount", val4.idleShipCount);
						jsonValue2.Set("workShipCount", val4.workShipCount);
						jsonValue2.Set("idleDroneCount", val4.idleDroneCount);
						jsonValue2.Set("workDroneCount", val4.workDroneCount);
						jsonValue2.Set("items", stationItemView.value);
						list.Add(jsonValue2);
						foreach (KeyValuePair<int, SlotAgg> aggregate in stationItemView.aggregates)
						{
							if (!itemAgg.TryGetValue(aggregate.Key, out var value))
							{
								value = new ItemAgg();
								itemAgg[aggregate.Key] = value;
							}
							value.Supply += aggregate.Value.Supply;
							value.Demand += aggregate.Value.Demand;
							value.Stations++;
						}
					}
				}
			}
			JsonValue jsonValue3 = JsonValue.NewArray();
			List<int> list2 = new List<int>(itemAgg.Keys);
			list2.Sort((int a, int b) => itemAgg[b].Supply.CompareTo(itemAgg[a].Supply));
			for (int num7 = 0; num7 < list2.Count && num7 < 40; num7++)
			{
				int num8 = list2[num7];
				ItemAgg itemAgg2 = itemAgg[num8];
				JsonValue jsonValue4 = JsonValue.NewObject();
				jsonValue4.Set("itemId", num8);
				jsonValue4.Set("name", GameToolFormat.ItemName(num8));
				jsonValue4.Set("iconTag", GameToolFormat.ItemIconTag(num8));
				jsonValue4.Set("supply", itemAgg2.Supply);
				jsonValue4.Set("demand", itemAgg2.Demand);
				jsonValue4.Set("stations", itemAgg2.Stations);
				jsonValue3.Add(jsonValue4);
			}
			JsonValue jsonValue5 = JsonValue.NewArray();
			foreach (JsonValue item in list)
			{
				jsonValue5.Add(item);
			}
			jsonValue.Set("available", value: true);
			jsonValue.Set("itemFilter", text);
			jsonValue.Set("totalStations", num4);
			jsonValue.Set("matchedStations", num5);
			jsonValue.Set("offset", num2);
			jsonValue.Set("limit", num3);
			jsonValue.Set("items", jsonValue3);
			jsonValue.Set("stations", jsonValue5);
			jsonValue.Set("display", "物流塔 " + num5 + "/" + num4 + " 座匹配 · 物品 " + list2.Count + " 种");
			return new GameToolJobResult
			{
				Data = jsonValue
			};
		}

		private static StationItemView StationItems(StationComponent station, string filterLower)
		{
			StationItemView stationItemView = new StationItemView
			{
				value = JsonValue.NewArray(),
				aggregates = new Dictionary<int, SlotAgg>()
			};
			JsonValue value = stationItemView.value;
			Dictionary<int, SlotAgg> aggregates = stationItemView.aggregates;
			if (station.storage == null)
			{
				return stationItemView;
			}
			for (int i = 0; i < station.storage.Length; i++)
			{
				StationStore val = station.storage[i];
				if (val.itemId <= 0)
				{
					continue;
				}
				string text = GameToolFormat.ItemName(val.itemId);
				if (filterLower == null || text.ToLowerInvariant().Contains(filterLower) || val.itemId.ToString(CultureInfo.InvariantCulture).Contains(filterLower))
				{
					JsonValue jsonValue = JsonValue.NewObject();
					jsonValue.Set("itemId", val.itemId);
					jsonValue.Set("name", text);
					jsonValue.Set("iconTag", GameToolFormat.ItemIconTag(val.itemId));
					jsonValue.Set("count", val.count);
					jsonValue.Set("max", val.max);
					jsonValue.Set("inTransit", val.inc);
					jsonValue.Set("localLogic", ((object)val.localLogic/*cast due to constrained. prefix*/).ToString());
					jsonValue.Set("remoteLogic", ((object)val.remoteLogic/*cast due to constrained. prefix*/).ToString());
					value.Add(jsonValue);
					if (!aggregates.TryGetValue(val.itemId, out var value2))
					{
						value2 = new SlotAgg();
						aggregates[val.itemId] = value2;
					}
					if ((int)val.remoteLogic == 1)
					{
						value2.Supply += val.count;
					}
					if ((int)val.remoteLogic == 2)
					{
						value2.Demand += Math.Max(0, val.max - val.count);
					}
				}
			}
			return stationItemView;
		}
	}
}
