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
using UnityEngine.UI.Youthcat;
using Object = UnityEngine.Object;

namespace DspBridge.Tools
{
	internal static class GameToolFormat
	{
		private static TextIconMapping _iconMapSource;

		private static HashSet<string> _renderableIconTags;

		private static TextIconMapping _iconIndexSource;

		private static Dictionary<string, int> _iconIndexByTag;

		/// <summary>
		/// Resolves an icon tag against Configs.builtin.generalIconMapping. Returns the 1-based
		/// position in iconMappings (0 = missing) and the atlas key (IconConfig.key, -1 = missing).
		/// Used by the entities/export "iconIndex check" fields.
		/// </summary>
		public static bool TryIconInfo(string tag, out int mappingIndex, out long iconKey)
		{
			mappingIndex = 0;
			iconKey = -1L;
			if (string.IsNullOrEmpty(tag))
			{
				return false;
			}
			try
			{
				TextIconMapping val = (((Object)(object)Configs.builtin != (Object)null) ? Configs.builtin.generalIconMapping : null);
				if ((Object)(object)val == (Object)null || val.iconMappings == null || val.iconMappings.Length == 0)
				{
					return false;
				}
				if (val != _iconIndexSource || _iconIndexByTag == null)
				{
					Dictionary<string, int> dictionary = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
					IconConfig[] iconMappings = val.iconMappings;
					for (int i = 0; i < iconMappings.Length; i++)
					{
						IconConfig val2 = iconMappings[i];
						if (val2 != null && !string.IsNullOrEmpty(val2.tag) && !dictionary.ContainsKey(val2.tag))
						{
							dictionary[val2.tag] = i + 1;
						}
					}
					_iconIndexSource = val;
					_iconIndexByTag = dictionary;
				}
				int num;
				if (_iconIndexByTag.TryGetValue(tag, out num) && num > 0 && num <= val.iconMappings.Length)
				{
					IconConfig val3 = val.iconMappings[num - 1];
					if (val3 != null)
					{
						mappingIndex = num;
						iconKey = (long)val3.key;
						return true;
					}
				}
			}
			catch
			{
			}
			return false;
		}

		public static int IconMappingIndex(string tag)
		{
			int num;
			long num2;
			if (TryIconInfo(tag, out num, out num2))
			{
				return num;
			}
			return 0;
		}

		public static long IconKey(string tag)
		{
			int num;
			long num2;
			if (TryIconInfo(tag, out num, out num2))
			{
				return num2;
			}
			return -1L;
		}

		public static int Offset(JsonValue args)
		{
			return Math.Max(0, args["offset"].AsInt());
		}

		public static int Limit(JsonValue args, int fallback, int max = 100)
		{
			int num = args["limit"].AsInt(fallback);
			if (num <= 0)
			{
				num = fallback;
			}
			return Math.Min(num, max);
		}

		public static string ItemName(int id)
		{
			try
			{
				ItemProto val = ((ProtoSet<ItemProto>)(object)LDB.items).Select(id);
				if (val != null && !string.IsNullOrEmpty(((Proto)val).name))
				{
					return ((Proto)val).name;
				}
			}
			catch
			{
			}
			return "#" + id.ToString(CultureInfo.InvariantCulture);
		}

		public static string TechName(int id)
		{
			try
			{
				TechProto val = ((ProtoSet<TechProto>)(object)LDB.techs).Select(id);
				if (val != null && !string.IsNullOrEmpty(((Proto)val).name))
				{
					return ((Proto)val).name;
				}
			}
			catch
			{
			}
			return "#" + id.ToString(CultureInfo.InvariantCulture);
		}

		public static string VeinName(EVeinType type)
		{
			try
			{
				VeinProto val = ((ProtoSet<VeinProto>)(object)LDB.veins).Select((int)type);
				if (val != null && !string.IsNullOrEmpty(((Proto)val).name))
				{
					return ((Proto)val).name;
				}
			}
			catch
			{
			}
			return ((object)type/*cast due to constrained. prefix*/).ToString();
		}

		public static bool IsRenderableIconTag(string tag)
		{
			if (string.IsNullOrEmpty(tag))
			{
				return false;
			}
			try
			{
				TextIconMapping val = (((Object)(object)Configs.builtin != (Object)null) ? Configs.builtin.generalIconMapping : null);
				if ((Object)(object)val == (Object)null || val.iconMappings == null || val.iconMappings.Length == 0)
				{
					return false;
				}
				if (val != _iconMapSource || _renderableIconTags == null)
				{
					HashSet<string> hashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					IconConfig[] iconMappings = val.iconMappings;
					foreach (IconConfig val2 in iconMappings)
					{
						if (val2 != null && !string.IsNullOrEmpty(val2.tag))
						{
							hashSet.Add(val2.tag);
						}
					}
					_iconMapSource = val;
					_renderableIconTags = hashSet;
				}
				return _renderableIconTags.Contains(tag);
			}
			catch
			{
				return false;
			}
		}

