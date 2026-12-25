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
	internal sealed class TraceLineTool : IGameToolHandler
	{
		private sealed class Edge
		{
			public int From;

			public int To;

			public string Kind;
		}

		public string Name => "game_trace_line";

		public int TimeoutMs => 15000;

		public IGameToolJob Start(JsonValue args)
		{
			PlanetData planet = GameToolFormat.ResolvePlanet(args);
			if (planet == null)
			{
				throw new ArgumentException("找不到行星");
			}
			return new OneShotJob(() => Build(planet, args));
		}

		private static GameToolJobResult Build(PlanetData planet, JsonValue args)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			PlanetFactory factory = planet.factory;
			if (factory == null || factory.entityPool == null)
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("display", "该行星的工厂尚未加载");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			int num = args["entityId"].AsInt();
			if (!EntityToolUtil.HasEntity(factory, num))
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("display", "seed entityId 无效");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			int num2 = Math.Max(1, Math.Min(60, args["depth"].AsInt(20)));
			int num3 = Math.Max(2, Math.Min(300, args["maxNodes"].AsInt(200)));
			Dictionary<int, List<Edge>> dictionary = new Dictionary<int, List<Edge>>();
			FactorySystem factorySystem = factory.factorySystem;
			if (factorySystem != null && factorySystem.inserterPool != null)
			{
				int num4 = Math.Min(factorySystem.inserterCursor, factorySystem.inserterPool.Length);
				for (int i = 1; i < num4; i++)
				{
					InserterComponent val = factorySystem.inserterPool[i];
					if (val.id != 0)
					{
						Link(dictionary, val.pickTarget, val.insertTarget, "inserter");
					}
				}
			}
			CargoTraffic cargoTraffic = factory.cargoTraffic;
			if (cargoTraffic != null && cargoTraffic.beltPool != null)
			{
				int num5 = Math.Min(cargoTraffic.beltCursor, cargoTraffic.beltPool.Length);
				for (int j = 1; j < num5; j++)
				{
					BeltComponent val2 = cargoTraffic.beltPool[j];
					if (val2.id != 0)
					{
						int entityId = val2.entityId;
						Link(dictionary, entityId, val2.outputId, "belt");
						Link(dictionary, entityId, val2.backInputId, "belt");
						Link(dictionary, entityId, val2.leftInputId, "belt");
						Link(dictionary, entityId, val2.rightInputId, "belt");
					}
				}
			}
			HashSet<int> hashSet = new HashSet<int> { num };
			Queue<int> queue = new Queue<int>();
			Dictionary<int, int> dictionary2 = new Dictionary<int, int> { { num, 0 } };
			queue.Enqueue(num);
			List<Edge> list = new List<Edge>();
			bool flag = false;
			while (queue.Count > 0)
			{
				int num6 = queue.Dequeue();
				int num7 = dictionary2[num6];
				if (num7 >= num2 || !dictionary.TryGetValue(num6, out var value))
				{
					continue;
				}
				foreach (Edge item2 in value)
				{
					if (item2.From == num6)
					{
						AddEdge(list, item2);
						if (hashSet.Add(item2.To))
						{
							dictionary2[item2.To] = num7 + 1;
							if (hashSet.Count >= num3)
							{
								flag = true;
								break;
							}
							queue.Enqueue(item2.To);
						}
					}
					else
					{
						if (item2.To != num6)
						{
							continue;
						}
						AddEdge(list, item2);
						if (hashSet.Add(item2.From))
						{
							dictionary2[item2.From] = num7 + 1;
							if (hashSet.Count >= num3)
							{
								flag = true;
								break;
							}
							queue.Enqueue(item2.From);
						}
					}
				}
				if (flag)
				{
					break;
				}
			}
			JsonValue jsonValue2 = JsonValue.NewArray();
			foreach (int item3 in hashSet)
			{
				EntityData val3 = factory.entityPool[item3];
				JsonValue jsonValue3 = JsonValue.NewObject();
				jsonValue3.Set("id", item3);
				jsonValue3.Set("protoId", val3.protoId);
				jsonValue3.Set("protoName", EntityToolUtil.ProtoName(val3.protoId));
				jsonValue3.Set("category", EntityToolUtil.Category(val3));
				jsonValue3.Set("depth", dictionary2[item3]);
				GameToolFormat.SetLocation(jsonValue3, planet, val3.pos);
				jsonValue2.Add(jsonValue3);
			}
			JsonValue jsonValue4 = JsonValue.NewArray();
			HashSet<string> hashSet2 = new HashSet<string>();
			foreach (Edge item4 in list)
			{
				string item = item4.From + ">" + item4.To + ":" + item4.Kind;
				if (hashSet2.Add(item))
				{
					JsonValue jsonValue5 = JsonValue.NewObject();
					jsonValue5.Set("from", item4.From);
					jsonValue5.Set("to", item4.To);
					jsonValue5.Set("kind", item4.Kind);
					jsonValue4.Add(jsonValue5);
				}
			}
			jsonValue.Set("available", value: true);
			jsonValue.Set("planetId", planet.id);
			jsonValue.Set("seed", num);
			jsonValue.Set("depthLimit", num2);
			jsonValue.Set("nodeCount", hashSet.Count);
			jsonValue.Set("edgeCount", jsonValue4.Count);
			jsonValue.Set("truncated", flag);
			jsonValue.Set("nodes", jsonValue2);
			jsonValue.Set("edges", jsonValue4);
			jsonValue.Set("display", "产线拓扑 · 节点 " + hashSet.Count + " · 连接 " + jsonValue4.Count + (flag ? " · 已截断" : ""));
			return new GameToolJobResult
			{
				Data = jsonValue
			};
		}

		private static void Link(Dictionary<int, List<Edge>> map, int from, int to, string kind)
		{
			if (from > 0 && to > 0 && from != to)
			{
				if (!map.TryGetValue(from, out var value))
				{
					value = (map[from] = new List<Edge>());
				}
				value.Add(new Edge
				{
					From = from,
					To = to,
					Kind = kind
				});
			}
		}

		private static void AddEdge(List<Edge> edges, Edge edge)
		{
			foreach (Edge edge2 in edges)
			{
				if (edge2.From == edge.From && edge2.To == edge.To && edge2.Kind == edge.Kind)
				{
					return;
				}
			}
			edges.Add(edge);
		}
	}
}
