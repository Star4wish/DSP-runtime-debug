using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DspBridge.Tools
{
    /// <summary>A dispatcher job that may hold a temporary global state (e.g. un-pause) and must
    /// clean it up when the dispatcher times out or cancels the call.</summary>
    internal interface IGameToolAbortable
    {
        void Abort(string reason);
    }

    internal sealed class BeltCell
    {
        public int Slot;
        public int BufferIndex;
        public int MarkerIndex;
        public int CargoId = -1;
        public int ItemId;
        public int Stack;
        public int Inc;
        public bool Ghost;
        public bool BadCargoId;
        public string ItemName = "";
    }

    /// <summary>
    /// Correct CargoPath buffer decoder. A cargo occupies 10 bytes:
    ///   [246, 247, 248, 249, 250, id%100+1, id/100%100+1, id/10000%100+1, id/1000000%100+1, 255]
    /// (verified in the game's InsertItemDirect/InsertCargoDirect and PresentCargos). The old
    /// IcarusII code scanned for 246 and mis-decoded the cargo id; this walks the marker at
    /// slot+4 (value 250) instead.
    /// </summary>
    internal static class BeltPathReader
    {
        public static List<BeltCell> Read(CargoPath path, int maxCells)
        {
            var list = new List<BeltCell>();
            if (path == null || path.buffer == null || maxCells <= 0) return list;

            var buffer = path.buffer;
            var len = path.pathLength;
            if (len <= 0 || len > buffer.Length) len = buffer.Length;
            var pool = path.cargoContainer != null ? path.cargoContainer.cargoPool : null;

            for (var i = 4; i + 5 < len; i++)
            {
                // Marker byte 250 at the centre of the 10-byte slot, with the 246..249 prologue.
                if (buffer[i] != 250 || buffer[i - 4] != 246 || buffer[i - 1] != 249) continue;

                var cell = new BeltCell { BufferIndex = i - 4, MarkerIndex = i, Slot = (i - 4) / 10 };
                var cargoId = (buffer[i + 1] - 1) + (buffer[i + 2] - 1) * 100
                              + (buffer[i + 3] - 1) * 10000 + (buffer[i + 4] - 1) * 1000000;
                cell.CargoId = cargoId;

                if (pool != null && cargoId >= 0 && cargoId < pool.Length)
                {
                    var cargo = pool[cargoId];
                    cell.ItemId = cargo.item;
                    cell.Stack = cargo.stack;
                    cell.Inc = cargo.inc;
                    cell.Ghost = cargo.item == 0;
                    cell.ItemName = cargo.item > 0 ? EntityToolUtil.ProtoName(cargo.item) : "";
                }
                else
                {
                    cell.Ghost = true;
                    cell.BadCargoId = true;
                }

                list.Add(cell);
                if (list.Count >= maxCells) break;
                i += 5;   // loop ++ moves to the byte after the 10-byte slot
            }
            return list;
        }

        public static int CountCargos(CargoPath path)
        {
            return Read(path, int.MaxValue).Count;
        }

        public static int CountGhosts(CargoPath path)
        {
            var n = 0;
            foreach (var c in Read(path, int.MaxValue)) if (c.Ghost) n++;
            return n;
        }
    }

    internal static class ModToolCommon
    {
        public static long NowMs()
        {
            try { return Stopwatch.GetTimestamp() * 1000L / Stopwatch.Frequency; }
            catch (Exception) { return 0; }
        }

        public static double Round(double v, int digits = 3)
        {
            if (double.IsNaN(v) || double.IsInfinity(v)) return 0;
            return Math.Round(v, digits);
        }

        /// <summary>Resolve {entityId} or fall back to the player's current inspect target.</summary>
        public static int EntityIdOrDefault(JsonValue args, int fallback)
        {
            var id = args["entityId"].AsInt(0);
            if (id > 0) return id;
            return fallback > 0 ? fallback : EntityToolUtil.CurrentInspectEntityId();
        }
    }

    // ------------------------------------------------------------------ inspect_belt_raw

    internal sealed class InspectBeltRawTool : IGameToolHandler
    {
        public string Name => "inspect_belt_raw";
        public int TimeoutMs => 5000;

        public IGameToolJob Start(JsonValue args)
        {
            var planet = GameToolFormat.ResolvePlanet(args);
            if (planet == null) throw new ArgumentException("找不到行星");

            var beltId = args["beltId"].AsInt(0);
            var entityId = args["entityId"].AsInt(0);
            if (beltId <= 0 && entityId <= 0)
            {
                entityId = EntityToolUtil.CurrentInspectEntityId();
                if (entityId <= 0) throw new ArgumentException("需要 beltId 或 entityId（省略时取当前悬停/检视实体）");
            }
            var maxCells = args["maxCells"].AsInt(200);
            if (maxCells <= 0) maxCells = 200;
            if (maxCells > 2000) maxCells = 2000;
            var ghostOnly = args["ghostOnly"].AsBool(false);

            var p = planet;
            var b = beltId;
            var e = entityId;
            var m = maxCells;
            return new OneShotJob(() => new GameToolJobResult { Data = Build(p, e, b, m, ghostOnly) });
        }

        private static JsonValue Build(PlanetData planet, int entityId, int beltId, int maxCells, bool ghostOnly)
        {
            var result = JsonValue.NewObject();
            result.Set("planetId", planet.id);
            result.Set("available", false);

            var factory = planet.factory;
            if (factory == null || factory.entityPool == null)
            {
                result.Set("reason", "factory_not_loaded");
                result.Set("display", "该行星的工厂尚未加载");
                return result;
            }

            if (beltId <= 0)
            {
                if (!EntityToolUtil.HasEntity(factory, entityId) || entityId >= factory.entityPool.Length
                    || factory.entityPool[entityId].id != entityId || factory.entityPool[entityId].protoId <= 0)
                {
                    result.Set("reason", "entity_not_found");
                    result.Set("entityId", entityId);
                    return result;
                }
                beltId = factory.entityPool[entityId].beltId;
                if (beltId <= 0)
                {
                    result.Set("reason", "entity_has_no_belt");
                    result.Set("entityId", entityId);
                    return result;
                }
            }

            var traffic = factory.cargoTraffic;
            if (traffic == null || traffic.pathPool == null || beltId < 0 || beltId >= traffic.pathPool.Length
                || traffic.pathPool[beltId] == null)
            {
                result.Set("reason", "belt_not_found");
                result.Set("beltId", beltId);
                return result;
            }

            var path = traffic.pathPool[beltId];
            var belt = traffic.beltPool != null && beltId < traffic.beltPool.Length ? traffic.beltPool[beltId] : default(BeltComponent);
            var all = BeltPathReader.Read(path, maxCells + 1);
            var truncated = all.Count > maxCells;
            if (truncated) all.RemoveAt(all.Count - 1);

            var ghostTotal = 0;
            var shown = 0;
            var cellArray = JsonValue.NewArray();
            var firstGhost = "";
            foreach (var c in all)
            {
                if (c.Ghost) ghostTotal++;
                if (ghostOnly && !c.Ghost) continue;
                if (shown >= maxCells) { truncated = true; break; }

                var o = JsonValue.NewObject();
                o.Set("slot", c.Slot);
                o.Set("bufferIndex", c.BufferIndex);
                o.Set("markerIndex", c.MarkerIndex);
                o.Set("cargoId", c.CargoId);
                o.Set("itemId", c.ItemId);
                o.Set("itemName", c.ItemName ?? "");
                o.Set("iconTag", c.ItemId > 0 ? GameToolFormat.ItemIconTag(c.ItemId) : "");
                o.Set("stack", c.Stack);
                o.Set("inc", c.Inc);
                o.Set("perItem", c.Stack > 0 ? ModToolCommon.Round((double)c.Inc / c.Stack) : 0.0);
                o.Set("ghost", c.Ghost);
                if (c.BadCargoId) o.Set("badCargoId", true);
                cellArray.Add(o);
                if (c.Ghost && firstGhost.Length == 0)
                    firstGhost = "slot " + c.Slot.ToString(CultureInfo.InvariantCulture) + " (cargoId=" + c.CargoId.ToString(CultureInfo.InvariantCulture) + ")";
                shown++;
            }

            result.Set("available", true);
            result.Set("beltId", beltId);
            if (entityId > 0) result.Set("entityId", entityId);
            result.Set("bufferLength", path.pathLength);
            result.Set("bufferArrayLength", path.buffer != null ? path.buffer.Length : 0);
            result.Set("cargoCapacity", path.cargoCapacity);
            result.Set("pathLength", path.pathLength);
            result.Set("itemsPerSec", ModToolCommon.Round((double)belt.speed * 60.0 / 10.0, 2));
            result.Set("segPathId", belt.segPathId);
            result.Set("segIndex", belt.segIndex);
            result.Set("segLength", belt.segLength);
            result.Set("outputId", belt.outputId);
            result.Set("backInputId", belt.backInputId);
            result.Set("leftInputId", belt.leftInputId);
            result.Set("rightInputId", belt.rightInputId);
            result.Set("cargoCount", BeltPathReader.CountCargos(path));
            result.Set("ghostCount", ghostOnly ? ghostTotal : ghostTotal);
            result.Set("ghostOnly", ghostOnly);
            result.Set("returned", shown);
            result.Set("truncated", truncated);
            result.Set("ghost", ghostTotal > 0);
            result.Set("cells", cellArray);

            var display = "带 pathId=" + belt.segPathId.ToString(CultureInfo.InvariantCulture)
                          + " 共 " + path.pathLength.ToString(CultureInfo.InvariantCulture) + " 字节；列出 " + shown.ToString(CultureInfo.InvariantCulture) + " 格"
                          + (ghostTotal > 0 ? ("；⚠ 发现 item==0 幽灵货 " + ghostTotal.ToString(CultureInfo.InvariantCulture) + " 格，首格 " + firstGhost) : "；无 item==0 幽灵货");
            result.Set("display", display);
            return result;
        }
    }

    // ------------------------------------------------------------------ watch_entity

    internal sealed class WatchEntityTool : IGameToolHandler
    {
        public string Name => "watch_entity";
        public int TimeoutMs => 90000;

        public IGameToolJob Start(JsonValue args)
        {
            var planet = GameToolFormat.ResolvePlanet(args);
            if (planet == null) throw new ArgumentException("找不到行星");

            var entityId = ModToolCommon.EntityIdOrDefault(args, 0);
            if (entityId <= 0) throw new ArgumentException("entityId 缺失，且当前没有悬停/检视的实体");

            var ticks = args["ticks"].AsInt(30);
            if (ticks < 1) ticks = 1;
            if (ticks > 600) ticks = 600;
            var interval = args["interval"].AsInt(1);
            if (interval < 1) interval = 1;
            if (interval > 60) interval = 60;

            var factory = planet.factory;
            if (factory == null || factory.entityPool == null || !EntityToolUtil.HasEntity(factory, entityId)
                || entityId >= factory.entityPool.Length || factory.entityPool[entityId].id != entityId
                || factory.entityPool[entityId].protoId <= 0)
            {
                throw new ArgumentException("entity_not_found: 当前星球没有这个实体的建筑（entityId=" + entityId.ToString(CultureInfo.InvariantCulture) + "）");
            }

            return new WatchJob(planet, entityId, ticks, interval);
        }

        private sealed class Sample
        {
            public long Tick;
            public double StorageCount, StorageInc, StationCount, StationInc;
            public double AssemblerServed, AssemblerProduced, AssemblerTime, PowerKw;
        }

        private sealed class WatchJob : IGameToolJob
        {
            private readonly PlanetData _planet;
            private readonly int _entityId;
            private readonly int _ticks;
            private readonly int _interval;
            private readonly List<Sample> _raw = new List<Sample>();
            private readonly List<JsonValue> _samples = new List<JsonValue>();
            private long _nextTick;
            private long _lastTick;
            private long _lastProgressMs;
            private string _reason;
            private bool _done;

            public WatchJob(PlanetData planet, int entityId, int ticks, int interval)
            {
                _planet = planet;
                _entityId = entityId;
                _ticks = ticks;
                _interval = interval;
                _lastTick = GameMain.gameTick;
                _nextTick = _lastTick + interval;
                _lastProgressMs = ModToolCommon.NowMs();
                Record(GameMain.gameTick);
                if (_raw.Count >= _ticks) _done = true;
            }

            private void Record(long tick)
            {
                var s = Capture(tick);
                Sample prev = _raw.Count > 0 ? _raw[_raw.Count - 1] : null;
                _raw.Add(s);

                var o = JsonValue.NewObject();
                o.Set("index", _samples.Count);
                o.Set("tick", tick);
                o.Set("storageCount", s.StorageCount);
                o.Set("storageInc", s.StorageInc);
                o.Set("stationCount", s.StationCount);
                o.Set("stationInc", s.StationInc);
                o.Set("assemblerServed", s.AssemblerServed);
                o.Set("assemblerProduced", s.AssemblerProduced);
                o.Set("assemblerTime", s.AssemblerTime);
                o.Set("powerKw", s.PowerKw);

                var d = JsonValue.NewObject();
                d.Set("storageCount", prev == null ? 0.0 : s.StorageCount - prev.StorageCount);
                d.Set("storageInc", prev == null ? 0.0 : s.StorageInc - prev.StorageInc);
                d.Set("stationCount", prev == null ? 0.0 : s.StationCount - prev.StationCount);
                d.Set("stationInc", prev == null ? 0.0 : s.StationInc - prev.StationInc);
                d.Set("assemblerServed", prev == null ? 0.0 : s.AssemblerServed - prev.AssemblerServed);
                d.Set("assemblerProduced", prev == null ? 0.0 : s.AssemblerProduced - prev.AssemblerProduced);
                d.Set("assemblerTime", prev == null ? 0.0 : s.AssemblerTime - prev.AssemblerTime);
                d.Set("powerKw", prev == null ? 0.0 : s.PowerKw - prev.PowerKw);
                o.Set("delta", d);
                _samples.Add(o);
            }

            private Sample Capture(long tick)
            {
                var s = new Sample { Tick = tick };
                try
                {
                    var factory = _planet != null ? _planet.factory : null;
                    if (factory == null || factory.entityPool == null || _entityId >= factory.entityPool.Length) return s;
                    var e = factory.entityPool[_entityId];
                    if (e.id != _entityId || e.protoId <= 0) return s;

                    if (e.storageId > 0 && factory.factoryStorage != null && factory.factoryStorage.storagePool != null
                        && e.storageId < factory.factoryStorage.storagePool.Length)
                    {
                        var st = factory.factoryStorage.storagePool[e.storageId];
                        if (st != null && st.grids != null)
                        {
                            for (var i = 0; i < st.grids.Length; i++)
                            {
                                if (st.grids[i].itemId > 0)
                                {
                                    s.StorageCount += st.grids[i].count;
                                    s.StorageInc += st.grids[i].inc;
                                }
                            }
                        }
                    }

                    if (e.stationId > 0 && factory.transport != null && factory.transport.stationPool != null
                        && e.stationId < factory.transport.stationPool.Length)
                    {
                        var station = factory.transport.stationPool[e.stationId];
                        if (station != null && station.storage != null)
                        {
                            for (var i = 0; i < station.storage.Length; i++)
                            {
                                if (station.storage[i].itemId > 0)
                                {
                                    s.StationCount += station.storage[i].count;
                                    s.StationInc += station.storage[i].inc;
                                }
                            }
                        }
                    }

                    if (e.assemblerId > 0 && factory.factorySystem != null && factory.factorySystem.assemblerPool != null
                        && e.assemblerId < factory.factorySystem.assemblerPool.Length)
                    {
                        var a = factory.factorySystem.assemblerPool[e.assemblerId];
                        s.AssemblerTime = a.time;
                        if (a.served != null) for (var i = 0; i < a.served.Length; i++) s.AssemblerServed += a.served[i];
                        if (a.produced != null) for (var i = 0; i < a.produced.Length; i++) s.AssemblerProduced += a.produced[i];
                    }

                    if (factory.powerSystem != null)
                    {
                        if (e.powerConId > 0 && factory.powerSystem.consumerPool != null
                            && e.powerConId < factory.powerSystem.consumerPool.Length)
                        {
                            s.PowerKw = GameToolFormat.Kw(factory.powerSystem.consumerPool[e.powerConId].workEnergyPerTick);
                        }
                        else if (e.powerGenId > 0 && factory.powerSystem.genPool != null
                                 && e.powerGenId < factory.powerSystem.genPool.Length)
                        {
                            s.PowerKw = GameToolFormat.Kw(factory.powerSystem.genPool[e.powerGenId].genEnergyPerTick);
                        }
                    }
                }
                catch (Exception)
                {
                    // Keep the sample with whatever was captured; a watch must not kill the tool.
                }
                return s;
            }

            public bool Step(int budgetMs)
            {
                if (_done) return true;
                var now = GameMain.gameTick;
                if (now != _lastTick)
                {
                    _lastTick = now;
                    _lastProgressMs = ModToolCommon.NowMs();
                }
                if (now >= _nextTick)
                {
                    Record(now);
                    _nextTick = now + _interval;
                    if (_raw.Count >= _ticks)
                    {
                        _done = true;
                        return true;
                    }
                }
                if (ModToolCommon.NowMs() - _lastProgressMs > 5000)
                {
                    _reason = GameMain.isPaused ? "paused" : "no_tick_progress";
                    _done = true;
                    return true;
                }
                return false;
            }

            public GameToolJobResult Finish()
            {
                var factory = _planet != null ? _planet.factory : null;
                var e = factory != null && factory.entityPool != null && _entityId < factory.entityPool.Length
                    ? factory.entityPool[_entityId]
                    : default(EntityData);

                var root = JsonValue.NewObject();
                root.Set("planetId", _planet != null ? _planet.id : 0);
                root.Set("entityId", _entityId);
                root.Set("protoId", e.protoId);
                root.Set("protoName", e.protoId > 0 ? EntityToolUtil.ProtoName(e.protoId) : "");
                root.Set("category", e.protoId > 0 ? EntityToolUtil.Category(e) : "");
                root.Set("ticksRequested", _ticks);
                root.Set("interval", _interval);
                root.Set("samplesTaken", _samples.Count);
                var completed = _reason == null && _samples.Count >= _ticks;
                root.Set("completed", completed);
                if (_reason != null) root.Set("reason", _reason);
                root.Set("startTick", _raw.Count > 0 ? _raw[0].Tick : 0L);
                var endTick = _raw.Count > 0 ? _raw[_raw.Count - 1].Tick : 0L;
                root.Set("endTick", endTick);

                var arr = JsonValue.NewArray();
                foreach (var s in _samples) arr.Add(s);
                root.Set("samples", arr);
                root.Set("display", "采样 " + _samples.Count.ToString(CultureInfo.InvariantCulture) + "/" + _ticks.ToString(CultureInfo.InvariantCulture)
                                   + " 帧（tick " + (_raw.Count > 0 ? _raw[0].Tick : 0L).ToString(CultureInfo.InvariantCulture)
                                   + "→" + endTick.ToString(CultureInfo.InvariantCulture) + "）"
                                   + (completed ? "" : "，未完成：" + _reason));
                return new GameToolJobResult { Data = root, Truncated = !completed };
            }
        }
    }

    // ------------------------------------------------------------------ game_step_ticks (L1)

    internal sealed class StepTicksTool : IGameToolHandler
    {
        private readonly string _name;

        public StepTicksTool(string name = "game_step_ticks")
        {
            _name = string.IsNullOrEmpty(name) ? "game_step_ticks" : name;
        }

        public string Name => _name;
        public int TimeoutMs => 60000;

        public IGameToolJob Start(JsonValue args)
        {
            if (GameMain.data == null) throw new ArgumentException("游戏尚未加载存档");
            var count = args["count"].AsInt(1);
            if (count < 1 || count > 60)
                throw new ArgumentException("count 必须在 1..60 之间");
            if (!GameMain.isPaused)
                throw new ArgumentException("step_ticks 只能在暂停态调用：先 set_pause {paused:true} 进入暂停");

            return new StepTicksJob(count);
        }

        private sealed class StepTicksJob : IGameToolJob, IGameToolAbortable
        {
            private readonly int _count;
            private readonly long _startTick;
            private readonly long _startedAtMs;
            private long _lastTick;
            private long _lastProgressMs;
            private long _endTick;
            private string _reason;
            private bool _ended;

            public StepTicksJob(int count)
            {
                _count = count;
                _startTick = GameMain.gameTick;
                _lastTick = _startTick;
                _endTick = _startTick;
                _startedAtMs = ModToolCommon.NowMs();
                _lastProgressMs = _startedAtMs;
                // The write gate is enforced by the router before Begin(); here we only release
                // the pause for the duration of this job and always re-pause in Stop()/Abort().
                GameMain.Resume();
            }

            private void Stop()
            {
                if (_ended) return;
                _ended = true;
                try
                {
                    GameMain.Pause();
                    _endTick = GameMain.gameTick;
                }
                catch (Exception)
                {
                    _endTick = _lastTick;
                }
            }

            public void Abort(string reason)
            {
                Stop();
                _reason = "aborted:" + reason;
            }

            public bool Step(int budgetMs)
            {
                if (_ended)
                {
                    if (_reason == null) _reason = "aborted";
                    return true;
                }
                var nowTick = GameMain.gameTick;
                if (nowTick != _lastTick)
                {
                    _lastTick = nowTick;
                    _lastProgressMs = ModToolCommon.NowMs();
                }
                if (nowTick - _startTick >= _count)
                {
                    Stop();
                    return true;
                }
                if (ModToolCommon.NowMs() - _lastProgressMs > 5000)
                {
                    _reason = GameMain.isPaused ? "paused_externally" : "no_tick_progress";
                    Stop();
                    return true;
                }
                if (ModToolCommon.NowMs() - _startedAtMs > 50000)
                {
                    _reason = "job_timeout";
                    Stop();
                    return true;
                }
                return false;
            }

            public GameToolJobResult Finish()
            {
                var advanced = _endTick - _startTick;
                var root = JsonValue.NewObject();
                root.Set("requestedCount", _count);
                root.Set("startTick", _startTick);
                root.Set("endTick", _endTick);
                root.Set("advancedTicks", advanced);
                root.Set("pausedAfter", GameMain.isPaused);
                root.Set("elapsedMs", ModToolCommon.NowMs() - _startedAtMs);
                var completed = _reason == null && advanced >= _count;
                root.Set("completed", completed);
                if (_reason != null) root.Set("reason", _reason);
                root.Set("display", "暂停态精准推进 " + advanced.ToString(CultureInfo.InvariantCulture) + "/" + _count.ToString(CultureInfo.InvariantCulture)
                                   + " 逻辑帧，已自动恢复暂停" + (completed ? "" : "（未完成：" + _reason + "）"));
                return new GameToolJobResult { Data = root, Truncated = !completed };
            }
        }
    }

    /// <summary>Registers the MOD-specific dispatcher tools. Called once from BridgePlugin.Awake.</summary>
    internal static class DspToolRuntime
    {
        public static void RegisterAll(GameToolDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterTool(new InspectBeltRawTool());
            dispatcher.RegisterTool(new WatchEntityTool());
            // Canonical name + legacy alias share the same handler (both L1 via DspToolCatalog).
            dispatcher.RegisterTool(new StepTicksTool("game_step_ticks"));
            dispatcher.RegisterTool(new StepTicksTool("step_ticks"));
            // Background control & save/load tools (Phase 1).
            dispatcher.RegisterTool(new SetWindowModeTool());
            dispatcher.RegisterTool(new ListSavesTool());
            dispatcher.RegisterTool(new LoadSaveTool());
            dispatcher.RegisterTool(new SaveGameTool());
            // Off-screen capture & generic UGUI automation tools (Phase 2).
            dispatcher.RegisterTool(new CaptureViewTool());
            dispatcher.RegisterTool(new UiInspectTool());
            dispatcher.RegisterTool(new UiActionTool());
            // Structured factory / panel / research write tools (Phase 3).
            dispatcher.RegisterTool(new OpenPanelTool());
            dispatcher.RegisterTool(new SetInspectTool());
            dispatcher.RegisterTool(new SetRecipeTool());
            dispatcher.RegisterTool(new SetStorageFilterTool());
            dispatcher.RegisterTool(new SetStationSlotTool());
            dispatcher.RegisterTool(new SetResearchTool());
            dispatcher.RegisterTool(new StorageTransferTool());
        }
    }
}
