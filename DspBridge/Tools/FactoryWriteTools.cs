using System;
using System.Globalization;
using UnityEngine;

namespace DspBridge.Tools
{
    /// <summary>
    /// Structured in-game factory / logistics / panel / research L1 write tools (Phase 3).
    ///
    /// Hard rules:
    ///  * NONE of these implement IMenuCapableTool: they require an active non-demo save.
    ///  * All are gated by [Bridge] AllowWrites = true via DspToolCatalog.WriteToolNames.
    ///  * Every entity lookup verifies entityPool[id].id == id && protoId > 0.
    ///  * Item transfers and recipe refunds preserve vanilla inc (proliferator/quality points).
    /// </summary>
    internal static class FactoryWriteCommon
    {
        internal static PlanetData RequireInGamePlanet(JsonValue args)
        {
            if (!GameRefs.IsInGame || GameRefs.IsMenuDemo || GameMain.data == null)
                throw new ToolErrorException("not_in_game", "当前不在有效存档内");
            var planet = GameToolFormat.ResolvePlanet(args);
            if (planet == null)
                throw new ToolErrorException("planet_not_found", "找不到目标行星");
            if (planet.factory == null || planet.factory.entityPool == null)
                throw new ToolErrorException("factory_not_loaded", "目标行星的工厂尚未加载");
            return planet;
        }

        internal static EntityData RequireEntity(PlanetFactory factory, int entityId)
        {
            if (entityId <= 0 || factory == null || factory.entityPool == null || entityId >= factory.entityPool.Length)
                throw new ToolErrorException("entity_not_found", "找不到实体 entityId=" + entityId);
            var e = factory.entityPool[entityId];
            if (e.id != entityId || e.protoId <= 0)
                throw new ToolErrorException("entity_not_found", "实体槽位为空或已复用 entityId=" + entityId);
            return e;
        }

        internal static int SplitInc(ref int totalCount, ref int totalInc, int takeCount)
        {
            if (takeCount <= 0 || totalCount <= 0) return 0;
            if (takeCount >= totalCount)
            {
                var all = totalInc;
                totalCount = 0;
                totalInc = 0;
                return all;
            }
            var num = (int)((long)totalInc * takeCount / totalCount);
            totalCount -= takeCount;
            totalInc -= num;
            return num;
        }
    }

    // ------------------------------------------------------------------ open_panel (L1)

    internal sealed class OpenPanelTool : IGameToolHandler
    {
        public string Name => "open_panel";
        public int TimeoutMs => 5000;

        public IGameToolJob Start(JsonValue args)
        {
            var panel = (args["panel"].AsString("") ?? "").Trim().ToLowerInvariant();
            var open = args["open"].AsBool(true);
            if (string.IsNullOrEmpty(panel))
                throw new ToolErrorException("bad_args", "缺少 panel 参数");

            return new OneShotJob(() =>
            {
                if (!GameRefs.IsInGame || GameRefs.IsMenuDemo)
                    throw new ToolErrorException("not_in_game", "当前不在有效存档内");

                var uiGame = UIRoot.instance != null ? UIRoot.instance.uiGame : null;
                if (uiGame == null)
                    throw new ToolErrorException("ui_unavailable", "UIRoot.instance.uiGame 不可用");

                switch (panel)
                {
                    case "inventory":
                        if (open) uiGame.OpenPlayerInventory(); else uiGame.ShutPlayerInventory();
                        break;
                    case "tech_tree":
                    case "tech":
                        if (open) uiGame.OpenTechTree(); else uiGame.ShutTechTree();
                        break;
                    case "starmap":
                        if (open) uiGame.OpenStarmap(); else uiGame.ShutStarmap();
                        break;
                    case "replicator":
                        if (open) uiGame.OpenReplicatorWindow(); else uiGame.ShutReplicatorWindow();
                        break;
                    case "production":
                    case "statistics":
                    case "stats":
                        if (open) uiGame.OpenProductionWindow(); else uiGame.ShutProductionWindow();
                        break;
                    case "blueprints":
                    case "blueprint":
                        if (open) uiGame.OpenBlueprintBrowser(); else uiGame.ShutBlueprintBrowser();
                        break;
                    case "mecha":
                        if (open) uiGame.OpenMechaWindow(); else uiGame.ShutMechaWindow();
                        break;
                    case "mech_lab":
                        if (open) uiGame.OpenMechLabWindow(); else uiGame.ShutMechLabWindow();
                        break;
                    case "control_panel":
                        if (open) uiGame.OpenControlPanelWindow(); else uiGame.ShutControlPanelWindow();
                        break;
                    case "dashboard":
                        if (open) uiGame.OpenDashboard(); else uiGame.ShutDashboard();
                        break;
                    case "dyson_editor":
                        if (open) uiGame.OpenDysonEditor(); else uiGame.TryShutDysonEditor();
                        break;
                    case "globemap":
                        if (open) uiGame.OpenGlobemap(); else uiGame.ShutGlobemap();
                        break;
                    case "close_all":
                        uiGame.ShutAllFunctionWindow();
                        uiGame.ShutAllFullScreens();
                        open = false;
                        break;
                    default:
                        throw new ToolErrorException("bad_args",
                            "不支持的 panel='" + panel + "'（可选：inventory/tech_tree/starmap/replicator/production/blueprints/mecha/mech_lab/control_panel/dashboard/dyson_editor/globemap/close_all）");
                }

                var o = JsonValue.NewObject();
                o.Set("panel", panel);
                o.Set("open", open);
                o.Set("display", "面板 " + panel + (open ? " 已打开" : " 已关闭"));
                return new GameToolJobResult { Data = o };
            });
        }
    }

