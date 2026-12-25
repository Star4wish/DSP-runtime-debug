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
	internal sealed class PlanetTool : IGameToolHandler
	{
		private sealed class PlanetJob : IGameToolJob
		{
			private sealed class VeinAgg
			{
				public EVeinType Type;

				public int ProductId;

				public string Name;

				public long Amount;

				public int Count;
			}

			private readonly JsonValue _args;

			private readonly PlanetData _planet;

			private readonly Dictionary<string, VeinAgg> _veins = new Dictionary<string, VeinAgg>(StringComparer.Ordinal);

			private readonly Dictionary<int, int> _buildings = new Dictionary<int, int>();

			private readonly string _veinsMode;

			private readonly int _veinOffset;

			private readonly int _veinLimit;

			private int _phase;

			private int _veinIndex = 1;

			private int _buildingIndex = 1;

			private int _veinCursor;

			private int _buildingCursor;

			private bool _done;

			public PlanetJob(JsonValue args)
			{
				_args = args;
				_planet = GameToolFormat.ResolvePlanet(args);
				if (_planet == null)
				{
					throw new ArgumentException("找不到行星");
				}
				_veinsMode = (args["veins"].AsString("summary") ?? "summary").Trim().ToLowerInvariant();
				if (_veinsMode != "summary" && _veinsMode != "groups" && _veinsMode != "nodes" && _veinsMode != "all")
				{
					throw new ArgumentException("veins 只能是 summary / groups / nodes / all");
				}
				_veinOffset = Math.Max(0, args["veinOffset"].AsInt());
				_veinLimit = args["veinLimit"].AsInt(50);
				if (_veinLimit <= 0)
				{
					_veinLimit = 50;
				}
				if (_veinLimit > 200)
				{
					_veinLimit = 200;
				}
			}

			public bool Step(int budgetMs)
			{
				if (_done)
				{
					return true;
				}
				Stopwatch stopwatch = Stopwatch.StartNew();
				while (stopwatch.ElapsedMilliseconds < budgetMs)
				{
					if (_phase == 0)
					{
						if (!StepVeins())
						{
							_phase = 1;
						}
						continue;
					}
					if (_planet.factory == null || _planet.factory.entityPool == null)
					{
						_done = true;
						return true;
					}
					if (StepBuildings())
					{
						continue;
					}
					_done = true;
					return true;
				}
				return _done;
			}

			private bool StepVeins()
			{
				VeinData[] runtimeVeinPool = _planet.runtimeVeinPool;
				if (runtimeVeinPool == null || runtimeVeinPool.Length == 0)
				{
					return false;
				}
				if (_veinCursor == 0)
				{
					_veinCursor = Math.Min(_planet.runtimeVeinCursor, runtimeVeinPool.Length);
				}
				int num = Math.Min(_veinIndex + 200, _veinCursor);
				while (_veinIndex < num)
				{
					VeinData val = runtimeVeinPool[_veinIndex];
					if (val.id != 0)
					{
						string key = ((int)val.type).ToString(CultureInfo.InvariantCulture) + ":" + val.productId.ToString(CultureInfo.InvariantCulture);
						if (!_veins.TryGetValue(key, out var value))
						{
							value = new VeinAgg
							{
								Type = val.type,
								ProductId = val.productId,
								Name = ((val.productId > 0) ? GameToolFormat.ItemName(val.productId) : GameToolFormat.VeinName(val.type))
							};
							_veins[key] = value;
						}
						value.Amount += Math.Max(0, val.amount);
						value.Count++;
					}
					_veinIndex++;
				}
				return _veinIndex < _veinCursor;
			}

			private bool StepBuildings()
			{
				PlanetFactory factory = _planet.factory;
				if (factory == null || factory.entityPool == null)
				{
					return false;
				}
				if (_buildingCursor == 0)
				{
					_buildingCursor = Math.Min(factory.entityCursor, factory.entityPool.Length);
				}
				int num = Math.Min(_buildingIndex + 300, _buildingCursor);
				while (_buildingIndex < num)
				{
					EntityData val = factory.entityPool[_buildingIndex];
					if (val.id != 0 && val.protoId > 0)
					{
						_buildings.TryGetValue(val.protoId, out var value);
						_buildings[val.protoId] = value + 1;
					}
					_buildingIndex++;
				}
				return _buildingIndex < _buildingCursor;
			}

			public GameToolJobResult Finish()
			{
				JsonValue jsonValue = JsonValue.NewObject();
				jsonValue.Set("planetId", _planet.id);
				jsonValue.Set("name", _planet.displayName ?? _planet.name ?? string.Empty);
				jsonValue.Set("type", ((object)_planet.type/*cast due to constrained. prefix*/).ToString());
				jsonValue.Set("radius", GameToolFormat.Round(_planet.radius, 0));
				jsonValue.Set("factoryLoaded", _planet.factory != null && _planet.factoryLoaded);
				List<VeinAgg> list = new List<VeinAgg>(_veins.Values);
				list.Sort((VeinAgg a, VeinAgg b) => b.Amount.CompareTo(a.Amount));
				JsonValue jsonValue2 = JsonValue.NewArray();
				foreach (VeinAgg item in list)
				{
					JsonValue jsonValue3 = JsonValue.NewObject();
					jsonValue3.Set("type", ((object)item.Type/*cast due to constrained. prefix*/).ToString());
					jsonValue3.Set("productId", item.ProductId);
					jsonValue3.Set("name", item.Name);
					jsonValue3.Set("iconTag", (item.ProductId > 0) ? GameToolFormat.ItemIconTag(item.ProductId) : GameToolFormat.VeinIconTag(item.Type));
					jsonValue3.Set("amount", item.Amount);
					jsonValue3.Set("count", item.Count);
					jsonValue2.Add(jsonValue3);
				}
				jsonValue.Set("veins", jsonValue2);
				if (_veinsMode == "groups" || _veinsMode == "all")
				{
					AppendVeinGroups(jsonValue);
				}
				if (_veinsMode == "nodes" || _veinsMode == "all")
				{
					AppendVeinNodes(jsonValue);
				}
				List<KeyValuePair<int, int>> list2 = new List<KeyValuePair<int, int>>(_buildings);
				list2.Sort((KeyValuePair<int, int> a, KeyValuePair<int, int> b) =>
				{
					int num5 = b.Value.CompareTo(a.Value);
					return (num5 == 0) ? a.Key.CompareTo(b.Key) : num5;
				});
				int num = GameToolFormat.Offset(_args);
				int num2 = GameToolFormat.Limit(_args, 30);
				int count = list2.Count;
				JsonValue jsonValue4 = JsonValue.NewArray();
				int num3 = 0;
				int num4 = num;
				while (num4 < count && num3 < num2)
				{
					KeyValuePair<int, int> keyValuePair = list2[num4];
					JsonValue jsonValue5 = JsonValue.NewObject();
					jsonValue5.Set("id", keyValuePair.Key);
					jsonValue5.Set("name", GameToolFormat.ItemName(keyValuePair.Key));
					jsonValue5.Set("iconTag", GameToolFormat.ItemIconTag(keyValuePair.Key));
					jsonValue5.Set("count", keyValuePair.Value);
					jsonValue4.Add(jsonValue5);
					num4++;
					num3++;
				}
				JsonValue jsonValue6 = JsonValue.NewObject();
				jsonValue6.Set("items", jsonValue4);
				jsonValue6.Set("total", count);
				jsonValue6.Set("offset", num);
				jsonValue6.Set("limit", num2);
				jsonValue6.Set("truncated", num + num3 < count);
				jsonValue6.Set("nextOffset", (num + num3 < count) ? (num + num3) : (-1));
				jsonValue.Set("buildings", jsonValue6);
				string text = (_planet.displayName ?? _planet.name ?? "行星") + " · 矿 " + list.Count.ToString(CultureInfo.InvariantCulture) + " 类 · 建筑 " + count.ToString(CultureInfo.InvariantCulture) + " 类";
				if (_veinsMode == "groups" || _veinsMode == "all")
				{
					text += " · 矿群按位置见 veinGroups";
				}
				if (_veinsMode == "nodes" || _veinsMode == "all")
				{
					text += " · 逐矿脉见 veinNodes";
				}
				jsonValue.Set("display", text);
				return new GameToolJobResult
				{
					Data = jsonValue,
					Truncated = (num + num3 < count),
					NextOffset = ((num + num3 < count) ? (num + num3) : (-1))
				};
			}

			private static int VeinProductId(EVeinType type)
			{
				try
				{
					VeinProto val = (((Object)(object)LDB.veins != (Object)null) ? ((ProtoSet<VeinProto>)(object)LDB.veins).Select((int)type) : null);
					if (val != null && val.MiningItem > 0)
					{
						return val.MiningItem;
					}
				}
				catch
				{
				}
				return 0;
			}

			private void AppendVeinGroups(JsonValue data)
			{
				VeinGroup[] array = null;
				array = ((_planet.factory == null || _planet.factory.veinGroups == null || _planet.factory.veinGroups.Length == 0) ? _planet.veinGroups : _planet.factory.veinGroups);
				if (array == null || array.Length <= 1)
				{
					data.Set("veinGroupsAvailable", value: false);
					data.Set("veinGroupsReason", (_planet.factory != null) ? "vein_groups_not_ready" : "planet_not_scanned");
					return;
				}
				JsonValue jsonValue = JsonValue.NewArray();
				int num = 0;
				for (int i = 1; i < array.Length; i++)
				{
					VeinGroup val = array[i];
					if (!val.isNull && val.count > 0)
					{
						int num2 = VeinProductId(val.type);
						JsonValue jsonValue2 = JsonValue.NewObject();
						jsonValue2.Set("groupIndex", i);
						jsonValue2.Set("type", ((object)val.type/*cast due to constrained. prefix*/).ToString());
						jsonValue2.Set("productId", num2);
						jsonValue2.Set("name", (num2 > 0) ? GameToolFormat.ItemName(num2) : GameToolFormat.VeinName(val.type));
						jsonValue2.Set("iconTag", (num2 > 0) ? GameToolFormat.ItemIconTag(num2) : GameToolFormat.VeinIconTag(val.type));
						jsonValue2.Set("count", val.count);
						jsonValue2.Set("amount", val.amount);
						if (val.pos.sqrMagnitude > 1E-06f)
						{
							GameToolFormat.SetLocation(jsonValue2, _planet, val.pos * _planet.realRadius);
						}
						else
						{
							GameToolFormat.SetLocation(jsonValue2, _planet, Vector3.up * _planet.realRadius);
						}
						jsonValue.Add(jsonValue2);
						num++;
					}
				}
				data.Set("veinGroupsAvailable", value: true);
				data.Set("veinGroupCount", num);
				data.Set("veinGroups", jsonValue);
			}

			private void AppendVeinNodes(JsonValue data)
			{
				if (_planet.factory == null)
				{
					data.Set("veinNodesAvailable", value: false);
					data.Set("veinNodesReason", "factory_not_loaded");
					return;
				}
				VeinData[] runtimeVeinPool = _planet.runtimeVeinPool;
				if (runtimeVeinPool == null || runtimeVeinPool.Length == 0)
				{
					data.Set("veinNodesAvailable", value: false);
					data.Set("veinNodesReason", "vein_pool_empty");
					return;
				}
				int num = Math.Min(_planet.runtimeVeinCursor, runtimeVeinPool.Length);
				JsonValue jsonValue = JsonValue.NewArray();
				int num2 = 0;
				int num3 = 0;
				for (int i = 1; i < num; i++)
				{
					VeinData val = runtimeVeinPool[i];
					if (val.id != 0)
					{
						num2++;
						if (num2 > _veinOffset && num3 < _veinLimit)
						{
							JsonValue jsonValue2 = JsonValue.NewObject();
							jsonValue2.Set("id", val.id);
							jsonValue2.Set("type", ((object)val.type/*cast due to constrained. prefix*/).ToString());
							jsonValue2.Set("productId", val.productId);
							jsonValue2.Set("name", (val.productId > 0) ? GameToolFormat.ItemName(val.productId) : GameToolFormat.VeinName(val.type));
							jsonValue2.Set("iconTag", (val.productId > 0) ? GameToolFormat.ItemIconTag(val.productId) : GameToolFormat.VeinIconTag(val.type));
							jsonValue2.Set("amount", val.amount);
							jsonValue2.Set("groupIndex", val.groupIndex);
							jsonValue2.Set("minerCount", val.minerCount);
							GameToolFormat.SetLocation(jsonValue2, _planet, val.pos);
							jsonValue.Add(jsonValue2);
							num3++;
						}
					}
				}
				JsonValue jsonValue3 = JsonValue.NewObject();
				jsonValue3.Set("items", jsonValue);
				jsonValue3.Set("total", num2);
				jsonValue3.Set("offset", _veinOffset);
				jsonValue3.Set("limit", _veinLimit);
				jsonValue3.Set("truncated", _veinOffset + num3 < num2);
				jsonValue3.Set("nextOffset", (_veinOffset + num3 < num2) ? (_veinOffset + num3) : (-1));
				data.Set("veinNodesAvailable", value: true);
				data.Set("veinNodes", jsonValue3);
			}
		}

		public string Name => "game_get_planet";

		public int TimeoutMs => 12000;

		public IGameToolJob Start(JsonValue args)
		{
			return new PlanetJob(args);
		}
	}
}