		public static string ItemIconTag(int id)
		{
			try
			{
				ItemProto val = ((ProtoSet<ItemProto>)(object)LDB.items).Select(id);
				if (val != null && IsRenderableIconTag(val.IconTag))
				{
					return val.IconTag;
				}
			}
			catch
			{
			}
			return string.Empty;
		}

		public static string TechIconTag(int id)
		{
			try
			{
				TechProto val = ((ProtoSet<TechProto>)(object)LDB.techs).Select(id);
				if (val != null && IsRenderableIconTag(val.IconTag))
				{
					return val.IconTag;
				}
			}
			catch
			{
			}
			return string.Empty;
		}

		public static string VeinIconTag(EVeinType type)
		{
			try
			{
				VeinProto val = ((ProtoSet<VeinProto>)(object)LDB.veins).Select((int)type);
				if (val != null && IsRenderableIconTag(val.IconTag))
				{
					return val.IconTag;
				}
			}
			catch
			{
			}
			return string.Empty;
		}

		public static double Kw(long perTick)
		{
			return (double)perTick * 60.0 / 1000.0;
		}

		public static double Kwh(long joules)
		{
			return (double)joules / 3600000.0;
		}

		public static double Round(double value, int digits = 1)
		{
			if (double.IsNaN(value) || double.IsInfinity(value))
			{
				return 0.0;
			}
			return Math.Round(value, digits, MidpointRounding.AwayFromZero);
		}

		public static string PowerDisplay(double kw)
		{
			if (Math.Abs(kw) >= 1000.0)
			{
				return (kw / 1000.0).ToString("0.##", CultureInfo.InvariantCulture) + " MW";
			}
			return kw.ToString("0.#", CultureInfo.InvariantCulture) + " kW";
		}

		public static string TimeDisplay(double seconds)
		{
			if (seconds < 0.0)
			{
				seconds = 0.0;
			}
			TimeSpan timeSpan = TimeSpan.FromSeconds(seconds);
			if (timeSpan.TotalHours >= 1.0)
			{
				return ((int)timeSpan.TotalHours).ToString(CultureInfo.InvariantCulture) + "h" + timeSpan.Minutes.ToString("00", CultureInfo.InvariantCulture) + "m";
			}
			if (timeSpan.TotalMinutes >= 1.0)
			{
				return ((int)timeSpan.TotalMinutes).ToString(CultureInfo.InvariantCulture) + "m" + timeSpan.Seconds.ToString("00", CultureInfo.InvariantCulture) + "s";
			}
			return ((int)timeSpan.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "s";
		}

		public static JsonValue Vec3(Vector3 value)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			jsonValue.Set("x", Round(value.x));
			jsonValue.Set("y", Round(value.y));
			jsonValue.Set("z", Round(value.z));
			return jsonValue;
		}

		public static JsonValue Location(PlanetData planet, Vector3 pos)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			if (planet == null)
			{
				jsonValue.Set("latitude", 0.0);
				jsonValue.Set("longitude", 0.0);
				jsonValue.Set("altitude", 0.0);
				return jsonValue;
			}
			StarData star = planet.star;
			jsonValue.Set("starId", star?.id ?? 0);
			jsonValue.Set("starName", (star != null) ? (star.displayName ?? string.Empty) : string.Empty);
			jsonValue.Set("planetId", planet.id);
			jsonValue.Set("planetName", planet.displayName ?? string.Empty);
			Vector3 val = ((pos.sqrMagnitude > 1E-06f) ? pos.normalized : Vector3.up);
			float num = Mathf.Asin(Mathf.Clamp(val.y, -1f, 1f)) * 57.29578f;
			float num2 = Mathf.Atan2(val.x, 0f - val.z) * 57.29578f;
			jsonValue.Set("latitude", Round(num, 3));
			jsonValue.Set("longitude", Round(num2, 3));
			jsonValue.Set("altitude", Round(pos.magnitude - planet.realRadius));
			try
			{
				int num3 = default;
				int num4 = default;
				int num5 = default;
				int num6 = default;
				bool flag = default;
				bool flag2 = default;
				bool flag3 = default;
				bool flag4 = default;
				Maths.GetLatitudeLongitude(pos, out num3, out num4, out num5, out num6, out flag, out flag2, out flag3, out flag4);
				jsonValue.Set("latitudeText", num3.ToString("00", CultureInfo.InvariantCulture) + "°" + num4.ToString("00", CultureInfo.InvariantCulture) + "′" + (flag ? "N" : (flag2 ? "S" : "")));
				jsonValue.Set("longitudeText", num5.ToString("000", CultureInfo.InvariantCulture) + "°" + num6.ToString("00", CultureInfo.InvariantCulture) + "′" + (flag4 ? "E" : (flag3 ? "W" : "")));
			}
			catch
			{
			}
			return jsonValue;
		}

