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
	internal sealed class EntityTool : IGameToolHandler
	{
		private const int MaxBatch = 10;

		private static readonly HashSet<string> CoreFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "core" };

		public string Name => "game_get_entity";

		public int TimeoutMs => 6000;

		public IGameToolJob Start(JsonValue args)
		{
			PlanetData planet = GameToolFormat.ResolvePlanet(args);
			if (planet == null)
			{
				throw new ArgumentException("找不到行星");
			}
			HashSet<string> fields = ParseFields(args);
			int expectProtoId = args["expectProtoId"].AsInt();
			List<int> entityIds = ParseEntityIds(args);
			if (entityIds != null)
			{
				if (entityIds.Count > 10)
				{
					throw new ArgumentException("entityIds 一次最多 " + 10.ToString(CultureInfo.InvariantCulture) + " 个");
				}
				return new OneShotJob(() => BuildMany(planet, entityIds, expectProtoId, fields ?? CoreFields));
			}
			int entityId = args["entityId"].AsInt();
			if (entityId <= 0)
			{
				// 盲区修复③：省略 entityId 时默认取玩家当前悬停/检视的实体。
				entityId = EntityToolUtil.CurrentInspectEntityId();
				if (entityId <= 0)
				{
					throw new ArgumentException("entityId 必须是正整数，或传 entityIds[]；当前也没有悬停/检视的实体（actionInspect.inspectId=0）");
				}
			}
			int resolvedId = entityId;
			return new OneShotJob(() => new GameToolJobResult
			{
				Data = BuildData(planet, resolvedId, expectProtoId, fields)
			});
		}

		private static JsonValue BuildData(PlanetData planet, int entityId, int expectProtoId, HashSet<string> fields)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("planetId", planet.id);
			jsonValue.Set("entityId", entityId);
			PlanetFactory factory = planet.factory;
			if (factory == null || factory.entityPool == null)
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("reason", "factory_not_loaded");
				jsonValue.Set("display", "该行星的工厂尚未加载（远程行星只能看矿脉）");
				return jsonValue;
			}
			if (!EntityToolUtil.HasEntity(factory, entityId))
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("reason", "not_found");
				jsonValue.Set("display", "没有这个 id 的建筑");
				return jsonValue;
			}
			EntityData val = factory.entityPool[entityId];
			if (val.id != entityId || val.protoId <= 0)
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("reason", "empty_slot");
				jsonValue.Set("display", "该 id 目前没有建筑（可能已被拆除）");
				return jsonValue;
			}
			jsonValue.Set("available", value: true);
			jsonValue.Set("protoId", val.protoId);
			jsonValue.Set("protoName", EntityToolUtil.ProtoName(val.protoId));
			jsonValue.Set("iconTag", GameToolFormat.ItemIconTag(val.protoId));
			jsonValue.Set("category", EntityToolUtil.Category(val));
			GameToolFormat.SetLocation(jsonValue, planet, val.pos);
			jsonValue.Set("yaw", GameToolFormat.Round(val.rot.eulerAngles.y));
			jsonValue.Set("power", EntityToolUtil.PowerOf(factory, val));
			if (expectProtoId > 0 && expectProtoId != val.protoId)
			{
				jsonValue.Set("stale", value: true);
				jsonValue.Set("expectProtoId", expectProtoId);
			}
			AppendCategoryDetail(jsonValue, factory, val, fields);
			if (Wants(fields, "components"))
			{
				AppendComponents(jsonValue, factory, val);
			}
			jsonValue.Set("display", BuildDisplay(jsonValue));
			return jsonValue;
		}

		private static GameToolJobResult BuildMany(PlanetData planet, List<int> entityIds, int expectProtoId, HashSet<string> fields)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			foreach (int entityId in entityIds)
			{
				jsonValue.Add(BuildData(planet, entityId, expectProtoId, fields));
			}
			JsonValue jsonValue2 = JsonValue.NewObject();
			jsonValue2.Set("planetId", planet.id);
			jsonValue2.Set("count", entityIds.Count);
			jsonValue2.Set("entities", jsonValue);
			jsonValue2.Set("display", "已读取 " + entityIds.Count.ToString(CultureInfo.InvariantCulture) + " 个建筑（批量默认只含核心字段，可用 fields 展开）");
			return new GameToolJobResult
			{
				Data = jsonValue2
			};
		}

		private static HashSet<string> ParseFields(JsonValue args)
		{
			JsonValue jsonValue = args["fields"];
			if (jsonValue == null || jsonValue.IsNull)
			{
				return null;
			}
			if (!jsonValue.IsArray && !jsonValue.IsString)
			{
				throw new ArgumentException("fields 必须是字符串或字符串数组");
			}
			HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (jsonValue.IsArray)
			{
				for (int i = 0; i < jsonValue.Count; i++)
				{
					string text = jsonValue[i].AsString();
					if (!string.IsNullOrWhiteSpace(text))
					{
						hashSet.Add(text.Trim());
					}
				}
			}
			else
			{
				string text2 = jsonValue.AsString();
				if (!string.IsNullOrWhiteSpace(text2))
				{
					string[] array = text2.Split(new char[3] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
					foreach (string text3 in array)
					{
						hashSet.Add(text3.Trim());
					}
				}
			}
			if (hashSet.Count <= 0)
			{
				return null;
			}
			return hashSet;
		}

		private static List<int> ParseEntityIds(JsonValue args)
		{
			JsonValue jsonValue = args["entityIds"];
			if (jsonValue == null || jsonValue.IsNull)
			{
				return null;
			}
			if (!jsonValue.IsArray && !jsonValue.IsString)
			{
				throw new ArgumentException("entityIds 必须是整数数组或逗号分隔字符串");
			}
			List<int> list = new List<int>();
			if (jsonValue.IsArray)
			{
				for (int i = 0; i < jsonValue.Count; i++)
				{
					int num = jsonValue[i].AsInt();
					if (num > 0 && !list.Contains(num))
					{
						list.Add(num);
					}
				}
			}
			else
			{
				string text = jsonValue.AsString();
				if (!string.IsNullOrWhiteSpace(text))
				{
					string[] array = text.Split(new char[3] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
					for (int j = 0; j < array.Length; j++)
					{
						if (int.TryParse(array[j], NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) && result > 0 && !list.Contains(result))
						{
							list.Add(result);
						}
					}
				}
			}
			if (list.Count <= 0)
			{
				return null;
			}
			return list;
		}

		private static bool Wants(HashSet<string> fields, string section)
		{
			if (fields != null && !fields.Contains("all"))
			{
				return fields.Contains(section);
			}
			return true;
		}

		private static void AppendCategoryDetail(JsonValue data, PlanetFactory factory, EntityData entity, HashSet<string> fields)
		{
			FactorySystem factorySystem = factory.factorySystem;
			if (Wants(fields, "assembler") && entity.assemblerId > 0 && factorySystem != null && factorySystem.assemblerPool != null && entity.assemblerId < factorySystem.assemblerPool.Length)
			{
				AssemblerComponent val = factorySystem.assemblerPool[entity.assemblerId];
				JsonValue jsonValue = JsonValue.NewObject();
				jsonValue.Set("recipeId", val.recipeId);
				jsonValue.Set("recipeName", EntityToolUtil.RecipeName(val.recipeId));
				jsonValue.Set("recipeSeconds", EntityToolUtil.RecipeSeconds(val.recipeId));
				jsonValue.Set("speedMultiplier", GameToolFormat.Round((double)val.speed / 10000.0, 2));
				double num = EntityToolUtil.RecipeSeconds(val.recipeId);
				jsonValue.Set("craftsPerMin", (num > 0.0) ? GameToolFormat.Round(3600.0 / num * ((double)val.speed / 10000.0), 2) : 0.0);
				jsonValue.Set("cycleCount", val.cycleCount);
				jsonValue.Set("extraCycleCount", val.extraCycleCount);
				jsonValue.Set("working", val.time > 0);
				jsonValue.Set("replicating", val.replicating);
				jsonValue.Set("extraSpeed", val.extraSpeed);
				double num2 = ((val.speedOverride > 0) ? (1.0 + (double)val.extraSpeed * 0.1 / (double)val.speedOverride) : 1.0);
				double num3 = ((num > 0.0) ? (3600.0 / num * ((double)val.speed / 10000.0)) : 0.0);
				jsonValue.Set("productPerMin", val.replicating ? GameToolFormat.Round(num3 * num2, 2) : 0.0);
				jsonValue.Set("forceAccMode", val.forceAccMode);
				RecipeProto val2 = ((val.recipeId > 0 && (Object)(object)LDB.recipes != (Object)null) ? ((ProtoSet<RecipeProto>)(object)LDB.recipes).Select(val.recipeId) : null);
				JsonValue jsonValue2 = JsonValue.NewArray();
				bool flag = false;
				if (val2 != null && val2.Items != null)
				{
					for (int i = 0; i < val2.Items.Length; i++)
					{
						int num4 = val2.Items[i];
						if (num4 > 0)
						{
							JsonValue jsonValue3 = JsonValue.NewObject();
							jsonValue3.Set("itemId", num4);
							jsonValue3.Set("name", EntityToolUtil.ProtoName(num4));
							jsonValue3.Set("iconTag", GameToolFormat.ItemIconTag(num4));
							int num5 = ((val.served != null && i < val.served.Length) ? val.served[i] : 0);
							int num6 = ((val.needs != null && i < val.needs.Length) ? val.needs[i] : 0);
							int value = ((val.incServed != null && i < val.incServed.Length) ? val.incServed[i] : 0);
							jsonValue3.Set("count", num5);
							jsonValue3.Set("needed", num6);
							jsonValue3.Set("incServed", value);
							if (num5 < num6)
							{
								flag = true;
							}
							jsonValue2.Add(jsonValue3);
						}
					}
				}
				jsonValue.Set("inputs", jsonValue2);
				JsonValue jsonValue4 = JsonValue.NewArray();
				if (val2 != null && val2.Results != null)
				{
					for (int j = 0; j < val2.Results.Length; j++)
					{
						int num7 = val2.Results[j];
						if (num7 > 0)
						{
							JsonValue jsonValue5 = JsonValue.NewObject();
							jsonValue5.Set("itemId", num7);
							jsonValue5.Set("name", EntityToolUtil.ProtoName(num7));
							jsonValue5.Set("iconTag", GameToolFormat.ItemIconTag(num7));
							jsonValue5.Set("count", (val.produced != null && j < val.produced.Length) ? val.produced[j] : 0);
							jsonValue4.Add(jsonValue5);
						}
					}
				}
				jsonValue.Set("outputs", jsonValue4);
				double num8 = NetworkSatisfactionPct(factory, ConsumerNetworkId(factory, entity));
				jsonValue.Set("powerSatisfactionPct", num8);
				string value2;
				if (val.time > 0)
				{
					value2 = "working";
				}
				else if (flag)
				{
					value2 = "missing_input";
				}
				else
				{
					value2 = ((!(num8 >= 0.0) || !(num8 < 99.0)) ? "idle" : "no_power");
				}
				jsonValue.Set("status", value2);
				data.Set("assembler", jsonValue);
			}
			if (Wants(fields, "miner") && entity.minerId > 0 && factorySystem != null && factorySystem.minerPool != null && entity.minerId < factorySystem.minerPool.Length)
			{
				MinerComponent val3 = factorySystem.minerPool[entity.minerId];
				JsonValue jsonValue6 = JsonValue.NewObject();
				jsonValue6.Set("productId", val3.productId);
				jsonValue6.Set("productName", EntityToolUtil.ProtoName(val3.productId));
				jsonValue6.Set("productCount", val3.productCount);
				jsonValue6.Set("period", val3.period);
				jsonValue6.Set("orePerMin", (val3.period > 0) ? GameToolFormat.Round((double)val3.productCount * 3600.0 / (double)val3.period) : 0.0);
				jsonValue6.Set("veinCount", val3.veinCount);
				jsonValue6.Set("totalVeinAmount", val3.totalVeinAmount);
				jsonValue6.Set("workstate", ((object)val3.workstate/*cast due to constrained. prefix*/).ToString());
				data.Set("miner", jsonValue6);
			}
			if (Wants(fields, "inserter") && entity.inserterId > 0 && factorySystem != null && factorySystem.inserterPool != null && entity.inserterId < factorySystem.inserterPool.Length)
			{
				InserterComponent val4 = factorySystem.inserterPool[entity.inserterId];
				JsonValue jsonValue7 = JsonValue.NewObject();
				jsonValue7.Set("grade", val4.grade);
				jsonValue7.Set("bidirectional", val4.bidirectional);
				jsonValue7.Set("stage", ((object)val4.stage/*cast due to constrained. prefix*/).ToString());
				jsonValue7.Set("filterItemId", val4.filter);
				jsonValue7.Set("filterItemName", (val4.filter > 0) ? EntityToolUtil.ProtoName(val4.filter) : string.Empty);
				jsonValue7.Set("pickTarget", val4.pickTarget);
				jsonValue7.Set("insertTarget", val4.insertTarget);
				jsonValue7.Set("pickTargetName", TargetName(factory, val4.pickTarget));
				jsonValue7.Set("insertTargetName", TargetName(factory, val4.insertTarget));
				jsonValue7.Set("handItemId", val4.itemId);
				jsonValue7.Set("handItemName", (val4.itemId > 0) ? EntityToolUtil.ProtoName(val4.itemId) : string.Empty);
				jsonValue7.Set("handItemCount", val4.itemCount);
				jsonValue7.Set("handItemInc", val4.itemInc);
				jsonValue7.Set("stackCount", val4.stackCount);
				jsonValue7.Set("canStack", val4.canStack);
				jsonValue7.Set("stackInput", val4.stackInput);
				jsonValue7.Set("stackOutput", val4.stackOutput);
				jsonValue7.Set("delay", val4.delay);
				data.Set("inserter", jsonValue7);
			}
			if (Wants(fields, "belt") && entity.beltId > 0 && factory.cargoTraffic != null && factory.cargoTraffic.beltPool != null && entity.beltId < factory.cargoTraffic.beltPool.Length)
			{
				BeltComponent val5 = factory.cargoTraffic.beltPool[entity.beltId];
				JsonValue jsonValue8 = JsonValue.NewObject();
				jsonValue8.Set("itemsPerSec", GameToolFormat.Round((double)val5.speed * 60.0 / 10.0, 2));
				jsonValue8.Set("segLength", val5.segLength);
				jsonValue8.Set("rangeFrom", val5.segIndex);
				jsonValue8.Set("rangeTo", val5.segIndex + val5.segLength - 1);
				jsonValue8.Set("nodeIndex", val5.segIndex + val5.segPivotOffset);
				jsonValue8.Set("pathId", val5.segPathId);
				CargoTraffic cargoTraffic = factory.cargoTraffic;
				if (cargoTraffic != null && cargoTraffic.pathPool != null && val5.segPathId > 0 && val5.segPathId < cargoTraffic.pathPool.Length && cargoTraffic.pathPool[val5.segPathId] != null)
				{
					CargoPath val6 = cargoTraffic.pathPool[val5.segPathId];
					jsonValue8.Set("pathCapacity", val6.cargoCapacity);
					jsonValue8.Set("pathNodeCount", (val6.belts != null) ? val6.belts.Count : 0);
					jsonValue8.Set("pathCargoCount", BeltPathReader.CountCargos(val6));
					jsonValue8.Set("cargoGhostCount", BeltPathReader.CountGhosts(val6));
					jsonValue8.Set("cargoItems", CargoItems(val6, 8));
				}
				jsonValue8.Set("outputId", val5.outputId);
				jsonValue8.Set("backInputId", val5.backInputId);
				jsonValue8.Set("leftInputId", val5.leftInputId);
				jsonValue8.Set("rightInputId", val5.rightInputId);
				data.Set("belt", jsonValue8);
			}
			if (Wants(fields, "storage") && entity.storageId > 0 && factory.factoryStorage != null && factory.factoryStorage.storagePool != null && entity.storageId < factory.factoryStorage.storagePool.Length)
			{
				StorageComponent val7 = factory.factoryStorage.storagePool[entity.storageId];
				JsonValue jsonValue9 = JsonValue.NewObject();
				jsonValue9.Set("slots", (val7.grids != null) ? val7.grids.Length : 0);
				jsonValue9.Set("size", val7.size);
				// 盲区修复①：逐格 inc/filter 与仓储游标（lastEmptyItem/lastFullItem/bans）。
				jsonValue9.Set("bans", val7.bans);
				jsonValue9.Set("lastEmptyItem", val7.lastEmptyItem);
				jsonValue9.Set("lastFullItem", val7.lastFullItem);
				jsonValue9.Set("items", StorageItems(val7, 12));
				int num10 = 0;
				if (val7.grids != null)
				{
					for (int l = 0; l < val7.grids.Length; l++)
					{
						num10 += val7.grids[l].count;
					}
				}
				jsonValue9.Set("totalCount", num10);
				jsonValue9.Set("gridCells", StorageCells(val7, 80, out bool cellsTruncated));
				jsonValue9.Set("gridCellsTruncated", cellsTruncated);
				data.Set("storage", jsonValue9);
			}
			if (Wants(fields, "station") && entity.stationId > 0 && factory.transport != null && factory.transport.stationPool != null && entity.stationId < factory.transport.stationPool.Length)
			{
				StationComponent val8 = factory.transport.stationPool[entity.stationId];
				JsonValue jsonValue10 = JsonValue.NewObject();
				jsonValue10.Set("isCollector", val8.isCollector);
				jsonValue10.Set("isStellar", val8.isStellar);
				jsonValue10.Set("warperCount", val8.warperCount);
				jsonValue10.Set("warperMaxCount", val8.warperMaxCount);
				jsonValue10.Set("idleDroneCount", val8.idleDroneCount);
				jsonValue10.Set("workDroneCount", val8.workDroneCount);
				jsonValue10.Set("idleShipCount", val8.idleShipCount);
				jsonValue10.Set("workShipCount", val8.workShipCount);
				jsonValue10.Set("deliveryDrones", val8.deliveryDrones);
				jsonValue10.Set("deliveryShips", val8.deliveryShips);
				jsonValue10.Set("warpEnableDistAu", GameToolFormat.Round(val8.warpEnableDist / 40000.0));
				jsonValue10.Set("energy", val8.energy);
				jsonValue10.Set("energyMax", val8.energyMax);
				jsonValue10.Set("chargeKw", GameToolFormat.Round(GameToolFormat.Kw(val8.energyPerTick)));
				jsonValue10.Set("charging", val8.energy < val8.energyMax);
				jsonValue10.Set("storage", StationItems(val8, 12));
				data.Set("station", jsonValue10);
			}
		}

		private static string TargetName(PlanetFactory factory, int entityId)
		{
			if (!EntityToolUtil.HasEntity(factory, entityId))
			{
				return string.Empty;
			}
			EntityData val = factory.entityPool[entityId];
			if (val.id != entityId || val.protoId <= 0)
			{
				return string.Empty;
			}
			return EntityToolUtil.ProtoName(val.protoId);
		}

		private static JsonValue StorageCells(StorageComponent storage, int max, out bool truncated)
		{
			truncated = false;
			JsonValue jsonValue = JsonValue.NewArray();
			if (storage == null || storage.grids == null)
			{
				return jsonValue;
			}
			int limit = storage.grids.Length;
			if (storage.size > 0 && storage.size < limit)
			{
				limit = storage.size;
			}
			int added = 0;
			for (int i = 0; i < limit; i++)
			{
				GRID val = storage.grids[i];
				if (val.itemId <= 0 && val.count <= 0 && val.filter <= 0)
				{
					continue;
				}
				if (added >= max)
				{
					truncated = true;
					break;
				}
				JsonValue jsonValue2 = JsonValue.NewObject();
				jsonValue2.Set("slot", i);
				jsonValue2.Set("itemId", val.itemId);
				jsonValue2.Set("name", (val.itemId > 0) ? EntityToolUtil.ProtoName(val.itemId) : string.Empty);
				jsonValue2.Set("iconTag", (val.itemId > 0) ? GameToolFormat.ItemIconTag(val.itemId) : string.Empty);
				jsonValue2.Set("count", val.count);
				jsonValue2.Set("inc", val.inc);
				jsonValue2.Set("perItem", (val.count > 0) ? GameToolFormat.Round((double)val.inc / (double)val.count, 3) : 0.0);
				jsonValue2.Set("filter", val.filter);
				jsonValue2.Set("filterName", (val.filter > 0) ? EntityToolUtil.ProtoName(val.filter) : string.Empty);
				jsonValue2.Set("stackSize", val.stackSize);
				jsonValue.Add(jsonValue2);
				added++;
			}
			return jsonValue;
		}

		private static JsonValue StorageItems(StorageComponent storage, int max)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			if (storage == null || storage.grids == null)
			{
				return jsonValue;
			}
			Dictionary<int, int> dictionary = new Dictionary<int, int>();
			Dictionary<int, int> incs = new Dictionary<int, int>();
			for (int i = 0; i < storage.grids.Length; i++)
			{
				GRID val = storage.grids[i];
				if (val.itemId > 0 && val.count > 0)
				{
					dictionary.TryGetValue(val.itemId, out var value);
					dictionary[val.itemId] = value + val.count;
					incs.TryGetValue(val.itemId, out var valueInc);
					incs[val.itemId] = valueInc + val.inc;
				}
			}
			List<KeyValuePair<int, int>> list = new List<KeyValuePair<int, int>>(dictionary);
			list.Sort((KeyValuePair<int, int> a, KeyValuePair<int, int> b) => b.Value.CompareTo(a.Value));
			for (int num = 0; num < list.Count && num < max; num++)
			{
				JsonValue jsonValue2 = JsonValue.NewObject();
				jsonValue2.Set("itemId", list[num].Key);
				jsonValue2.Set("name", EntityToolUtil.ProtoName(list[num].Key));
				jsonValue2.Set("iconTag", GameToolFormat.ItemIconTag(list[num].Key));
				jsonValue2.Set("count", list[num].Value);
				int incSum;
				incs.TryGetValue(list[num].Key, out incSum);
				jsonValue2.Set("inc", incSum);
				jsonValue2.Set("perItem", (list[num].Value > 0) ? GameToolFormat.Round((double)incSum / (double)list[num].Value, 3) : 0.0);
				jsonValue.Add(jsonValue2);
			}
			return jsonValue;
		}

		private static JsonValue StationItems(StationComponent station, int max)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			if (station == null || station.storage == null)
			{
				return jsonValue;
			}
			List<StationStore> list = new List<StationStore>();
			for (int i = 0; i < station.storage.Length; i++)
			{
				StationStore val = station.storage[i];
				if (val.itemId > 0)
				{
					list.Add(val);
				}
			}
			list.Sort((StationStore a, StationStore b) =>
			{
				return b.count.CompareTo(a.count);
			});
			for (int num = 0; num < list.Count && num < max; num++)
			{
				StationStore val2 = list[num];
				JsonValue jsonValue2 = JsonValue.NewObject();
				jsonValue2.Set("itemId", val2.itemId);
				jsonValue2.Set("name", EntityToolUtil.ProtoName(val2.itemId));
				jsonValue2.Set("iconTag", GameToolFormat.ItemIconTag(val2.itemId));
				jsonValue2.Set("count", val2.count);
				// 盲区修复②：StationStore.inc 是塔内品质点数（不是 inTransit）。
				jsonValue2.Set("inc", val2.inc);
				jsonValue2.Set("perItem", (val2.count > 0) ? GameToolFormat.Round((double)val2.inc / (double)val2.count, 3) : 0.0);
				jsonValue2.Set("max", val2.max);
				jsonValue2.Set("keepMode", val2.keepMode);
				jsonValue2.Set("keepIncRatio", GameToolFormat.Round(val2.keepIncRatio, 3));
				jsonValue2.Set("localOrder", val2.localOrder);
				jsonValue2.Set("remoteOrder", val2.remoteOrder);
				jsonValue2.Set("localLogic", ((object)val2.localLogic/*cast due to constrained. prefix*/).ToString());
				jsonValue2.Set("remoteLogic", ((object)val2.remoteLogic/*cast due to constrained. prefix*/).ToString());
				jsonValue.Add(jsonValue2);
			}
			return jsonValue;
		}

		private static JsonValue CargoItems(CargoPath path, int max)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			if (path == null || path.buffer == null || path.cargoContainer == null)
			{
				return jsonValue;
			}
			Dictionary<int, int> dictionary = new Dictionary<int, int>();
			foreach (BeltCell cell in BeltPathReader.Read(path, 5000))
			{
				if (cell.ItemId <= 0)
				{
					continue;
				}
				dictionary.TryGetValue(cell.ItemId, out var value);
				dictionary[cell.ItemId] = value + cell.Stack;
			}
			List<KeyValuePair<int, int>> list = new List<KeyValuePair<int, int>>(dictionary);
			list.Sort((KeyValuePair<int, int> a, KeyValuePair<int, int> b) => b.Value.CompareTo(a.Value));
			for (int num3 = 0; num3 < list.Count && num3 < max; num3++)
			{
				JsonValue jsonValue2 = JsonValue.NewObject();
				jsonValue2.Set("itemId", list[num3].Key);
				jsonValue2.Set("name", EntityToolUtil.ProtoName(list[num3].Key));
				jsonValue2.Set("iconTag", GameToolFormat.ItemIconTag(list[num3].Key));
				jsonValue2.Set("count", list[num3].Value);
				jsonValue.Add(jsonValue2);
			}
			return jsonValue;
		}

		private static void AppendComponents(JsonValue data, PlanetFactory factory, EntityData e)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			FactorySystem factorySystem = factory.factorySystem;
			CargoTraffic cargoTraffic = factory.cargoTraffic;
			FactoryStorage factoryStorage = factory.factoryStorage;
			PlanetTransport transport = factory.transport;
			PowerSystem powerSystem = factory.powerSystem;
			DigitalSystem digitalSystem = factory.digitalSystem;
			if (factorySystem != null)
			{
				AddComponent(jsonValue, "fractionator", e.fractionatorId, factorySystem.fractionatorPool);
				AddComponent(jsonValue, "ejector", e.ejectorId, factorySystem.ejectorPool);
				AddComponent(jsonValue, "silo", e.siloId, factorySystem.siloPool);
				AddComponent(jsonValue, "lab", e.labId, factorySystem.labPool);
			}
			if (cargoTraffic != null)
			{
				AddComponent(jsonValue, "splitter", e.splitterId, cargoTraffic.splitterPool);
				AddComponent(jsonValue, "monitor", e.monitorId, cargoTraffic.monitorPool);
				AddComponent(jsonValue, "spraycoater", e.spraycoaterId, cargoTraffic.spraycoaterPool);
				AddComponent(jsonValue, "piler", e.pilerId, cargoTraffic.pilerPool);
			}
			if (factoryStorage != null)
			{
				AddComponent(jsonValue, "tank", e.tankId, factoryStorage.tankPool);
			}
			if (transport != null)
			{
				AddComponent(jsonValue, "dispenser", e.dispenserId, transport.dispenserPool);
			}
			if (powerSystem != null)
			{
				AddComponent(jsonValue, "power_consumer", e.powerConId, powerSystem.consumerPool);
				AddComponent(jsonValue, "power_generator", e.powerGenId, powerSystem.genPool);
				AddComponent(jsonValue, "power_accumulator", e.powerAccId, powerSystem.accPool);
				AddComponent(jsonValue, "power_exchanger", e.powerExcId, powerSystem.excPool);
				AddComponent(jsonValue, "power_node", e.powerNodeId, powerSystem.nodePool);
			}
			if (digitalSystem != null)
			{
				AddComponent(jsonValue, "speaker", e.speakerId, digitalSystem.speakerPool);
			}
			DefenseSystem defenseSystem = factory.defenseSystem;
			if (defenseSystem != null)
			{
				AddComponent(jsonValue, "turret", e.turretId, (defenseSystem.turrets != null) ? defenseSystem.turrets.buffer : null);
				AddComponent(jsonValue, "beacon", e.beaconId, (defenseSystem.beacons != null) ? defenseSystem.beacons.buffer : null);
				AddComponent(jsonValue, "field_generator", e.fieldGenId, (defenseSystem.fieldGenerators != null) ? defenseSystem.fieldGenerators.buffer : null);
				AddComponent(jsonValue, "battle_base", e.battleBaseId, (defenseSystem.battleBases != null) ? defenseSystem.battleBases.buffer : null);
			}
			if (jsonValue.Count > 0)
			{
				data.Set("components", jsonValue);
			}
		}

		private static void AddComponent(JsonValue parent, string kind, int id, Array pool)
		{
			if (id > 0 && pool != null && id < pool.Length)
			{
				object value = pool.GetValue(id);
				if (value != null)
				{
					JsonValue jsonValue = JsonValue.NewObject();
					jsonValue.Set("kind", kind);
					jsonValue.Set("poolId", id);
					jsonValue.Set("fields", DumpPublicFields(value));
					parent.Set(kind, jsonValue);
				}
			}
		}

		private static JsonValue DumpPublicFields(object component)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			FieldInfo[] fields = component.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public);
			int num = 0;
			FieldInfo[] array = fields;
			foreach (FieldInfo fieldInfo in array)
			{
				if (num >= 30)
				{
					break;
				}
				object value;
				try
				{
					value = fieldInfo.GetValue(component);
				}
				catch
				{
					continue;
				}
				if (value == null)
				{
					continue;
				}
				Type type = value.GetType();
				if (value is bool value2)
				{
					jsonValue.Set(fieldInfo.Name, value2);
					num++;
				}
				else if (value is int value3)
				{
					jsonValue.Set(fieldInfo.Name, value3);
					num++;
				}
				else if (value is long value4)
				{
					jsonValue.Set(fieldInfo.Name, value4);
					num++;
				}
				else if (value is short value5)
				{
					jsonValue.Set(fieldInfo.Name, value5);
					num++;
				}
				else if (value is byte value6)
				{
					jsonValue.Set(fieldInfo.Name, value6);
					num++;
				}
				else if (value is float num2)
				{
					jsonValue.Set(fieldInfo.Name, GameToolFormat.Round(num2, 3));
					num++;
				}
				else if (value is double value7)
				{
					jsonValue.Set(fieldInfo.Name, GameToolFormat.Round(value7, 3));
					num++;
				}
				else if (value is string value8)
				{
					jsonValue.Set(fieldInfo.Name, value8);
					num++;
				}
				else if (type.IsEnum)
				{
					jsonValue.Set(fieldInfo.Name, value.ToString());
					num++;
				}
				else
				{
					if (!(value is Array array2))
					{
						continue;
					}
					jsonValue.Set(fieldInfo.Name + "_length", array2.Length);
					if (array2.Length > 12 || array2.Rank != 1 || (!(array2 is int[]) && !(array2 is short[]) && !(array2 is byte[]) && !(array2 is float[])))
					{
						continue;
					}
					List<string> list = new List<string>();
					foreach (object item in array2)
					{
						list.Add(Convert.ToString(item, CultureInfo.InvariantCulture));
					}
					jsonValue.Set(fieldInfo.Name, string.Join(",", list));
					num++;
				}
			}
			return jsonValue;
		}

		private static int ConsumerNetworkId(PlanetFactory factory, EntityData entity)
		{
			PowerSystem val = factory?.powerSystem;
			if (val == null || val.consumerPool == null || entity.powerConId <= 0 || entity.powerConId >= val.consumerPool.Length)
			{
				return 0;
			}
			return val.consumerPool[entity.powerConId].networkId;
		}

		private static double NetworkSatisfactionPct(PlanetFactory factory, int networkId)
		{
			PowerSystem val = factory?.powerSystem;
			if (val == null || val.netPool == null || networkId <= 0 || networkId >= val.netPool.Length)
			{
				return -1.0;
			}
			PowerNetwork val2 = val.netPool[networkId];
			if (val2 == null || val2.energyRequired <= 0)
			{
				return 100.0;
			}
			return GameToolFormat.Round((double)val2.energyServed * 100.0 / (double)val2.energyRequired);
		}

		private static string BuildDisplay(JsonValue data)
		{
			string text = data["protoName"].AsString("建筑");
			string text2 = data["category"].AsString("other");
			string text3 = text + "（id " + data["entityId"].AsInt() + "，" + text2 + "）";
			JsonValue jsonValue = data["assembler"];
			if (jsonValue != null && jsonValue.IsObject)
			{
				string text4 = jsonValue["recipeName"].AsString("");
				if (!string.IsNullOrEmpty(text4))
				{
					text3 = text3 + " · 配方 " + text4;
				}
			}
			JsonValue jsonValue2 = data["power"];
			if (jsonValue2 != null && jsonValue2.IsObject)
			{
				double num = jsonValue2["requiredKw"].AsDouble();
				if (num > 0.0)
				{
					text3 = text3 + " · 需电 " + GameToolFormat.PowerDisplay(num);
				}
			}
			if (data["stale"].AsBool())
			{
				text3 += " · [警告] id 已回收";
			}
			return text3;
		}
	}
}