    // ------------------------------------------------------------------ set_inspect (L1)

    internal sealed class SetInspectTool : IGameToolHandler
    {
        public string Name => "set_inspect";
        public int TimeoutMs => 5000;

        public IGameToolJob Start(JsonValue args)
        {
            var entityId = args["entityId"].AsInt(0);
            var clear = args["clear"].AsBool(false);
            var objTypeRaw = (args["objectType"].AsString("Entity") ?? "Entity").Trim();

            return new OneShotJob(() =>
            {
                if (!GameRefs.IsInGame || GameRefs.IsMenuDemo)
                    throw new ToolErrorException("not_in_game", "当前不在有效存档内");

                var player = GameMain.mainPlayer;
                var inspect = player != null && player.controller != null ? player.controller.actionInspect : null;
                if (inspect == null)
                    throw new ToolErrorException("inspect_unavailable", "actionInspect 不可用");

                if (clear || entityId <= 0)
                {
                    inspect.InspectNothing();
                    var cleared = JsonValue.NewObject();
                    cleared.Set("inspectType", "None");
                    cleared.Set("inspectId", 0);
                    cleared.Set("display", "已清除检视目标");
                    return new GameToolJobResult { Data = cleared };
                }

                EObjectType objType;
                if (!Enum.TryParse(objTypeRaw, true, out objType)
                    || string.Equals(objTypeRaw, "None", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ToolErrorException("bad_args", "无效 objectType='" + objTypeRaw + "'（可选：Entity/Vegetable/Vein/Prebuild/Enemy/Ruin/Craft）");
                }

                if (objType == EObjectType.Entity)
                {
                    var lp = GameMain.localPlanet ?? GameMain.data.localPlanet;
                    if (lp != null && lp.factory != null)
                    {
                        FactoryWriteCommon.RequireEntity(lp.factory, entityId);
                    }
                }

                inspect.SetInspectee(objType, entityId);

                var o = JsonValue.NewObject();
                o.Set("inspectType", inspect.inspectType.ToString());
                o.Set("inspectId", inspect.inspectId);
                o.Set("display", "已设置检视目标 " + inspect.inspectType + " #" + inspect.inspectId);
                return new GameToolJobResult { Data = o };
            });
        }
    }

    // ------------------------------------------------------------------ set_recipe (L1)

    internal sealed class SetRecipeTool : IGameToolHandler
    {
        public string Name => "set_recipe";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var entityId = args["entityId"].AsInt(0);
            var recipeId = args["recipeId"].AsInt(0);
            if (entityId <= 0) throw new ToolErrorException("bad_args", "entityId 必须为正整数");
            if (recipeId < 0) throw new ToolErrorException("bad_args", "recipeId 不能为负数（0 = 清除配方）");

