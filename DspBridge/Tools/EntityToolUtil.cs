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
	internal static class EntityToolUtil
	{
		/// <summary>
		/// 盲区修复③：当前玩家悬停/检视的实体 id（Player.controller.actionInspect.inspectId）。
		/// 主线程专用；任何一步缺失都返回 0。
		/// </summary>
		public static int CurrentInspectEntityId()
		{
			try
			{
				Player val = GameMain.mainPlayer;
				if ((Object)(object)val == (Object)null)
				{
					return 0;
				}
				PlayerController val2 = val.controller;
				if ((Object)(object)val2 == (Object)null)
				{
					return 0;
				}
				PlayerAction_Inspect val3 = val2.actionInspect;
				if ((Object)(object)val3 == (Object)null)
				{
					return 0;
				}
				return val3.inspectId;
			}
			catch
			{
				return 0;
			}
		}

		public static PlanetFactory ResolveFactory(JsonValue args, out PlanetData planet)
		{
			planet = GameToolFormat.ResolvePlanet(args);
			if (planet == null)
			{
				return null;
			}
			return planet.factory;
		}

		public static bool HasEntity(PlanetFactory factory, int entityId)
		{
			if (factory != null && factory.entityPool != null && entityId > 0 && entityId < factory.entityCursor)
			{
				return entityId < factory.entityPool.Length;
			}
			return false;
		}

		public static string Category(EntityData e)
		{
			if (e.assemblerId > 0)
			{
				return "assembler";
			}
			if (e.minerId > 0)
			{
				return "miner";
			}
			if (e.inserterId > 0)
			{
				return "inserter";
			}
			if (e.beltId > 0)
			{
				return "belt";
			}
			if (e.stationId > 0)
			{
				return "station";
			}
			if (e.labId > 0)
			{
				return "lab";
			}
			if (e.fractionatorId > 0)
			{
				return "fractionator";
			}
			if (e.ejectorId > 0)
			{
				return "ejector";
			}
			if (e.siloId > 0)
			{
				return "silo";
			}
			if (e.spraycoaterId > 0)
			{
				return "spray_coater";
			}
			if (e.splitterId > 0)
			{
				return "splitter";
			}
			if (e.pilerId > 0)
			{
				return "piler";
			}
			if (e.monitorId > 0)
			{
				return "monitor";
			}
			if (e.storageId > 0)
			{
				return "storage";
			}
			if (e.tankId > 0)
			{
				return "tank";
			}
			if (e.powerGenId > 0)
			{
				return "power_generator";
			}
			if (e.powerNodeId > 0)
			{
				return "power_node";
			}
			if (e.powerAccId > 0)
			{
				return "power_accumulator";
			}
			if (e.powerExcId > 0)
			{
				return "power_exchanger";
			}
			if (e.dispenserId > 0)
			{
				return "dispenser";
			}
			if (e.beaconId > 0)
			{
				return "beacon";
			}
			if (e.speakerId > 0)
			{
				return "speaker";
			}
			if (e.warningId > 0)
			{
				return "warning";
			}
			if (e.turretId > 0)
			{
				return "turret";
			}
			if (e.fieldGenId > 0)
			{
				return "field_generator";
			}
			if (e.battleBaseId > 0)
			{
				return "battle_base";
			}
			if (e.constructionModuleId > 0)
			{
				return "construction_module";
			}
			if (e.combatModuleId > 0)
			{
				return "combat_module";
			}
			return "other";
		}

		public static string ProtoName(int protoId)
		{
			try
			{
				ItemProto val = (((Object)(object)LDB.items != (Object)null) ? ((ProtoSet<ItemProto>)(object)LDB.items).Select(protoId) : null);
				if (val != null && !string.IsNullOrEmpty(((Proto)val).name))
				{
					return ((Proto)val).name;
				}
			}
			catch
			{
			}
			return GameToolFormat.ItemName(protoId);
		}

		public static string RecipeName(int recipeId)
		{
			if (recipeId <= 0)
			{
				return string.Empty;
			}
			try
			{
				RecipeProto val = (((Object)(object)LDB.recipes != (Object)null) ? ((ProtoSet<RecipeProto>)(object)LDB.recipes).Select(recipeId) : null);
				if (val != null && !string.IsNullOrEmpty(((Proto)val).name))
				{
					return ((Proto)val).name;
				}
			}
			catch
			{
			}
			return "#" + recipeId.ToString(CultureInfo.InvariantCulture);
		}

		public static double RecipeSeconds(int recipeId)
		{
			if (recipeId <= 0)
			{
				return 0.0;
			}
			try
			{
				RecipeProto val = (((Object)(object)LDB.recipes != (Object)null) ? ((ProtoSet<RecipeProto>)(object)LDB.recipes).Select(recipeId) : null);
				if (val != null && val.TimeSpend > 0)
				{
					return (double)val.TimeSpend / 60.0;
				}
			}
			catch
			{
			}
			return 0.0;
		}

		public static JsonValue PowerOf(PlanetFactory factory, EntityData entity)
		{
			JsonValue jsonValue = JsonValue.NewObject();
			PowerSystem val = factory?.powerSystem;
			if (val == null)
			{
				return jsonValue;
			}
			if (entity.powerConId > 0 && val.consumerPool != null && entity.powerConId < val.consumerPool.Length)
			{
				PowerConsumerComponent val2 = val.consumerPool[entity.powerConId];
				jsonValue.Set("consumerId", entity.powerConId);
				jsonValue.Set("networkId", val2.networkId);
				jsonValue.Set("requiredKw", GameToolFormat.Round(GameToolFormat.Kw(val2.requiredEnergy)));
				jsonValue.Set("workKw", GameToolFormat.Round(GameToolFormat.Kw(val2.workEnergyPerTick)));
				jsonValue.Set("idleKw", GameToolFormat.Round(GameToolFormat.Kw(val2.idleEnergyPerTick)));
			}
			if (entity.powerGenId > 0 && val.genPool != null && entity.powerGenId < val.genPool.Length)
			{
				PowerGeneratorComponent val3 = val.genPool[entity.powerGenId];
				jsonValue.Set("networkId", val3.networkId);
				jsonValue.Set("genKw", GameToolFormat.Round(GameToolFormat.Kw(val3.genEnergyPerTick)));
				jsonValue.Set("fuelKw", GameToolFormat.Round(GameToolFormat.Kw(val3.useFuelPerTick)));
				jsonValue.Set("photovoltaic", val3.photovoltaic);
				jsonValue.Set("wind", val3.wind);
				jsonValue.Set("geothermal", val3.geothermal);
			}
			if (entity.powerAccId > 0 && val.accPool != null && entity.powerAccId < val.accPool.Length)
			{
				PowerAccumulatorComponent val4 = val.accPool[entity.powerAccId];
				jsonValue.Set("networkId", val4.networkId);
			}
			if (entity.powerNodeId > 0 && val.nodePool != null && entity.powerNodeId < val.nodePool.Length)
			{
				jsonValue.Set("networkId", val.nodePool[entity.powerNodeId].networkId);
			}
			return jsonValue;
		}

		public static JsonValue Vec3(Vector3 value)
		{
			return GameToolFormat.Vec3(value);
		}
	}
}
