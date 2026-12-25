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
	internal sealed class ExportPrototypesTool : IGameToolHandler
	{
		private sealed class ExportJob : IGameToolJob
		{
			private readonly string _set;

			private readonly int _offset;

			private readonly int _limit;

			private readonly int _total;

			private readonly int _end;

			private readonly int[] _indexes;

			private readonly string _nameContains;

			private readonly int _itemId;

			private readonly bool _iconCheck;

			private readonly List<JsonValue> _rows = new List<JsonValue>(200);

			private int _cursor;

			public ExportJob(string set, int offset, int limit, int total, int[] indexes, string nameContains, int itemId, bool iconCheck)
			{
				_set = set;
				_offset = offset;
				_limit = limit;
				_total = total;
				_indexes = indexes;
				_nameContains = nameContains;
				_itemId = itemId;
				_iconCheck = iconCheck;
				_end = Math.Min(total, offset + limit);
				_cursor = offset;
			}

			public bool Step(int budgetMs)
			{
				Stopwatch stopwatch = Stopwatch.StartNew();
				while (_cursor < _end)
				{
					int dataIndex = _indexes != null ? _indexes[_cursor] : _cursor;
					_rows.Add(BuildRow(_set, dataIndex, _iconCheck));
					_cursor++;
					if (stopwatch.ElapsedMilliseconds >= budgetMs)
					{
						break;
					}
				}
				if (_cursor < _end)
				{
					return _rows.Count >= _limit;
				}
				return true;
			}

			public GameToolJobResult Finish()
			{
				JsonValue jsonValue = JsonValue.NewObject();
				jsonValue.Set("schemaVersion", 1);
				jsonValue.Set("gameVersion", GameRefs.GameVersion);
				jsonValue.Set("locale", GameRefs.LanguageCode);
				jsonValue.Set("set", _set);
				jsonValue.Set("offset", _offset);
				jsonValue.Set("limit", _limit);
				jsonValue.Set("total", _total);
				if (!string.IsNullOrEmpty(_nameContains))
				{
					jsonValue.Set("nameContains", _nameContains);
				}
				if (_itemId > 0)
				{
					jsonValue.Set("itemId", _itemId);
				}
				bool flag = _cursor >= _total;
				jsonValue.Set("done", flag);
				JsonValue jsonValue2 = JsonValue.NewArray();
				foreach (JsonValue row in _rows)
				{
					jsonValue2.Add(row);
				}
				jsonValue.Set("rows", jsonValue2);
				return new GameToolJobResult
				{
					Data = jsonValue,
					Truncated = !flag,
					NextOffset = (flag ? (-1) : _cursor)
				};
			}
		}

		private const int MaxLimit = 500;

		public string Name => "game_export_prototypes";

		public int TimeoutMs => 15000;

		public IGameToolJob Start(JsonValue args)
		{
			args = ((args != null && args.IsObject) ? args : JsonValue.NewObject());
			string set = args["set"].AsString("");
			if (!IsSupportedSet(set))
			{
				throw new ArgumentException("set 必须是 items/recipes/techs/models/veins/signals 之一");
			}
			string nameContains = args["nameContains"].AsString();
			if (!string.IsNullOrWhiteSpace(nameContains))
			{
				nameContains = nameContains.Trim();
			}
			else
			{
				nameContains = null;
			}
			int itemId = args["itemId"].AsInt(0);
			bool iconCheck = args["iconCheck"].AsBool(true);
			int num = Total(set);
			int[] indexes = BuildFilteredIndexes(set, nameContains, itemId);
			if (indexes != null)
			{
				num = indexes.Length;
			}
			int num2 = Math.Max(0, args["offset"].AsInt());
			if (num2 > num)
			{
				num2 = num;
			}
			int num3 = args["limit"].AsInt(200);
			if (num3 <= 0)
			{
				num3 = 200;
			}
			if (num3 > 500)
			{
				num3 = 500;
			}
			return new ExportJob(set, num2, num3, num, indexes, nameContains, itemId, iconCheck);
		}

		private static Proto[] ProtoArray(string set)
		{
			switch (set)
			{
				case "items":
					return ((Object)(object)LDB.items != (Object)null) ? ((ProtoSet<ItemProto>)(object)LDB.items).dataArray : null;
				case "recipes":
					return ((Object)(object)LDB.recipes != (Object)null) ? ((ProtoSet<RecipeProto>)(object)LDB.recipes).dataArray : null;
				case "techs":
					return ((Object)(object)LDB.techs != (Object)null) ? ((ProtoSet<TechProto>)(object)LDB.techs).dataArray : null;
				case "models":
					return ((Object)(object)LDB.models != (Object)null) ? ((ProtoSet<ModelProto>)(object)LDB.models).dataArray : null;
				case "veins":
					return ((Object)(object)LDB.veins != (Object)null) ? ((ProtoSet<VeinProto>)(object)LDB.veins).dataArray : null;
				case "signals":
					return ((Object)(object)LDB.signals != (Object)null) ? ((ProtoSet<SignalProto>)(object)LDB.signals).dataArray : null;
				default:
					return null;
			}
		}

		/// <summary>Optional name/ID pre-filter: returns row indexes to export (null = whole set).</summary>
		private static int[] BuildFilteredIndexes(string set, string nameContains, int itemId)
		{
			if (string.IsNullOrEmpty(nameContains) && itemId <= 0)
			{
				return null;
			}
			Proto[] array = ProtoArray(set);
			if (array == null)
			{
				return null;
			}
			List<int> list = new List<int>();
			for (int i = 0; i < array.Length; i++)
			{
				Proto val = array[i];
				if (val == null)
				{
					continue;
				}
				if (itemId > 0 && val.ID != itemId)
				{
					continue;
				}
				if (!string.IsNullOrEmpty(nameContains))
				{
					string text = val.name ?? val.Name ?? "";
					if (text.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0)
					{
						continue;
					}
				}
				list.Add(i);
			}
			return list.ToArray();
		}

		private static bool IsSupportedSet(string set)
		{
			switch (set)
			{
			default:
				return set == "signals";
			case "items":
			case "recipes":
			case "techs":
			case "models":
			case "veins":
				return true;
			}
		}

		private static int Total(string set)
		{
			try
			{
				return set switch
				{
					"items" => ((Object)(object)LDB.items != (Object)null && ((ProtoSet<ItemProto>)(object)LDB.items).dataArray != null) ? ((ProtoSet<ItemProto>)(object)LDB.items).dataArray.Length : 0, 
					"recipes" => ((Object)(object)LDB.recipes != (Object)null && ((ProtoSet<RecipeProto>)(object)LDB.recipes).dataArray != null) ? ((ProtoSet<RecipeProto>)(object)LDB.recipes).dataArray.Length : 0, 
					"techs" => ((Object)(object)LDB.techs != (Object)null && ((ProtoSet<TechProto>)(object)LDB.techs).dataArray != null) ? ((ProtoSet<TechProto>)(object)LDB.techs).dataArray.Length : 0, 
					"models" => ((Object)(object)LDB.models != (Object)null && ((ProtoSet<ModelProto>)(object)LDB.models).dataArray != null) ? ((ProtoSet<ModelProto>)(object)LDB.models).dataArray.Length : 0, 
					"veins" => ((Object)(object)LDB.veins != (Object)null && ((ProtoSet<VeinProto>)(object)LDB.veins).dataArray != null) ? ((ProtoSet<VeinProto>)(object)LDB.veins).dataArray.Length : 0, 
					"signals" => ((Object)(object)LDB.signals != (Object)null && ((ProtoSet<SignalProto>)(object)LDB.signals).dataArray != null) ? ((ProtoSet<SignalProto>)(object)LDB.signals).dataArray.Length : 0, 
					_ => 0, 
				};
			}
			catch
			{
				return 0;
			}
		}

		private static JsonValue BuildRow(string set, int index, bool iconCheck)
		{
			JsonValue jsonValue = set switch
			{
				"items" => BuildItem(index), 
				"recipes" => BuildRecipe(index), 
				"techs" => BuildTech(index), 
				"models" => BuildModel(index), 
				"veins" => BuildVein(index), 
				"signals" => BuildSignal(index), 
				_ => Minimal(set, index, "未知集合"), 
			};
			if (iconCheck && jsonValue != null)
			{
				AppendIconCheck(jsonValue, set, index);
			}
			return jsonValue;
		}

		/// <summary>
		/// 图集 iconIndex 检查：把原型的 iconTag 解析到 Configs.builtin.generalIconMapping，
		/// 输出 iconRenderable（是否存在映射）、iconIndex（IconConfig.key 图集索引，缺失=-1）、
		/// iconMappingIndex（iconMappings 数组 1-based 下标，缺失=0）。
		/// </summary>
		private static void AppendIconCheck(JsonValue row, string set, int index)
		{
			try
			{
				Proto[] array = ProtoArray(set);
				Proto val = array != null && index >= 0 && index < array.Length ? array[index] : null;
				if (val == null)
				{
					return;
				}
				string text = null;
				if (val is ItemProto item)
				{
					text = item.IconTag;
				}
				else if (val is RecipeProto recipe)
				{
					text = recipe.IconTag;
				}
				else if (val is TechProto tech)
				{
					text = tech.IconTag;
				}
				else if (val is VeinProto vein)
				{
					text = vein.IconTag;
				}
				else if (val is SignalProto signal)
				{
					text = signal.IconTag;
				}
				if (string.IsNullOrEmpty(text))
				{
					return;
				}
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

		private static JsonValue BuildItem(int index)
		{
			ItemProto[] array = (((Object)(object)LDB.items != (Object)null) ? ((ProtoSet<ItemProto>)(object)LDB.items).dataArray : null);
			if (array == null || index >= array.Length)
			{
				return Minimal("item", index, "越界");
			}
			ItemProto val = array[index];
			if (val == null)
			{
				return Minimal("item", index, "空原型");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", ((Proto)val).ID);
			jsonValue.SetIfNotNull("sid", ((Proto)val).SID);
			jsonValue.Set("name", Clean(((Proto)val).name ?? ((Proto)val).Name));
			jsonValue.SetIfNotNull("description", Clean(val.description));
			jsonValue.Set("type", (int)val.Type);
			jsonValue.Set("subId", val.SubID);
			jsonValue.Set("stackSize", val.StackSize);
			jsonValue.Set("grade", val.Grade);
			jsonValue.Set("isFluid", val.IsFluid);
			jsonValue.Set("isEntity", val.IsEntity);
			jsonValue.Set("canBuild", val.CanBuild);
			jsonValue.Set("buildInGas", val.BuildInGas);
			jsonValue.Set("gridIndex", val.GridIndex);
			jsonValue.SetIfNotNull("iconTag", val.IconTag);
			jsonValue.SetIfNotNull("miningFrom", Clean(val.miningFrom));
			jsonValue.SetIfNotNull("produceFrom", Clean(val.produceFrom));
			jsonValue.Set("modelIndex", val.ModelIndex);
			jsonValue.Set("modelCount", val.ModelCount);
			jsonValue.Set("unlockKey", val.UnlockKey);
			jsonValue.Set("preTechOverride", val.PreTechOverride);
			jsonValue.Set("productive", val.Productive);
			try
			{
				RecipeProto maincraft = val.maincraft;
				if (maincraft != null && ((Proto)maincraft).ID > 0)
				{
					jsonValue.Set("mainRecipeId", ((Proto)maincraft).ID);
				}
				RecipeProto handcraft = val.handcraft;
				if (handcraft != null && ((Proto)handcraft).ID > 0)
				{
					jsonValue.Set("handRecipeId", ((Proto)handcraft).ID);
				}
			}
			catch
			{
			}
			try
			{
				PrefabDesc prefabDesc = val.prefabDesc;
				if (prefabDesc != null)
				{
					JsonValue jsonValue2 = JsonValue.NewObject();
					jsonValue2.Set("assemblerSpeed", prefabDesc.assemblerSpeed);
					jsonValue2.Set("assemblerRecipeType", (int)prefabDesc.assemblerRecipeType);
					jsonValue2.Set("workEnergyPerTick", prefabDesc.workEnergyPerTick);
					jsonValue2.Set("minerPeriod", prefabDesc.minerPeriod);
					jsonValue2.Set("beltSpeed", prefabDesc.beltSpeed);
					jsonValue2.Set("storageCol", prefabDesc.storageCol);
					jsonValue2.Set("storageRow", prefabDesc.storageRow);
					jsonValue2.Set("stationMaxEnergyAcc", prefabDesc.stationMaxEnergyAcc);
					jsonValue2.Set("isCollectStation", prefabDesc.isCollectStation);
					jsonValue.Set("building", jsonValue2);
				}
			}
			catch
			{
			}
			return jsonValue;
		}

		private static JsonValue BuildRecipe(int index)
		{
			RecipeProto[] array = (((Object)(object)LDB.recipes != (Object)null) ? ((ProtoSet<RecipeProto>)(object)LDB.recipes).dataArray : null);
			if (array == null || index >= array.Length)
			{
				return Minimal("recipe", index, "越界");
			}
			RecipeProto val = array[index];
			if (val == null)
			{
				return Minimal("recipe", index, "空原型");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", ((Proto)val).ID);
			jsonValue.SetIfNotNull("sid", ((Proto)val).SID);
			jsonValue.Set("name", Clean(((Proto)val).name ?? ((Proto)val).Name));
			jsonValue.SetIfNotNull("description", Clean(val.description));
			jsonValue.Set("type", (int)val.Type);
			jsonValue.Set("handcraft", val.Handcraft);
			jsonValue.Set("explicit", val.Explicit);
			jsonValue.Set("timeSpend", val.TimeSpend);
			jsonValue.Set("timeSeconds", (double)val.TimeSpend / 60.0);
			jsonValue.Set("inputs", Counts(val.Items, val.ItemCounts));
			jsonValue.Set("outputs", Counts(val.Results, val.ResultCounts));
			jsonValue.Set("nonProductive", val.NonProductive);
			jsonValue.SetIfNotNull("iconTag", val.IconTag);
			return jsonValue;
		}

		private static JsonValue BuildTech(int index)
		{
			TechProto[] array = (((Object)(object)LDB.techs != (Object)null) ? ((ProtoSet<TechProto>)(object)LDB.techs).dataArray : null);
			if (array == null || index >= array.Length)
			{
				return Minimal("tech", index, "越界");
			}
			TechProto val = array[index];
			if (val == null)
			{
				return Minimal("tech", index, "空原型");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", ((Proto)val).ID);
			jsonValue.SetIfNotNull("sid", ((Proto)val).SID);
			jsonValue.Set("name", Clean(((Proto)val).name ?? ((Proto)val).Name));
			jsonValue.SetIfNotNull("description", Clean(val.description));
			jsonValue.SetIfNotNull("conclusion", Clean(val.conclusion));
			jsonValue.Set("level", val.Level);
			jsonValue.Set("maxLevel", val.MaxLevel);
			jsonValue.Set("preTechs", Ints(val.PreTechs));
			jsonValue.Set("preTechsImplicit", Ints(val.PreTechsImplicit));
			jsonValue.Set("items", Ints(val.Items));
			jsonValue.Set("itemPoints", Ints(val.ItemPoints));
			jsonValue.Set("hashNeeded", val.HashNeeded);
			jsonValue.Set("unlockRecipes", Ints(val.UnlockRecipes));
			jsonValue.Set("unlockFunctions", Ints(val.UnlockFunctions));
			jsonValue.Set("unlockValues", Doubles(val.UnlockValues));
			jsonValue.Set("published", val.Published);
			jsonValue.Set("isHiddenTech", val.IsHiddenTech);
			jsonValue.Set("isObsolete", val.IsObsolete);
			jsonValue.SetIfNotNull("iconTag", val.IconTag);
			try
			{
				string value = val.UnlockFunctionText(new StringBuilder());
				if (!string.IsNullOrEmpty(value))
				{
					jsonValue.Set("unlockText", Clean(value));
				}
			}
			catch
			{
			}
			return jsonValue;
		}

		private static JsonValue BuildModel(int index)
		{
			ModelProto[] array = (((Object)(object)LDB.models != (Object)null) ? ((ProtoSet<ModelProto>)(object)LDB.models).dataArray : null);
			if (array == null || index >= array.Length)
			{
				return Minimal("model", index, "越界");
			}
			ModelProto val = array[index];
			if (val == null)
			{
				return Minimal("model", index, "空原型");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", ((Proto)val).ID);
			jsonValue.SetIfNotNull("sid", ((Proto)val).SID);
			string text = null;
			try
			{
				text = val.displayName;
			}
			catch
			{
			}
			jsonValue.Set("name", Clean(string.IsNullOrEmpty(text) ? ("模型 #" + index.ToString(CultureInfo.InvariantCulture)) : text));
			jsonValue.Set("objectType", (int)val.ObjectType);
			jsonValue.SetIfNotNull("prefabPath", val.PrefabPath);
			return jsonValue;
		}

		private static JsonValue BuildVein(int index)
		{
			VeinProto[] array = (((Object)(object)LDB.veins != (Object)null) ? ((ProtoSet<VeinProto>)(object)LDB.veins).dataArray : null);
			if (array == null || index >= array.Length)
			{
				return Minimal("vein", index, "越界");
			}
			VeinProto val = array[index];
			if (val == null)
			{
				return Minimal("vein", index, "空原型");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", ((Proto)val).ID);
			jsonValue.SetIfNotNull("sid", ((Proto)val).SID);
			jsonValue.Set("name", Clean(((Proto)val).name ?? ((Proto)val).Name));
			jsonValue.SetIfNotNull("description", Clean(val.description));
			jsonValue.Set("miningItem", val.MiningItem);
			jsonValue.Set("miningTime", val.MiningTime);
			jsonValue.SetIfNotNull("iconTag", val.IconTag);
			return jsonValue;
		}

		private static JsonValue BuildSignal(int index)
		{
			SignalProto[] array = (((Object)(object)LDB.signals != (Object)null) ? ((ProtoSet<SignalProto>)(object)LDB.signals).dataArray : null);
			if (array == null || index >= array.Length)
			{
				return Minimal("signal", index, "越界");
			}
			SignalProto val = array[index];
			if (val == null)
			{
				return Minimal("signal", index, "空原型");
			}
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", ((Proto)val).ID);
			jsonValue.SetIfNotNull("sid", ((Proto)val).SID);
			jsonValue.Set("name", Clean(((Proto)val).name ?? ((Proto)val).Name));
			jsonValue.SetIfNotNull("iconTag", val.IconTag);
			return jsonValue;
		}

		private static JsonValue Minimal(string kind, int index, string reason)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("id", index);
			jsonValue.Set("name", "（" + kind + " #" + index.ToString(CultureInfo.InvariantCulture) + " 导出失败：" + reason + "）");
			return jsonValue;
		}

		internal static string Clean(string value)
		{
			if (string.IsNullOrEmpty(value))
			{
				return value;
			}
			return Regex.Replace(Regex.Replace(Regex.Replace(Regex.Replace(Regex.Replace(value.Replace("\\r\\n", "\n").Replace("\r\n", "\n").Replace("\r", "\n")
				.Replace("\u00a0", " ")
				.Replace("\u2009", " ")
				.Replace("\u2005", " ")
				.Replace("\u200b", ""), "<[^>]+>", string.Empty), "\\\\+[A-Za-z0-9_\\-]+;", string.Empty), "\\$LKEY_\\d+;", "[按键]"), "[ \\t]+", " "), "\\n{3,}", "\n\n").Trim();
		}

		private static JsonValue Ints(int[] values)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			if (values != null)
			{
				for (int i = 0; i < values.Length; i++)
				{
					jsonValue.Add(values[i]);
				}
			}
			return jsonValue;
		}

		private static JsonValue Doubles(double[] values)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			if (values != null)
			{
				for (int i = 0; i < values.Length; i++)
				{
					jsonValue.Add(values[i]);
				}
			}
			return jsonValue;
		}

		private static JsonValue Counts(int[] ids, int[] counts)
		{
			JsonValue jsonValue = JsonValue.NewArray();
			if (ids == null)
			{
				return jsonValue;
			}
			for (int i = 0; i < ids.Length; i++)
			{
				JsonValue jsonValue2 = JsonValue.NewObject();
				jsonValue2.Set("id", ids[i]);
				jsonValue2.Set("count", (counts == null || i >= counts.Length) ? 1 : counts[i]);
				jsonValue.Add(jsonValue2);
			}
			return jsonValue;
		}
	}
}