            return new OneShotJob(() =>
            {
                var planet = FactoryWriteCommon.RequireInGamePlanet(args);
                var factory = planet.factory;
                var entity = FactoryWriteCommon.RequireEntity(factory, entityId);
                var player = GameMain.mainPlayer;

                if (recipeId > 0)
                {
                    var recipeProto = LDB.recipes != null ? LDB.recipes.Select(recipeId) : null;
                    if (recipeProto == null)
                        throw new ToolErrorException("recipe_not_found", "找不到配方 recipeId=" + recipeId);
                }

                var refundedItems = JsonValue.NewArray();
                int oldRecipeId;
                string kind;

                if (entity.assemblerId > 0 && factory.factorySystem != null && factory.factorySystem.assemblerPool != null
                    && entity.assemblerId < factory.factorySystem.assemblerPool.Length)
                {
                    kind = "assembler";
                    ref var a = ref factory.factorySystem.assemblerPool[entity.assemblerId];
                    oldRecipeId = a.recipeId;

                    if (oldRecipeId != recipeId)
                    {
                        var exec = a.recipeExecuteData;
                        if (exec != null && player != null)
                        {
                            if (exec.requires != null && a.served != null)
                            {
                                var n = Math.Min(exec.requires.Length, a.served.Length);
                                for (var i = 0; i < n; i++)
                                {
                                    var cnt = a.served[i];
                                    if (cnt <= 0) continue;
                                    var inc = a.incServed != null && i < a.incServed.Length ? a.incServed[i] : 0;
                                    player.TryAddItemToPackage(exec.requires[i], cnt, inc, throwTrash: true, 0, trashLife: false);
                                    var r = JsonValue.NewObject();
                                    r.Set("itemId", exec.requires[i]);
                                    r.Set("count", cnt);
                                    r.Set("inc", inc);
                                    r.Set("source", "served");
                                    refundedItems.Add(r);
                                }
                            }
                            if (exec.products != null && a.produced != null)
                            {
                                var n = Math.Min(exec.products.Length, a.produced.Length);
                                for (var i = 0; i < n; i++)
                                {
                                    var cnt = a.produced[i];
                                    if (cnt <= 0) continue;
                                    player.TryAddItemToPackage(exec.products[i], cnt, 0, throwTrash: true, 0, trashLife: false);
                                    var r = JsonValue.NewObject();
                                    r.Set("itemId", exec.products[i]);
                                    r.Set("count", cnt);
                                    r.Set("inc", 0);
                                    r.Set("source", "produced");
                                    refundedItems.Add(r);
                                }
                            }
                        }

                        a.SetRecipe(recipeId, factory.entitySignPool);
                    }
                }
                else if (entity.labId > 0 && factory.factorySystem != null && factory.factorySystem.labPool != null
                         && entity.labId < factory.factorySystem.labPool.Length)
                {
                    kind = "lab";
                    ref var lab = ref factory.factorySystem.labPool[entity.labId];
                    oldRecipeId = lab.recipeId;

                    var exec = lab.recipeExecuteData;
                    if (exec != null && player != null && !lab.researchMode)
                    {
                        if (exec.requires != null && lab.served != null)
                        {
                            var n = Math.Min(exec.requires.Length, lab.served.Length);
                            for (var i = 0; i < n; i++)
                            {
                                var cnt = lab.served[i];
                                if (cnt <= 0) continue;
                                var inc = lab.incServed != null && i < lab.incServed.Length ? lab.incServed[i] : 0;
                                player.TryAddItemToPackage(exec.requires[i], cnt, inc, throwTrash: true, 0, trashLife: false);
                                var r = JsonValue.NewObject();
                                r.Set("itemId", exec.requires[i]);
                                r.Set("count", cnt);
                                r.Set("inc", inc);
                                r.Set("source", "served");
                                refundedItems.Add(r);
                            }
                        }
                        if (exec.products != null && lab.produced != null)
                        {
                            var n = Math.Min(exec.products.Length, lab.produced.Length);
                            for (var i = 0; i < n; i++)
                            {
                                var cnt = lab.produced[i];
                                if (cnt <= 0) continue;
                                player.TryAddItemToPackage(exec.products[i], cnt, 0, throwTrash: true, 0, trashLife: false);
                                var r = JsonValue.NewObject();
                                r.Set("itemId", exec.products[i]);
                                r.Set("count", cnt);
                                r.Set("inc", 0);
                                r.Set("source", "produced");
                                refundedItems.Add(r);
                            }
                        }
                    }

                    lab.SetFunction(false, recipeId, 0, factory.entitySignPool);
                }
                else
                {
                    throw new ToolErrorException("entity_has_no_recipe", "目标建筑不是制造台/熔炉/研究站：entityId=" + entityId);
                }

                var o = JsonValue.NewObject();
                o.Set("planetId", planet.id);
                o.Set("entityId", entityId);
                o.Set("kind", kind);
                o.Set("oldRecipeId", oldRecipeId);
                o.Set("newRecipeId", recipeId);
                o.Set("refunded", refundedItems);
                o.Set("display", kind + " #" + entityId + " 配方已切换：" + oldRecipeId + " -> " + recipeId + "（退还 " + refundedItems.Count + " 项）");
                return new GameToolJobResult { Data = o };
            });
        }
    }