		public static Vector3 PositionFromLatLon(PlanetData planet, double latitude, double longitude, double altitude)
		{
			double num = latitude * 0.01745329238474369;
			double num2 = longitude * 0.01745329238474369;
			float num3 = ((planet != null) ? planet.realRadius : 0f) + (float)altitude;
			float num4 = Mathf.Cos((float)num) * Mathf.Sin((float)num2);
			float num5 = Mathf.Sin((float)num);
			float num6 = (0f - Mathf.Cos((float)num)) * Mathf.Cos((float)num2);
			return new Vector3(num4, num5, num6) * num3;
		}

		public static void SetLocation(JsonValue obj, PlanetData planet, Vector3 pos, string key = "location")
		{
			obj?.Set(key, Location(planet, pos));
		}

		public static bool TryReadPoint(PlanetData planet, JsonValue obj, out Vector3 pos)
		{
			pos = Vector3.zero;
			if (obj == null || !obj.IsObject)
			{
				return false;
			}
			JsonValue jsonValue = obj["latitude"];
			JsonValue jsonValue2 = obj["longitude"];
			if (jsonValue != null && jsonValue2 != null && !jsonValue.IsNull && !jsonValue2.IsNull)
			{
				double altitude = ((obj["altitude"] != null) ? obj["altitude"].AsDouble() : 0.0);
				pos = PositionFromLatLon(planet, jsonValue.AsDouble(), jsonValue2.AsDouble(), altitude);
				return true;
			}
			JsonValue jsonValue3 = obj["x"];
			JsonValue jsonValue4 = obj["y"];
			JsonValue jsonValue5 = obj["z"];
			if (jsonValue3 == null || jsonValue4 == null || jsonValue5 == null)
			{
				return false;
			}
			pos = new Vector3((float)jsonValue3.AsDouble(), (float)jsonValue4.AsDouble(), (float)jsonValue5.AsDouble());
			return true;
		}

		public static PlanetData ResolvePlanet(JsonValue args)
		{
			int num = args["planetId"].AsInt();
			try
			{
				if (num > 0 && GameMain.data != null && GameMain.data.galaxy != null)
				{
					PlanetData val = GameMain.data.galaxy.PlanetById(num);
					if (val != null)
					{
						return val;
					}
				}
				return (GameMain.data != null) ? GameMain.data.localPlanet : null;
			}
			catch
			{
				return null;
			}
		}

		public static PlanetData ResolvePlanetStrict(JsonValue args)
		{
			JsonValue jsonValue = args["planetId"];
			if (jsonValue != null && !jsonValue.IsNull)
			{
				int num = jsonValue.AsInt();
				if (num <= 0)
				{
					throw new ArgumentException("planetId 必须是正整数");
				}
				return ((GameMain.data != null && GameMain.data.galaxy != null) ? GameMain.data.galaxy.PlanetById(num) : null) ?? throw new ArgumentException("行星 #" + num.ToString(CultureInfo.InvariantCulture) + " 不存在");
			}
			return ((GameMain.data != null) ? GameMain.data.localPlanet : null) ?? throw new ArgumentException("当前没有载入行星");
		}

		public static double PowerSatisfactionPct(PlanetFactory factory)
		{
			if (factory == null || factory.powerSystem == null)
			{
				return 0.0;
			}
			long num = 0L;
			long num2 = 0L;
			PowerSystem powerSystem = factory.powerSystem;
			PowerNetwork[] netPool = powerSystem.netPool;
			if (netPool == null)
			{
				return 0.0;
			}
			for (int i = 1; i < powerSystem.netCursor && i < netPool.Length; i++)
			{
				PowerNetwork val = netPool[i];
				if (val != null)
				{
					num += Math.Max(0L, val.energyRequired);
					num2 += Math.Max(0L, val.energyServed);
				}
			}
			if (num > 0)
			{
				return (double)num2 * 100.0 / (double)num;
			}
			return 100.0;
		}
	}

}
