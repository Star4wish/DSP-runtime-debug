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
	internal sealed class EntitiesTool : IGameToolHandler
	{
		private const int MaxLimit = 200;

		public string Name => "game_get_entities";

		public int TimeoutMs => 10000;

		public IGameToolJob Start(JsonValue args)
		{
			PlanetData planet = GameToolFormat.ResolvePlanet(args);
			if (planet == null)
			{
				throw new ArgumentException("找不到行星");
			}
			int offset = Math.Max(0, args["offset"].AsInt());
			int limit = args["limit"].AsInt(25);
			if (limit <= 0)
			{
				limit = 25;
			}
			if (limit > 200)
			{
				limit = 200;
			}
			int protoId = args["protoId"].AsInt();
			int recipeId = args["recipeId"].AsInt();
			string protoName = args["protoName"].AsString("");
			if (string.IsNullOrEmpty(protoName))
			{
				// nameContains is accepted as an alias (doc 8.3.2 blind-spot fix).
				protoName = args["nameContains"].AsString("");
			}
			if (protoName != null)
			{
				protoName = protoName.Trim();
			}
			return new OneShotJob(() => Build(planet, offset, limit, protoId, recipeId, protoName));
		}

		private static GameToolJobResult Build(PlanetData planet, int offset, int limit, int protoId, int recipeId, string protoName)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("planetId", planet.id);
			PlanetFactory factory = planet.factory;
			if (factory == null || factory.entityPool == null)
			{
				jsonValue.Set("available", value: false);
				jsonValue.Set("rows", JsonValue.NewArray());
				jsonValue.Set("total", 0);
				jsonValue.Set("display", "该行星的工厂尚未加载");
				return new GameToolJobResult
				{
					Data = jsonValue
				};
			}
			FactorySystem factorySystem = factory.factorySystem;
			List<int> list = new List<int>();
			int num = Math.Min(factory.entityCursor, factory.entityPool.Length);
			for (int i = 1; i < num; i++)
			{
				EntityData val = factory.entityPool[i];
				if (val.id == i && val.protoId > 0 && (protoId <= 0 || val.protoId == protoId) && (string.IsNullOrEmpty(protoName) || EntityToolUtil.ProtoName(val.protoId).IndexOf(protoName, StringComparison.OrdinalIgnoreCase) >= 0) && (recipeId <= 0 || (val.assemblerId > 0 && factorySystem != null && factorySystem.assemblerPool != null && val.assemblerId < factorySystem.assemblerPool.Length && factorySystem.assemblerPool[val.assemblerId].recipeId == recipeId)))
				{
					list.Add(i);
				}
			}
			int count = list.Count;
			int num2 = Math.Min(count, offset + limit);
			JsonValue jsonValue2 = JsonValue.NewArray();
			for (int j = offset; j < num2; j++)
			{
				int num3 = list[j];
				EntityData val2 = factory.entityPool[num3];
				JsonValue jsonValue3 = JsonValue.NewObject();
				jsonValue3.Set("id", num3);
				jsonValue3.Set("protoId", val2.protoId);
				jsonValue3.Set("protoName", EntityToolUtil.ProtoName(val2.protoId));
				jsonValue3.Set("iconTag", GameToolFormat.ItemIconTag(val2.protoId));
				AppendIconIndex(jsonValue3, val2.protoId);
				jsonValue3.Set("category", EntityToolUtil.Category(val2));
				GameToolFormat.SetLocation(jsonValue3, planet, val2.pos);
				jsonValue3.Set("yaw", GameToolFormat.Round(val2.rot.eulerAngles.y));
				if (val2.assemblerId > 0 && factorySystem != null && factorySystem.assemblerPool != null && val2.assemblerId < factorySystem.assemblerPool.Length)
				{
					int recipeId2 = factorySystem.assemblerPool[val2.assemblerId].recipeId;
					jsonValue3.Set("recipeId", recipeId2);
					jsonValue3.Set("recipeName", EntityToolUtil.RecipeName(recipeId2));
				}
				jsonValue2.Add(jsonValue3);
			}
			jsonValue.Set("available", value: true);
			jsonValue.Set("rows", jsonValue2);
			jsonValue.Set("total", count);
			jsonValue.Set("offset", offset);
			jsonValue.Set("limit", limit);
			jsonValue.Set("hasMore", num2 < count);
			jsonValue.Set("display", "匹配 " + count + " 个建筑，本页 " + jsonValue2.Count + " 个" + ((num2 < count) ? ("（还有更多，用 offset=" + num2 + " 继续）") : ""));
			return new GameToolJobResult
			{
				Data = jsonValue,
				Truncated = (num2 < count),
				NextOffset = ((num2 < count) ? num2 : (-1))
			};
		}

		/// <summary>图集 iconIndex 检查：每个实体的物品原型 iconTag 必须在 generalIconMapping 中有映射。</summary>
		private static void AppendIconIndex(JsonValue row, int protoId)
		{
			try
			{
				ItemProto val = ((Object)(object)LDB.items != (Object)null) ? ((ProtoSet<ItemProto>)(object)LDB.items).Select(protoId) : null;
				string text = ((val != null) ? val.IconTag : null);
				int num;
				long num2;
				bool flag = GameToolFormat.TryIconInfo(text, out num, out num2);
				row.Set("iconRenderable", flag);
				row.Set("iconIndex", flag ? num2 : -1L);
				row.Set("iconMappingIndex", num);
			}
			catch
			{
			}
		}
	}
}