    // ------------------------------------------------------------------ set_storage_filter (L1)

    internal sealed class SetStorageFilterTool : IGameToolHandler
    {
        public string Name => "set_storage_filter";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var entityId = args["entityId"].AsInt(0);
            if (entityId <= 0) throw new ToolErrorException("bad_args", "entityId 必须为正整数");
            var hasBans = args["bans"] != null && !args["bans"].IsNull;
            var bans = hasBans ? args["bans"].AsInt(-1) : -1;
            var slotIndex = args["slotIndex"].AsInt(-1);
            var filterItemId = args["filterItemId"].AsInt(0);
            if (!hasBans && slotIndex < 0)
                throw new ToolErrorException("bad_args", "必须提供 bans（禁用格数）或 slotIndex（过滤格下标）之一");

            return new OneShotJob(() =>
            {
                var planet = FactoryWriteCommon.RequireInGamePlanet(args);
                var factory = planet.factory;
                var entity = FactoryWriteCommon.RequireEntity(factory, entityId);
                if (entity.storageId <= 0 || factory.factoryStorage == null || factory.factoryStorage.storagePool == null
                    || entity.storageId >= factory.factoryStorage.storagePool.Length)
                    throw new ToolErrorException("entity_has_no_storage", "目标建筑没有储物箱：entityId=" + entityId);

                var storage = factory.factoryStorage.storagePool[entity.storageId];
                if (storage == null)
                    throw new ToolErrorException("storage_not_found", "storageId=" + entity.storageId + " 不存在");

                var prevBans = storage.bans;
                if (hasBans)
                {
                    if (bans < 0 || bans > storage.size)
                        throw new ToolErrorException("bad_args", "bans 必须在 0.." + storage.size + " 之间");
                    storage.SetBans(bans);
                }

                int prevFilter = -1;
                if (slotIndex >= 0)
                {
                    if (storage.grids == null || slotIndex >= storage.size || slotIndex >= storage.grids.Length)
                        throw new ToolErrorException("bad_args", "slotIndex 超出范围 0.." + Math.Max(0, storage.size - 1));
                    if (filterItemId > 0 && (LDB.items == null || LDB.items.Select(filterItemId) == null))
                        throw new ToolErrorException("item_not_found", "找不到物品 filterItemId=" + filterItemId);
                    var curGrid = storage.grids[slotIndex];
                    if (filterItemId > 0 && curGrid.itemId > 0 && curGrid.count > 0 && curGrid.itemId != filterItemId)
                        throw new ToolErrorException("slot_not_empty", "槽位 " + slotIndex + " 当前已有其它物品 itemId=" + curGrid.itemId + " x" + curGrid.count + "，无法直接设置过滤为 " + filterItemId);
                    prevFilter = curGrid.filter;
                    storage.SetFilter(slotIndex, filterItemId);
                }

                var o = JsonValue.NewObject();
                o.Set("planetId", planet.id);
                o.Set("entityId", entityId);
                o.Set("storageId", entity.storageId);
                o.Set("storageType", storage.type.ToString());
                o.Set("size", storage.size);
                o.Set("prevBans", prevBans);
                o.Set("bans", storage.bans);
                if (slotIndex >= 0)
                {
                    o.Set("slotIndex", slotIndex);
                    o.Set("prevFilterItemId", prevFilter);
                    o.Set("filterItemId", storage.grids[slotIndex].filter);
                }
                o.Set("display", "储物箱 #" + entityId + " 设置更新：bans=" + storage.bans
                                 + (slotIndex >= 0 ? (", slot[" + slotIndex + "].filter=" + storage.grids[slotIndex].filter) : ""));
                return new GameToolJobResult { Data = o };
            });
        }
    }

    // ------------------------------------------------------------------ set_station_slot (L1)

    internal sealed class SetStationSlotTool : IGameToolHandler
    {
        public string Name => "set_station_slot";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var entityId = args["entityId"].AsInt(0);
            var slotIndex = args["slotIndex"].AsInt(-1);
            var itemId = args["itemId"].AsInt(0);
            var maxCount = args["max"].AsInt(0);
            var localRaw = (args["localLogic"].AsString("None") ?? "None").Trim();
            var remoteRaw = (args["remoteLogic"].AsString("None") ?? "None").Trim();

            if (entityId <= 0 || slotIndex < 0)
                throw new ToolErrorException("bad_args", "entityId 须 >0，slotIndex 须 >=0");
            if (itemId < 0 || maxCount < 0)
                throw new ToolErrorException("bad_args", "itemId / max 不能为负数");

            ELogisticStorage localLogic, remoteLogic;
            if (!Enum.TryParse(localRaw, true, out localLogic))
                throw new ToolErrorException("bad_args", "无效 localLogic='" + localRaw + "'（None/Supply/Demand）");
            if (!Enum.TryParse(remoteRaw, true, out remoteLogic))
                throw new ToolErrorException("bad_args", "无效 remoteLogic='" + remoteRaw + "'（None/Supply/Demand）");

            return new OneShotJob(() =>
            {
                var planet = FactoryWriteCommon.RequireInGamePlanet(args);
                var factory = planet.factory;
                var entity = FactoryWriteCommon.RequireEntity(factory, entityId);
                if (entity.stationId <= 0 || factory.transport == null || factory.transport.stationPool == null
                    || entity.stationId >= factory.transport.stationPool.Length)
                    throw new ToolErrorException("entity_has_no_station", "目标建筑不是物流塔：entityId=" + entityId);

                var station = factory.transport.stationPool[entity.stationId];
                if (station == null || station.storage == null)
                    throw new ToolErrorException("station_not_found", "stationId=" + entity.stationId + " 不存在");
                if (slotIndex >= station.storage.Length)
                    throw new ToolErrorException("bad_args", "slotIndex 超出物流塔槽位范围 0.." + (station.storage.Length - 1));
                if (itemId > 0 && (LDB.items == null || LDB.items.Select(itemId) == null))
                    throw new ToolErrorException("item_not_found", "找不到物品 itemId=" + itemId);

                var before = station.storage[slotIndex];
                var prevItemId = before.itemId;
                var prevMax = before.max;
                var prevLocal = before.localLogic.ToString();
                var prevRemote = before.remoteLogic.ToString();

                factory.transport.SetStationStorage(
                    entity.stationId, slotIndex, itemId, maxCount, localLogic, remoteLogic, GameMain.mainPlayer);

                var after = station.storage[slotIndex];
                var o = JsonValue.NewObject();
                o.Set("planetId", planet.id);
                o.Set("entityId", entityId);
                o.Set("stationId", entity.stationId);
                o.Set("slotIndex", slotIndex);
                o.Set("prevItemId", prevItemId);
                o.Set("prevMax", prevMax);
                o.Set("prevLocalLogic", prevLocal);
                o.Set("prevRemoteLogic", prevRemote);
                o.Set("itemId", after.itemId);
                o.Set("max", after.max);
                o.Set("localLogic", after.localLogic.ToString());
                o.Set("remoteLogic", after.remoteLogic.ToString());
                o.Set("display", "物流塔 #" + entityId + " 槽位[" + slotIndex + "] 已设 item=" + after.itemId
                                 + ", max=" + after.max + ", local=" + after.localLogic + ", remote=" + after.remoteLogic);
                return new GameToolJobResult { Data = o };
            });
        }
    }

    // ------------------------------------------------------------------ set_research (L1)

    internal sealed class SetResearchTool : IGameToolHandler
    {
        public string Name => "set_research";
        public int TimeoutMs => 5000;

        public IGameToolJob Start(JsonValue args)
        {
            var action = (args["action"].AsString("enqueue") ?? "enqueue").Trim().ToLowerInvariant();
            var techId = args["techId"].AsInt(0);
            if (action != "enqueue" && action != "start" && action != "remove" && action != "dequeue" && action != "clear_queue")
                throw new ToolErrorException("bad_args", "action 必须是 start / enqueue / remove / dequeue / clear_queue 之一");
            if ((action == "enqueue" || action == "start" || action == "remove") && techId <= 0)
                throw new ToolErrorException("bad_args", "该 action 需要正整数 techId");

            return new OneShotJob(() =>
            {
                if (!GameRefs.IsInGame || GameRefs.IsMenuDemo || GameMain.data == null || GameMain.data.history == null)
                    throw new ToolErrorException("not_in_game", "当前不在有效存档内");

                var history = GameMain.data.history;
                var prevCurrent = history.currentTech;
                var prevLen = history.techQueueLength;

                switch (action)
                {
                    case "clear_queue":
                        while (history.techQueueLength > 0)
                        {
                            history.RemoveTechInQueue(history.techQueueLength - 1);
                        }
                        break;
                    case "dequeue":
                        if (history.techQueueLength > 0) history.DequeueTech();
                        break;
                    case "remove":
                        for (var i = history.techQueueLength - 1; i >= 0; i--)
                        {
                            if (history.techQueue != null && i < history.techQueue.Length && history.techQueue[i] == techId)
                            {
                                history.RemoveTechInQueue(i);
                            }
                        }
                        break;
                    case "enqueue":
                    case "start":
                        if (LDB.techs == null || LDB.techs.Select(techId) == null)
                            throw new ToolErrorException("tech_not_found", "找不到科技 techId=" + techId);
                        if (action == "start")
                        {
                            while (history.techQueueLength > 0) history.RemoveTechInQueue(history.techQueueLength - 1);
                        }
                        if (!history.CanEnqueueTech(techId))
                            throw new ToolErrorException("tech_cannot_enqueue", "科技无法入队（前置未满足、已解锁或队列已满）：techId=" + techId);
                        history.EnqueueTech(techId);
                        break;
                }

                var queue = JsonValue.NewArray();
                if (history.techQueue != null)
                {
                    var n = Math.Min(history.techQueueLength, history.techQueue.Length);
                    for (var i = 0; i < n; i++) queue.Add(history.techQueue[i]);
                }

                var o = JsonValue.NewObject();
                o.Set("action", action);
                o.Set("techId", techId);
                o.Set("prevCurrentTech", prevCurrent);
                o.Set("prevQueueLength", prevLen);
                o.Set("currentTech", history.currentTech);
                o.Set("queueLength", history.techQueueLength);
                o.Set("queue", queue);
                o.Set("display", "研究队列已更新 (" + action + "): currentTech=" + history.currentTech + ", queueLen=" + history.techQueueLength);
                return new GameToolJobResult { Data = o };
            });
        }
    }

    // ------------------------------------------------------------------ storage_transfer (L1)

    internal sealed class StorageTransferTool : IGameToolHandler
    {
        public string Name => "storage_transfer";
        public int TimeoutMs => 10000;

        public IGameToolJob Start(JsonValue args)
        {
            var direction = (args["direction"].AsString("take") ?? "take").Trim().ToLowerInvariant();
            if (direction != "take" && direction != "put")
                throw new ToolErrorException("bad_args", "direction 必须是 take（建筑->背包）或 put（背包->建筑）");
            var entityId = args["entityId"].AsInt(0);
            var itemId = args["itemId"].AsInt(0);
            var count = args["count"].AsInt(1);
            if (entityId <= 0 || itemId <= 0 || count <= 0)
                throw new ToolErrorException("bad_args", "entityId, itemId, count 必须为正整数");

            return new OneShotJob(() =>
            {
                var planet = FactoryWriteCommon.RequireInGamePlanet(args);
                var factory = planet.factory;
                var entity = FactoryWriteCommon.RequireEntity(factory, entityId);
                var player = GameMain.mainPlayer;
                if (player == null || player.package == null)
                    throw new ToolErrorException("player_unavailable", "玩家背包不可用");

                int moved = 0, movedInc = 0, returned = 0, lost = 0, lostInc = 0;
                string targetKind;

                if (entity.storageId > 0 && factory.factoryStorage != null && factory.factoryStorage.storagePool != null
                    && entity.storageId < factory.factoryStorage.storagePool.Length)
                {
                    targetKind = "storage";
                    var storage = factory.factoryStorage.storagePool[entity.storageId];
                    if (storage == null) throw new ToolErrorException("storage_not_found", "storageId=" + entity.storageId + " 不存在");

                    if (direction == "take")
                    {
                        var inc = 0;
                        var taken = storage.TakeItem(itemId, count, out inc);
                        var added = taken > 0 ? player.TryAddItemToPackage(itemId, taken, inc, false, 0, false) : 0;
                        if (added < 0) added = 0;
                        if (added > taken) added = taken;
                        var remain = taken - added;
                        var remainInc = taken > 0 ? (int)((long)inc * remain / taken) : 0;
                        if (remain > 0)
                        {
                            var li = 0;
                            returned = storage.AddItem(itemId, remain, remainInc, out li, false);
                            lostInc = li;
                            lost = remain - returned;
                        }
                        moved = added;
                        movedInc = inc - remainInc;
                    }
                    else
                    {
                        var inc = 0;
                        var taken = player.package.TakeItem(itemId, count, out inc);
                        var remainInc = 0;
                        var added = taken > 0 ? storage.AddItem(itemId, taken, inc, out remainInc, false) : 0;
                        if (added < 0) added = 0;
                        if (added > taken) added = taken;
                        var remain = taken - added;
                        if (remain > 0)
                        {
                            var retCount = player.TryAddItemToPackage(itemId, remain, remainInc, true, 0, false);
                            returned = Math.Max(0, retCount);
                            lost = remain - returned;
                        }
                        moved = added;
                        movedInc = inc - remainInc;
                    }
                }
                else if (entity.stationId > 0 && factory.transport != null && factory.transport.stationPool != null
                         && entity.stationId < factory.transport.stationPool.Length)
                {
                    targetKind = "station";
                    var station = factory.transport.stationPool[entity.stationId];
                    if (station == null) throw new ToolErrorException("station_not_found", "stationId=" + entity.stationId + " 不存在");

                    if (direction == "take")
                    {
                        var reqItem = itemId;
                        var reqCount = count;
                        var inc = 0;
                        station.TakeItem(ref reqItem, ref reqCount, out inc);
                        var taken = reqCount;
                        var added = taken > 0 ? player.TryAddItemToPackage(itemId, taken, inc, false, 0, false) : 0;
                        if (added < 0) added = 0;
                        if (added > taken) added = taken;
                        var remain = taken - added;
                        var remainInc = taken > 0 ? (int)((long)inc * remain / taken) : 0;
                        if (remain > 0)
                        {
                            returned = station.AddItem(itemId, remain, remainInc);
                            lost = remain - returned;
                        }
                        moved = added;
                        movedInc = inc - remainInc;
                    }
                    else
                    {
                        var inc = 0;
                        var taken = player.package.TakeItem(itemId, count, out inc);
                        var added = taken > 0 ? station.AddItem(itemId, taken, inc) : 0;
                        if (added < 0) added = 0;
                        if (added > taken) added = taken;
                        var remain = taken - added;
                        var remainInc = taken > 0 ? (int)((long)inc * remain / taken) : 0;
                        if (remain > 0)
                        {
                            var retCount = player.TryAddItemToPackage(itemId, remain, remainInc, true, 0, false);
                            returned = Math.Max(0, retCount);
                            lost = remain - returned;
                        }
                        moved = added;
                        movedInc = inc - remainInc;
                    }
                }
                else
                {
                    throw new ToolErrorException("entity_has_no_storage", "目标建筑既没有储物箱也不是物流塔：entityId=" + entityId);
                }

                var o = JsonValue.NewObject();
                o.Set("planetId", planet.id);
                o.Set("entityId", entityId);
                o.Set("targetKind", targetKind);
                o.Set("direction", direction);
                o.Set("itemId", itemId);
                o.Set("requested", count);
                o.Set("moved", moved);
                o.Set("movedInc", movedInc);
                o.Set("returned", returned);
                o.Set("lost", lost);
                o.Set("lostInc", lostInc);
                o.Set("display", targetKind + " #" + entityId + " " + direction + " item=" + itemId
                                 + " 实际转移 " + moved + "（inc=" + movedInc + ", 退回=" + returned + "）");
                return new GameToolJobResult { Data = o };
            });
        }
    }
}
