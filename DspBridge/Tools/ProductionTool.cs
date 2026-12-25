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
	internal sealed class ProductionTool : IGameToolHandler
	{
		private sealed class ProdEntry
		{
			public int Id;

			public string Name;

			public long Produced;

			public long Consumed;

			public long Stored;

			public long Net => Produced - Consumed;
		}

		public string Name => "game_get_production";

		public int TimeoutMs => 12000;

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
			ProductionStatistics val2 = ((GameMain.data != null) ? GameMain.data.statistics : null)?.production;
			int factoryIndex = val.factoryIndex;
			if (factory == null || val2 == null || factoryIndex < 0 || val2.factoryStatPool == null || factoryIndex >= val2.factoryStatPool.Length)
			{
				jsonValue.Set("statsPending", value: true);
				jsonValue.Set("items", JsonValue.NewArray());
				jsonValue.Set("shortageCount", 0);
				jsonValue.Set("surplusCount", 0);
				jsonValue.Set("display", "工厂/产线统计未就绪（远程行星或统计尚未建立）");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			FactoryProductionStat val3 = val2.factoryStatPool[factoryIndex];
			if (val3 == null)
			{
				jsonValue.Set("statsPending", value: true);
				jsonValue.Set("items", JsonValue.NewArray());
				jsonValue.Set("shortageCount", 0);
				jsonValue.Set("surplusCount", 0);
				jsonValue.Set("display", "产线统计尚未建立");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			string text = args["itemFilter"].AsString()?.Trim().ToLowerInvariant();
			List<ProdEntry> list = new List<ProdEntry>();
			int num = 1;
			int num2 = 6 + num;
			ItemProto[] array = (((Object)(object)LDB.items != (Object)null) ? ((ProtoSet<ItemProto>)(object)LDB.items).dataArray : null);
			if (array != null && val3.productIndices != null && val3.productPool != null)
			{
				foreach (ItemProto val4 in array)
				{
					if (val4 == null)
					{
						continue;
					}
					int iD = ((Proto)val4).ID;
					if (iD <= 0 || iD >= val3.productIndices.Length)
					{
						continue;
					}
					int num3 = val3.productIndices[iD];
					if (num3 <= 0 || num3 >= val3.productPool.Length)
					{
						continue;
					}
					ProductStat val5 = val3.productPool[num3];
					if (val5 == null || val5.total == null || val5.total.Length <= num2)
					{
						continue;
					}
					long num4 = val5.total[num];
					long num5 = val5.total[num2];
					if (num4 != 0L || num5 != 0L)
					{
						string text2 = ((!string.IsNullOrEmpty(((Proto)val4).name)) ? ((Proto)val4).name : GameToolFormat.ItemName(iD));
						if (text == null || text2.ToLowerInvariant().Contains(text) || iD.ToString(CultureInfo.InvariantCulture).Contains(text))
						{
							list.Add(new ProdEntry
							{
								Id = iD,
								Name = text2,
								Produced = num4,
								Consumed = num5,
								Stored = val5.storageCount
							});
						}
					}
				}
			}
			bool flag = false;
			if (list.Count == 0 && text == null)
			{
				List<ProdEntry> list2 = BuildInstalledEntries(factory);
				if (list2.Count > 0)
				{
					list.AddRange(list2);
					flag = true;
				}
			}
			list.Sort((ProdEntry a, ProdEntry b) =>
			{
				int num13 = a.Net.CompareTo(b.Net);
				return (num13 == 0) ? string.CompareOrdinal(a.Name, b.Name) : num13;
			});
			int num6 = 0;
			int num7 = 0;
			foreach (ProdEntry item in list)
			{
				if (item.Net < 0)
				{
					num6++;
				}
				else if (item.Net > 0)
				{
					num7++;
				}
			}
			int num8 = GameToolFormat.Offset(args);
			int num9 = GameToolFormat.Limit(args, 25);
			int count = list.Count;
			JsonValue jsonValue2 = JsonValue.NewArray();
			int num10 = 0;
			int num11 = num8;
			while (num11 < count && num10 < num9)
			{
				ProdEntry prodEntry = list[num11];
				JsonValue jsonValue3 = JsonValue.NewObject();
				jsonValue3.Set("id", prodEntry.Id);
				jsonValue3.Set("name", prodEntry.Name);
				jsonValue3.Set("iconTag", GameToolFormat.ItemIconTag(prodEntry.Id));
				jsonValue3.Set("producedPerMin", prodEntry.Produced);
				jsonValue3.Set("consumedPerMin", prodEntry.Consumed);
				jsonValue3.Set("netPerMin", prodEntry.Net);
				jsonValue3.Set("stored", prodEntry.Stored);
				if (prodEntry.Net < 0 && prodEntry.Stored > 0)
				{
					jsonValue3.Set("minutesOfStock", GameToolFormat.Round((double)prodEntry.Stored / (double)(-prodEntry.Net)));
				}
				else
				{
					jsonValue3.Set("minutesOfStock", -1);
				}
				jsonValue2.Add(jsonValue3);
				num11++;
				num10++;
			}
			jsonValue.Set("statsPending", value: false);
			jsonValue.Set("items", jsonValue2);
			jsonValue.Set("total", count);
			jsonValue.Set("offset", num8);
			jsonValue.Set("limit", num9);
			jsonValue.Set("shortageCount", num6);
			jsonValue.Set("surplusCount", num7);
			jsonValue.Set("truncated", num8 + num10 < count);
			jsonValue.Set("nextOffset", (num8 + num10 < count) ? (num8 + num10) : (-1));
			jsonValue.Set("powerSatisfactionPct", GameToolFormat.Round(GameToolFormat.PowerSatisfactionPct(factory)));
			int num12 = CountBuildings(factory);
			jsonValue.Set("buildingCount", num12);
			jsonValue.Set("statsEmpty", flag || list.Count == 0);
			JsonValue jsonValue4 = jsonValue;
			string value;
			if (flag)
			{
				value = "installed";
			}
			else
			{
				value = ((list.Count > 0) ? "stats" : "none");
			}
			jsonValue4.Set("basis", value);
			string value2;
			if (list.Count > 0)
			{
				ProdEntry prodEntry2 = list[0];
				value2 = (flag ? "装机估算" : ("缺料 " + num6.ToString(CultureInfo.InvariantCulture) + " 种")) + " · 首项 " + prodEntry2.Name + " " + prodEntry2.Net.ToString(CultureInfo.InvariantCulture) + "/min · 电力满足 " + GameToolFormat.Round(GameToolFormat.PowerSatisfactionPct(factory), 0).ToString("0", CultureInfo.InvariantCulture) + "%";
				if (flag)
				{
					jsonValue.Set("hint", "统计 1 分钟桶为空，以上是按装配机与配方算的装机产能，不是实际产出。");
				}
			}
			else
			{
				jsonValue.Set("hint", "产线统计暂无数据（刚读档或游戏暂停时常见）。这不等于没有产线；用 game_analyze_area 查看该区域的装机产能与配方。");
				value2 = ((num12 > 0) ? ("统计暂无数据 · 建筑 " + num12.ToString(CultureInfo.InvariantCulture) + " 座 · 用 game_analyze_area 看装机产能") : "统计暂无数据");
			}
			jsonValue.Set("display", value2);
			return new GameToolJobResult
			{
				Data = jsonValue,
				Truncated = (num8 + num10 < count),
				NextOffset = ((num8 + num10 < count) ? (num8 + num10) : (-1))
			};
		}

		private static List<ProdEntry> BuildInstalledEntries(PlanetFactory factory)
		{
			List<ProdEntry> list = new List<ProdEntry>();
			FactorySystem val = factory?.factorySystem;
			if (val == null || val.assemblerPool == null || (Object)(object)LDB.recipes == (Object)null)
			{
				return list;
			}
			Dictionary<int, double> dictionary = new Dictionary<int, double>();
			Dictionary<int, double> dictionary2 = new Dictionary<int, double>();
			int num = Math.Min(factory.entityCursor, factory.entityPool.Length);
			for (int i = 1; i < num; i++)
			{
				EntityData val2 = factory.entityPool[i];
				if (val2.id != i || val2.assemblerId <= 0 || val2.assemblerId >= val.assemblerPool.Length)
				{
					continue;
				}
				AssemblerComponent val3 = val.assemblerPool[val2.assemblerId];
				if (val3.recipeId > 0)
				{
					RecipeProto val4 = ((ProtoSet<RecipeProto>)(object)LDB.recipes).Select(val3.recipeId);
					if (val4 != null && val4.TimeSpend > 0)
					{
						double craftsPerMin = 60.0 / ((double)val4.TimeSpend / 60.0) * ((double)val3.speed / 10000.0);
						AddAmounts(dictionary, val4.Results, val4.ResultCounts, craftsPerMin);
						AddAmounts(dictionary2, val4.Items, val4.ItemCounts, craftsPerMin);
					}
				}
			}
			HashSet<int> hashSet = new HashSet<int>();
			foreach (int key in dictionary.Keys)
			{
				hashSet.Add(key);
			}
			foreach (int key2 in dictionary2.Keys)
			{
				hashSet.Add(key2);
			}
			foreach (int item in hashSet)
			{
				dictionary.TryGetValue(item, out var value);
				dictionary2.TryGetValue(item, out var value2);
				if (!(value <= 0.0) || !(value2 <= 0.0))
				{
					list.Add(new ProdEntry
					{
						Id = item,
						Name = GameToolFormat.ItemName(item),
						Produced = (long)Math.Round(value),
						Consumed = (long)Math.Round(value2),
						Stored = 0L
					});
				}
			}
			return list;
		}

		private static void AddAmounts(Dictionary<int, double> target, int[] ids, int[] counts, double craftsPerMin)
		{
			if (ids == null || counts == null)
			{
				return;
			}
			int num = Math.Min(ids.Length, counts.Length);
			for (int i = 0; i < num; i++)
			{
				int num2 = ids[i];
				if (num2 > 0 && counts[i] > 0)
				{
					target.TryGetValue(num2, out var value);
					target[num2] = value + (double)counts[i] * craftsPerMin;
				}
			}
		}

		private static int CountBuildings(PlanetFactory factory)
		{
			if (factory == null || factory.entityPool == null)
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
	}
}
