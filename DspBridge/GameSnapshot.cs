using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace DspBridge
{
    /// <summary>Per-factory summary cached in the snapshot so read ops never need a main-thread hop.</summary>
    internal sealed class FactoryPowerInfo
    {
        public int Index = -1;
        public int PlanetId = -1;
        public string PlanetName = "";
        public bool Loaded;
        public int EntityCount;
        public int VeinCount;
        public int PrebuildCount;
        public int CraftCount;
        public int EnemyCount;
        public string PowerJson;
    }

    /// <summary>Immutable view published together with the JSON string. Readers only touch arrays built on the main thread.</summary>
    internal sealed class SnapshotView
    {
        public static readonly SnapshotView Empty = new SnapshotView
        {
            Factories = new FactoryPowerInfo[0],
            FactoryTotal = 0,
            LocalFactoryIndex = -1,
            Tick = -1,
            GameLoaded = false
        };

        public FactoryPowerInfo[] Factories;
        public int FactoryTotal;
        public int FactoryCount;
        public int LocalFactoryIndex = -1;
        public long Tick = -1;
        public bool GameLoaded;
        public string StateJson = "{}";
    }

    internal sealed class CatalogItem
    {
        public int Id;
        public string LowerName;
        public string Json;
    }

    /// <summary>
    /// Builds the read-only game snapshots.
    ///
    /// THREADING: everything in this class touches the Unity API and therefore may only
    /// be called from the Unity main thread (BepInEx source: "Most of Unity API can not
    /// be accessed while running on another thread!"). The HTTP thread only ever reads
    /// the already-built <see cref="SnapshotJson"/>/<see cref="View"/> or the immutable
    /// catalogue array (<see cref="QueryItems"/>).
    ///
    /// PERFORMANCE (doc 8.2): the hot path is strongly typed (direct field/property reads,
    /// no reflection/boxing). If a game patch removes a member a MissingMemberException is
    /// thrown and we fall back to the version-tolerant reflective builder for the rest of the
    /// process lifetime, so a rename degrades payload detail instead of crashing Update.
    /// </summary>
    internal static class GameSnapshot
    {
        public const int SchemaVersion = 1;

        /// <summary>Refresh cadence in frames (~0.5 s at 60 fps).</summary>
        public const int RefreshEveryFrames = 30;

        /// <summary>Snapshots are only rebuilt while HTTP traffic happened within this window (doc 8.2).</summary>
        public const int ActivityWindowMs = 30000;

        private static readonly int Pid = System.Diagnostics.Process.GetCurrentProcess().Id;

        private static volatile string _snapshot = "{}";
        private static volatile SnapshotView _view = SnapshotView.Empty;
        private static long _snapshotTick = -1;
        private static volatile string _unityVersion;
        private static volatile bool _typedDisabled;
        private static string _typedDisabledReason;

        private static volatile string _catalogJson;
        private static volatile CatalogItem[] _catalogItems;
        private static readonly object CatalogGate = new object();

        public static string SnapshotJson => _snapshot;
        public static SnapshotView View => _view;
        public static long SnapshotTick => System.Threading.Volatile.Read(ref _snapshotTick);
        public static bool UsingReflectiveFallback => _typedDisabled;

        /// <summary>Must be captured on the main thread; HealthJson is built on the HTTP thread.</summary>
        public static void CaptureUnityVersion()
        {
            try
            {
                var v = Application.unityVersion;
                if (!string.IsNullOrEmpty(v)) _unityVersion = v;
            }
            catch (Exception) { }
        }

        public static string UnityVersion => _unityVersion ?? "unknown";

        public static void NoteTypedFailure(Exception ex)
        {
            if (_typedDisabled) return;
            _typedDisabled = true;
            _typedDisabledReason = ex.GetType().Name + ": " + ex.Message;
            BridgePlugin.Log?.LogWarning("[DspBridge] 强类型快照读取失败，已降级为反射快照（功能保留但字段可能变少）：" + _typedDisabledReason);
        }

        // ------------------------------------------------------------------ health

        /// <summary>
        /// Liveness probe. Built purely from cached values so it is safe on the HTTP thread
        /// even mid-load (never touches GameMain/Unity API off the main thread).
        /// </summary>
        public static string HealthJson()
        {
            var view = _view;
            return new JsonObject()
                .Add("status", "ok")
                .Add("pid", Pid)
                .Add("schemaVersion", SchemaVersion)
                .Add("gameLoaded", view.GameLoaded)
                .Add("snapshotTick", view.Tick)
                .Add("unityVersion", UnityVersion)
                .Add("typedReader", !_typedDisabled)
                .Add("timeUtc", DateTime.UtcNow.ToString("o"))
                .ToString();
        }

        // ------------------------------------------------------------------- state

        public static string BuildStateJson()
        {
            if (!_typedDisabled)
            {
                try
                {
                    return BuildStateJsonTyped();
                }
                catch (Exception ex)
                {
                    NoteTypedFailure(ex);
                }
            }

            try
            {
                return BuildStateJsonReflective();
            }
            catch (Exception ex)
            {
                return new JsonObject()
                    .Add("schemaVersion", SchemaVersion)
                    .Add("gameLoaded", false)
                    .Add("error", "snapshot_failed")
                    .Add("detail", ex.GetType().Name + ": " + ex.Message)
                    .ToString();
            }
        }

        private sealed class PowerStats
        {
            public bool Available;
            public string Reason;
            public int Networks;
            public long Supply, Demand, Served, Accumulated, Charging, Discharging;
            public int GeneratorCount, ConsumerCount, NodeCount;
            public double SatisfactionRatio, LoadRatio;

            public long Deficit => Math.Max(0, Demand - Served);

            public string ToJson()
            {
                if (!Available)
                    return new JsonObject().Add("available", false).Add("reason", Reason ?? "powerSystem null (planet not loaded)").ToString();

                return new JsonObject()
                    .Add("available", true)
                    .Add("networks", Networks)
                    .Add("supply", Supply)
                    .Add("demand", Demand)
                    .Add("served", Served)
                    // D-B2: satisfaction is served/demand; load is served/installed supply.
                    .Add("satisfactionRatio", SatisfactionRatio)
                    .Add("loadRatio", LoadRatio)
                    .Add("deficit", Deficit)
                    .Add("accumulated", Accumulated)
                    .Add("charging", Charging)
                    .Add("discharging", Discharging)
                    .Add("generatorCount", GeneratorCount)
                    .Add("consumerCount", ConsumerCount)
                    .Add("nodeCount", NodeCount)
                    .ToString();
            }
        }

        private static PowerStats BuildPowerStats(PlanetFactory factory)
        {
            var stats = new PowerStats();
            if (factory == null)
            {
                stats.Reason = "factory null";
                return stats;
            }

            var ps = factory.powerSystem;
            if (ps == null)
            {
                stats.Reason = "powerSystem null (planet not loaded)";
                return stats;
            }

            stats.Available = true;

            var netPool = ps.netPool;
            var netCursor = ps.netCursor;
            if (netPool != null)
            {
                var limit = Math.Min(netCursor, netPool.Length);
                for (var i = 1; i < limit; i++)
                {
                    var net = netPool[i];
                    if (net == null) continue;
                    stats.Networks++;
                    stats.Supply += net.energyCapacity;
                    stats.Served += net.energyServed;
                    stats.Demand += net.energyRequired;
                    stats.Accumulated += net.energyAccumulated;
                    stats.Charging += net.energyCharge;
                    stats.Discharging += net.energyDischarge;
                }
            }

            // D-B2 (second half): served/demand, not served/supply.
            stats.SatisfactionRatio = stats.Demand > 0 ? Math.Round((double)stats.Served / stats.Demand, 4) : 1.0;
            stats.LoadRatio = stats.Supply > 0 ? Math.Round((double)stats.Served / stats.Supply, 4) : 0.0;

            // D-B6: cursors over-count recycled slots; count live slots (id > 0) instead.
            stats.GeneratorCount = CountLiveGenerators(ps.genPool, ps.genCursor);
            stats.ConsumerCount = CountLiveConsumers(ps.consumerPool, ps.consumerCursor);
            stats.NodeCount = CountLiveNodes(ps.nodePool, ps.nodeCursor);
            return stats;
        }

        private static int CountLiveGenerators(PowerGeneratorComponent[] pool, int cursor)
        {
            if (pool == null) return 0;
            var n = 0;
            var limit = Math.Min(Math.Max(cursor, 0), pool.Length);
            for (var i = 1; i < limit; i++)
            {
                var c = pool[i];
                if (c.id > 0) n++;
            }
            return n;
        }

        private static int CountLiveConsumers(PowerConsumerComponent[] pool, int cursor)
        {
            if (pool == null) return 0;
            var n = 0;
            var limit = Math.Min(Math.Max(cursor, 0), pool.Length);
            for (var i = 1; i < limit; i++)
            {
                var c = pool[i];
                if (c.id > 0) n++;
            }
            return n;
        }

        private static int CountLiveNodes(PowerNodeComponent[] pool, int cursor)
        {
            if (pool == null) return 0;
            var n = 0;
            var limit = Math.Min(Math.Max(cursor, 0), pool.Length);
            for (var i = 1; i < limit; i++)
            {
                var c = pool[i];
                if (c.id > 0) n++;
            }
            return n;
        }

        private static FactoryPowerInfo InspectFactory(PlanetFactory factory, int index, int localIndex)
        {
            var info = new FactoryPowerInfo { Index = index };
            if (factory == null)
            {
                info.PowerJson = new JsonObject().Add("available", false).Add("reason", "factory not loaded").ToString();
                return info;
            }

            var planet = factory.planet;
            info.PlanetId = factory.planetId;
            info.PlanetName = planet != null ? (planet.name ?? "") : "";
            info.Loaded = factory.powerSystem != null;
            info.EntityCount = factory.entityCount;
            info.VeinCount = factory.veinCount;
            info.PrebuildCount = factory.prebuildCount;
            info.CraftCount = factory.craftCount;
            info.EnemyCount = factory.enemyCount;
            info.PowerJson = BuildPowerStats(factory).ToJson();
            return info;
        }

        private static bool IsMenuDemoTyped()
        {
            try { return GameMain.instance != null && GameMain.instance.isMenuDemo; }
            catch (Exception) { return false; }
        }

        private static string BuildStateJsonTyped()
        {
            var root = new JsonObject()
                .Add("schemaVersion", SchemaVersion)
                .Add("pid", Pid)
                .Add("generatedAt", DateTime.UtcNow.ToString("o"));

            var data = GameMain.data;
            var tick = GameMain.gameTick;
            root.Add("gameLoaded", data != null && !IsMenuDemoTyped());
            root.Add("gameTick", tick);
            root.Add("paused", GameMain.isPaused);
            root.Add("tickPerSec", (long)GameMain.tickPerSecI);
            root.Add("unityVersion", UnityVersion);

            if (data == null)
            {
                var emptyJson = root.Add("reason", "GameMain.data is null (main menu / still loading)").ToString();
                CommitSnapshot(emptyJson, new SnapshotView
                {
                    Factories = new FactoryPowerInfo[0],
                    FactoryTotal = 0,
                    LocalFactoryIndex = -1,
                    Tick = tick,
                    GameLoaded = false
                });
                return emptyJson;
            }

            var localPlanet = GameMain.localPlanet ?? data.localPlanet;
            var factories = data.factories ?? new PlanetFactory[0];
            var factoryCount = data.factoryCount;
            var localIndex = localPlanet != null ? localPlanet.factoryIndex : -1;

            root.Add("factoryCount", factoryCount);

            // ---- per-factory summaries (also power cached for get_power / list_planets) ----
            var infos = new FactoryPowerInfo[factories.Length];
            for (var i = 0; i < factories.Length; i++)
                infos[i] = InspectFactory(factories[i], i, localIndex);

            if (localPlanet != null)
                root.Raw("localPlanet", PlanetSummaryTyped(localPlanet, infos));
            else
                root.Raw("localPlanet", "null");

            root.Raw("power", PowerRollupTyped(infos, factoryCount));
            root.Raw("research", ResearchSummaryTyped(data.history));
            root.Raw("catalog", EnsureCatalog() ?? "null");
            root.Add("snapshotTick", tick);
            AppendUnresolved(root);

            var json = root.ToString();
            var view = new SnapshotView
            {
                Factories = infos,
                FactoryTotal = factories.Length,
                FactoryCount = factoryCount,
                LocalFactoryIndex = localIndex,
                Tick = tick,
                GameLoaded = !IsMenuDemoTyped()
            };
            CommitSnapshot(json, view);
            return json;
        }

        private static void CommitSnapshot(string json, SnapshotView view)
        {
            if (string.IsNullOrEmpty(json)) return;
            view.StateJson = json;
            _view = view;
            _snapshot = json;
        }

        private static string PlanetSummaryTyped(PlanetData planet, FactoryPowerInfo[] infos)
        {
            var o = new JsonObject()
                .Add("id", planet.id)
                .Add("index", planet.index)
                .Add("name", Sanitize(planet.name))
                .Add("radius", Math.Round((double)planet.radius, 3))
                .Add("factoryIndex", planet.factoryIndex);

            var star = planet.star;
            if (star != null)
            {
                o.Raw("star", new JsonObject()
                    .Add("index", star.index)
                    .Add("name", Sanitize(star.name))
                    .Add("type", star.type.ToString())
                    .ToString());
            }

            var fi = planet.factoryIndex;
            if (fi >= 0 && infos != null && fi < infos.Length)
            {
                var info = infos[fi];
                o.Raw("factory", new JsonObject()
                    .Add("index", fi)
                    .Add("entityCount", info.EntityCount)
                    .Add("prebuildCount", info.PrebuildCount)
                    .Add("craftCount", info.CraftCount)
                    .Add("veinCount", info.VeinCount)
                    .Add("enemyCount", info.EnemyCount)
                    .ToString());
                o.Raw("power", info.PowerJson ?? "{\"available\":false}");
            }
            return o.ToString();
        }

        private static string PowerRollupTyped(FactoryPowerInfo[] infos, int factoryCount)
        {
            long supply = 0, served = 0, required = 0;
            var loaded = 0;
            var limit = Math.Min(Math.Max(factoryCount, 0), infos.Length);
            var factories = GameMain.data != null ? GameMain.data.factories : null;
            if (factories != null)
            {
                var n = Math.Min(limit, factories.Length);
                for (var i = 0; i < n; i++)
                {
                    var f = factories[i];
                    if (f == null || f.powerSystem == null) continue;
                    loaded++;
                    var ps = f.powerSystem;
                    var netPool = ps.netPool;
                    if (netPool == null) continue;
                    var cursor = Math.Min(ps.netCursor, netPool.Length);
                    for (var j = 1; j < cursor; j++)
                    {
                        var net = netPool[j];
                        if (net == null) continue;
                        supply += net.energyCapacity;
                        served += net.energyServed;
                        required += net.energyRequired;
                    }
                }
            }

            return new JsonObject()
                .Add("available", true)
                .Add("loadedFactories", loaded)
                .Add("supply", supply)
                .Add("demand", required)
                .Add("served", served)
                .Add("satisfactionRatio", required > 0 ? Math.Round((double)served / required, 4) : 1.0)
                .Add("loadRatio", supply > 0 ? Math.Round((double)served / supply, 4) : 0.0)
                .Add("deficit", Math.Max(0, required - served))
                .ToString();
        }

        private static string ResearchSummaryTyped(GameHistoryData history)
        {
            if (history == null) return "null";
            try
            {
                long unlocked = 0, total = 0, hashUploaded = 0, hashNeeded = 0;
                var techStates = history.techStates;
                if (techStates != null)
                {
                    foreach (var kv in techStates)
                    {
                        total++;
                        var st = kv.Value;
                        if (st.unlocked) unlocked++;
                        hashUploaded += st.hashUploaded;
                        hashNeeded += st.hashNeeded;
                    }
                }

                return new JsonObject()
                    .Add("techTotal", total)
                    .Add("techUnlocked", unlocked)
                    .Add("hashUploaded", hashUploaded)
                    .Add("hashNeeded", hashNeeded)
                    .Add("recipesUnlocked", history.recipeUnlocked != null ? history.recipeUnlocked.Count : 0)
                    .Add("universeMatrixPointUploaded", history.universeMatrixPointUploaded)
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).ToString();
            }
        }

        private static void AppendUnresolved(JsonObject root)
        {
            var missing = Reflect.MissingMembers;
            if (missing == null || missing.Length == 0) return;
            var sb = new StringBuilder();
            var n = 0;
            foreach (var m in missing)
            {
                if (n > 0) sb.Append(',');
                sb.Append(Json.Str(m));
                if (++n >= 20) break;
            }
            if (n > 0) root.Raw("unresolvedMembers", "[" + sb + "]");
        }

        // ------------------------------------------------------------------ catalogue

        /// <summary>
        /// Builds (once) the LDB size summary + item catalogue array. MAIN THREAD ONLY.
        /// Returns null while the game data is not loaded yet (failures are not cached).
        /// </summary>
        public static string EnsureCatalog()
        {
            var cached = _catalogJson;
            if (!string.IsNullOrEmpty(cached)) return cached;

            lock (CatalogGate)
            {
                if (!string.IsNullOrEmpty(_catalogJson)) return _catalogJson;

                ItemProtoSet items;
                try { items = LDB.items; }
                catch (Exception) { return null; }
                if (items == null || items.dataArray == null) return null;

                int countItems = items.dataArray.Length;
                int countRecipes = -1, countTechs = -1, countModels = -1;
                try { var s = LDB.recipes; if (s != null && s.dataArray != null) countRecipes = s.dataArray.Length; } catch (Exception) { }
                try { var s = LDB.techs; if (s != null && s.dataArray != null) countTechs = s.dataArray.Length; } catch (Exception) { }
                try { var s = LDB.models; if (s != null && s.dataArray != null) countModels = s.dataArray.Length; } catch (Exception) { }

                var list = new List<CatalogItem>(countItems);
                foreach (var proto in items.dataArray)
                {
                    if (proto == null) continue;
                    var name = Sanitize(proto.Name) ?? "";
                    list.Add(new CatalogItem
                    {
                        Id = proto.ID,
                        LowerName = name.ToLowerInvariant(),
                        Json = new JsonObject()
                            .Add("id", proto.ID)
                            .Add("name", name)
                            .Add("sid", Sanitize(proto.SID))
                            .Add("stackSize", proto.StackSize)
                            .Add("type", proto.Type.ToString())
                            .Add("isFluid", proto.IsFluid)
                            .Add("isEntity", proto.IsEntity)
                            .Add("canBuild", proto.CanBuild)
                            .Add("gridIndex", proto.GridIndex)
                            .ToString()
                    });
                }

                // D-B3: deterministic ascending ID order independent of sparse-array layout.
                list.Sort((a, b) => a.Id.CompareTo(b.Id));

                _catalogItems = list.ToArray();
                _catalogJson = new JsonObject()
                    .Add("items", countItems)
                    .Add("recipes", countRecipes)
                    .Add("techs", countTechs)
                    .Add("models", countModels)
                    .ToString();
                return _catalogJson;
            }
        }

        /// <summary>Cached catalogue summary for the read-only HTTP path. Safe off the main thread.</summary>
        public static string CatalogSummary() => _catalogJson ?? "null";

        /// <summary>
        /// D-B3: scan the whole catalogue from index 0, filter by ID lower bound + name,
        /// sort by ID and paginate with nextFromId. Safe off the main thread (immutable array).
        /// </summary>
        public static string QueryItems(int fromId, int limit, string nameContains)
        {
            try
            {
                var items = _catalogItems;
                if (items == null)
                    return new JsonObject()
                        .Add("error", "catalog_not_ready")
                        .Add("hint", "游戏尚未加载完成，或目录缓存尚未建立；稍后重试")
                        .ToString();

                if (limit <= 0) limit = 25;
                if (limit > 500) limit = 500;
                if (fromId < 0) fromId = 0;
                var filter = string.IsNullOrEmpty(nameContains) ? null : nameContains.ToLowerInvariant();

                var sb = new StringBuilder();
                var returned = 0;
                var totalMatched = 0;
                var scanned = 0;
                var nextFromId = -1;

                foreach (var it in items)
                {
                    scanned++;
                    if (it.Id < fromId) continue;
                    if (filter != null && it.LowerName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    totalMatched++;
                    if (returned < limit)
                    {
                        if (returned > 0) sb.Append(',');
                        sb.Append(it.Json);
                        returned++;
                    }
                    else if (nextFromId < 0)
                    {
                        nextFromId = it.Id;
                    }
                }

                return new JsonObject()
                    .Add("schemaVersion", SchemaVersion)
                    .Add("scannedFrom", 0)
                    .Add("requestedFromId", fromId)
                    .Add("scanned", scanned)
                    .Add("totalMatched", totalMatched)
                    .Add("returned", returned)
                    .Add("truncated", nextFromId >= 0)
                    .Add("nextFromId", nextFromId)
                    .Raw("items", "[" + sb + "]")
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).Add("detail", ex.Message).ToString();
            }
        }

        // ---------------------------------------------------- read ops from the snapshot view

        private static string FactoryNotFound(int factoryIndex, int factoryTotal)
        {
            return new JsonObject()
                .Add("error", "bad_factory_index")
                .Add("factoryIndex", factoryIndex)
                .Add("factoryCount", factoryTotal)
                .ToString();
        }

        /// <summary>D-B4: get_power served from the cached per-factory snapshot (no main-thread hop).</summary>
        public static string LocalPowerJson(int factoryIndex)
        {
            var view = _view;
            if (factoryIndex < 0) factoryIndex = view.LocalFactoryIndex;
            if (factoryIndex < 0)
                return new JsonObject().Add("error", "no_local_planet")
                    .Add("hint", "pass factoryIndex explicitly (see list_planets)").ToString();

            if (factoryIndex >= view.FactoryTotal || factoryIndex >= view.Factories.Length)
                return FactoryNotFound(factoryIndex, view.FactoryTotal);

            var info = view.Factories[factoryIndex];
            if (info == null || info.PlanetId < 0)
                return new JsonObject()
                    .Add("error", "factory_not_loaded")
                    .Add("factoryIndex", factoryIndex)
                    .Add("hint", "that planet is not currently instantiated").ToString();

            var o = new JsonObject()
                .Add("schemaVersion", SchemaVersion)
                .Add("factoryIndex", factoryIndex)
                .Add("planetId", info.PlanetId)
                .Add("planetName", Sanitize(info.PlanetName))
                .Add("gameTick", view.Tick);
            o.Raw("power", info.PowerJson ?? "{\"available\":false}");
            o.Add("fromSnapshot", true);
            return o.ToString();
        }

        public static string PlanetPowerJson(string planetId, int planetIndex)
        {
            var index = ResolveFactoryIndex(planetId, planetIndex);
            if (index < 0)
                return new JsonObject()
                    .Add("error", "planet_not_found")
                    .Add("hint", "use list_planets to see the loaded planetIds, or omit planetId for the local planet")
                    .ToString();
            return LocalPowerJson(index);
        }

        private static int ResolveFactoryIndex(string planetId, int planetIndex)
        {
            var view = _view;
            if (view.Factories == null) return -1;

            if (!string.IsNullOrEmpty(planetId))
            {
                int targetId;
                var digits = planetId.Replace("-", "").Replace("_", "").Trim();
                if (int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out targetId))
                {
                    for (var i = 0; i < view.Factories.Length; i++)
                    {
                        var info = view.Factories[i];
                        if (info != null && info.PlanetId == targetId) return i;
                    }
                }
                else
                {
                    for (var i = 0; i < view.Factories.Length; i++)
                    {
                        var info = view.Factories[i];
                        if (info != null && string.Equals(info.PlanetName, planetId, StringComparison.OrdinalIgnoreCase)) return i;
                    }
                }
                return -1;
            }

            if (planetIndex >= 0) return planetIndex >= view.Factories.Length ? -1 : planetIndex;
            return view.LocalFactoryIndex;
        }

        public static string ListPlanetsJson(string nameContains, int limit)
        {
            var view = _view;
            if (view.Factories == null)
                return new JsonObject().Add("error", "game_not_loaded").ToString();

            if (limit <= 0) limit = 50;
            if (limit > 200) limit = 200;

            var entries = new StringBuilder();
            var returned = 0;
            var matched = 0;
            var n = Math.Min(view.FactoryCount > 0 ? view.FactoryCount : view.Factories.Length, view.Factories.Length);

            for (var i = 0; i < n; i++)
            {
                var info = view.Factories[i];
                if (info == null || info.PlanetId < 0) continue;

                var name = info.PlanetName;
                if (!string.IsNullOrEmpty(nameContains)
                    && (name == null || name.IndexOf(nameContains, StringComparison.OrdinalIgnoreCase) < 0))
                    continue;

                matched++;
                if (returned >= limit) continue;

                var entry = new JsonObject()
                    .Add("factoryIndex", i)
                    .Add("planetId", info.PlanetId)
                    .Add("planetName", Sanitize(name))
                    .Add("isLocal", i == view.LocalFactoryIndex)
                    .Add("loaded", info.Loaded)
                    .Add("entityCount", info.EntityCount)
                    .Add("veinCount", info.VeinCount);
                if (info.PowerJson != null) entry.Raw("power", info.PowerJson);

                if (returned > 0) entries.Append(',');
                entries.Append(entry.ToString());
                returned++;
            }

            return new JsonObject()
                .Add("schemaVersion", SchemaVersion)
                .Add("factoryCount", view.FactoryCount)
                .Add("matched", matched)
                .Add("returned", returned)
                .Add("truncated", matched > returned)
                .Raw("planets", "[" + entries + "]")
                .ToString();
        }

        // ------------------------------------------------------------ reflective fallback

        // Cached type handles for the reflective fallback path only.
        private static readonly Type TGameMain = FindType("GameMain");
        private static readonly Type TGameData = FindType("GameData");
        private static readonly Type TGameHistoryData = FindType("GameHistoryData");
        private static readonly Type TPlanetFactory = FindType("PlanetFactory");
        private static readonly Type TPowerSystem = FindType("PowerSystem");
        private static readonly Type TPlanetData = FindType("PlanetData");
        private static readonly Type TLDB = FindType("LDB");

        private static Type FindType(string name)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var t = asm.GetType(name, false);
                    if (t != null) return t;
                }
            }
            catch (Exception) { }
            return null;
        }

        private static string BuildStateJsonReflective()
        {
            var root = new JsonObject()
                .Add("schemaVersion", SchemaVersion)
                .Add("pid", Pid)
                .Add("generatedAt", DateTime.UtcNow.ToString("o"));

            if (TGameMain == null)
            {
                CommitSnapshot(root.Add("gameLoaded", false)
                    .Add("reason", "GameMain type not found; Assembly-CSharp layout changed").ToString(), SnapshotView.Empty);
                return _snapshot;
            }

            var loaded = Reflect.GetStaticLong(TGameMain, "isMenuDemo") == 0 && Reflect.GetStatic(TGameMain, "data") != null;
            root.Add("gameLoaded", loaded);
            var tick = Reflect.GetStaticLong(TGameMain, "gameTick");
            root.Add("gameTick", tick);
            root.Add("paused", Reflect.GetStaticLong(TGameMain, "isPaused") != 0);
            root.Add("tickPerSec", Reflect.ToLong(Reflect.GetStatic(TGameMain, "tickPerSecI"), 60));
            root.Add("unityVersion", UnityVersion);

            var data = Reflect.GetStatic(TGameMain, "data");
            if (data == null)
            {
                CommitSnapshot(root.Add("reason", "GameMain.data is null (main menu / still loading)").ToString(), SnapshotView.Empty);
                return _snapshot;
            }

            var localPlanet = Reflect.GetStatic(TGameMain, "localPlanet") ?? Reflect.Get(data, "localPlanet");
            var factories = Reflect.Get(data, "factories") as Array;
            var factoryCount = (int)Reflect.GetLong(data, "factoryCount", factories?.Length ?? 0);
            root.Add("factoryCount", factoryCount);

            if (localPlanet != null)
                root.Raw("localPlanet", PlanetSummaryReflective(localPlanet, factories));
            else
                root.Raw("localPlanet", "null");

            root.Raw("power", PowerRollupReflective(factories, factoryCount));
            root.Raw("research", ResearchSummaryReflective(data));
            root.Raw("catalog", EnsureCatalog() ?? "null");
            System.Threading.Volatile.Write(ref _snapshotTick, tick);
            root.Add("snapshotTick", tick);
            AppendUnresolved(root);

            var json = root.ToString();
            var view = new SnapshotView
            {
                Factories = new FactoryPowerInfo[0],
                FactoryTotal = factories?.Length ?? 0,
                FactoryCount = factoryCount,
                LocalFactoryIndex = localPlanet != null ? Reflect.GetInt(localPlanet, "factoryIndex", -1) : -1,
                Tick = tick,
                GameLoaded = loaded
            };
            CommitSnapshot(json, view);
            return json;
        }

        private static string PlanetSummaryReflective(object planet, Array factories)
        {
            var o = new JsonObject()
                .Add("id", Reflect.GetInt(planet, "id"))
                .Add("index", Reflect.GetInt(planet, "index"))
                .Add("name", Sanitize(Reflect.GetString(planet, "name")))
                .Add("radius", Math.Round(Reflect.GetDouble(planet, "radius"), 3))
                .Add("factoryIndex", Reflect.GetInt(planet, "factoryIndex", -1));

            var star = Reflect.Get(planet, "star");
            if (star != null)
                o.Raw("star", new JsonObject()
                    .Add("index", Reflect.GetInt(star, "index", -1))
                    .Add("name", Sanitize(Reflect.GetString(star, "name")))
                    .Add("type", Stringify(Reflect.Get(star, "type")))
                    .ToString());

            var factoryIndex = Reflect.GetInt(planet, "factoryIndex", -1);
            if (factoryIndex >= 0 && factories != null && factoryIndex < factories.Length)
            {
                var f = factories.GetValue(factoryIndex);
                if (f != null)
                {
                    o.Raw("factory", new JsonObject()
                        .Add("index", factoryIndex)
                        .Add("entityCount", Reflect.GetInt(f, "entityCount"))
                        .Add("prebuildCount", Reflect.GetInt(f, "prebuildCount"))
                        .Add("craftCount", Reflect.GetInt(f, "craftCount"))
                        .Add("veinCount", Reflect.GetInt(f, "veinCount"))
                        .Add("enemyCount", Reflect.GetInt(f, "enemyCount"))
                        .ToString());
                    o.Raw("power", PowerOfFactoryReflective(f));
                }
            }
            return o.ToString();
        }

        private static string PowerOfFactoryReflective(object factory)
        {
            try
            {
                var ps = Reflect.Get(factory, "powerSystem");
                if (ps == null)
                    return new JsonObject().Add("available", false).Add("reason", "powerSystem null (planet not loaded)").ToString();

                long capacity = 0, served = 0, required = 0, stored = 0, charge = 0, discharge = 0;
                var nets = 0;
                var netPool = Reflect.Get(ps, "netPool") as Array;
                var netCursor = Reflect.GetInt(ps, "netCursor", netPool?.Length ?? 0);

                if (netPool != null)
                {
                    for (var i = 1; i < netCursor && i < netPool.Length; i++)
                    {
                        var net = netPool.GetValue(i);
                        if (net == null) continue;
                        nets++;
                        capacity += Reflect.GetLong(net, "energyCapacity");
                        served += Reflect.GetLong(net, "energyServed");
                        required += Reflect.GetLong(net, "energyRequired");
                        stored += Reflect.GetLong(net, "energyAccumulated");
                        charge += Reflect.GetLong(net, "energyCharge");
                        discharge += Reflect.GetLong(net, "energyDischarge");
                    }
                }

                return new JsonObject()
                    .Add("available", true)
                    .Add("networks", nets)
                    .Add("supply", capacity)
                    .Add("demand", required)
                    .Add("served", served)
                    .Add("satisfactionRatio", required > 0 ? Math.Round((double)served / required, 4) : 1.0)
                    .Add("loadRatio", capacity > 0 ? Math.Round((double)served / capacity, 4) : 0.0)
                    .Add("deficit", Math.Max(0, required - served))
                    .Add("accumulated", stored)
                    .Add("charging", charge)
                    .Add("discharging", discharge)
                    .Add("generatorCount", CountLiveReflective(ps, "genPool", "genCursor"))
                    .Add("consumerCount", CountLiveReflective(ps, "consumerPool", "consumerCursor"))
                    .Add("nodeCount", CountLiveReflective(ps, "nodePool", "nodeCursor"))
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("available", false).Add("error", ex.GetType().Name).ToString();
            }
        }

        private static int CountLiveReflective(object ps, string poolName, string cursorName)
        {
            var pool = Reflect.Get(ps, poolName) as Array;
            if (pool == null) return 0;
            var cursor = Reflect.GetInt(ps, cursorName, pool.Length);
            var n = 0;
            for (var i = 1; i < cursor && i < pool.Length; i++)
            {
                var c = pool.GetValue(i);
                if (c != null && Reflect.GetInt(c, "id", 0) > 0) n++;
            }
            return n;
        }

        private static string PowerRollupReflective(Array factories, int factoryCount)
        {
            long supply = 0, served = 0, required = 0;
            var loaded = 0;
            try
            {
                if (factories == null)
                    return new JsonObject().Add("available", false).ToString();

                var limit = Math.Min(factoryCount, factories.Length);
                for (var i = 0; i < limit; i++)
                {
                    var f = factories.GetValue(i);
                    if (f == null) continue;
                    var ps = Reflect.Get(f, "powerSystem");
                    if (ps == null) continue;
                    loaded++;

                    var netPool = Reflect.Get(ps, "netPool") as Array;
                    var netCursor = Reflect.GetInt(ps, "netCursor", netPool?.Length ?? 0);
                    if (netPool == null) continue;

                    for (var j = 1; j < netCursor && j < netPool.Length; j++)
                    {
                        var net = netPool.GetValue(j);
                        if (net == null) continue;
                        supply += Reflect.GetLong(net, "energyCapacity");
                        served += Reflect.GetLong(net, "energyServed");
                        required += Reflect.GetLong(net, "energyRequired");
                    }
                }

                return new JsonObject()
                    .Add("available", true)
                    .Add("loadedFactories", loaded)
                    .Add("supply", supply)
                    .Add("demand", required)
                    .Add("served", served)
                    .Add("satisfactionRatio", required > 0 ? Math.Round((double)served / required, 4) : 1.0)
                    .Add("loadRatio", supply > 0 ? Math.Round((double)served / supply, 4) : 0.0)
                    .Add("deficit", Math.Max(0, required - served))
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("available", false).Add("error", ex.GetType().Name).ToString();
            }
        }

        private static string ResearchSummaryReflective(object data)
        {
            try
            {
                var history = Reflect.Get(data, "history");
                if (history == null) return "null";

                long unlocked = 0, total = 0, hashUploaded = 0, hashNeeded = 0;
                var techStates = Reflect.Get(history, "techStates") as System.Collections.IDictionary;
                if (techStates != null)
                {
                    foreach (System.Collections.DictionaryEntry e in techStates)
                    {
                        total++;
                        var st = e.Value;
                        if (st == null) continue;
                        if (Reflect.ToLong(Reflect.Get(st, "unlocked")) != 0) unlocked++;
                        hashUploaded += Reflect.GetLong(st, "hashUploaded");
                        hashNeeded += Reflect.GetLong(st, "hashNeeded");
                    }
                }

                var recipeUnlocked = Reflect.Get(history, "recipeUnlocked") as System.Collections.ICollection;

                return new JsonObject()
                    .Add("techTotal", total)
                    .Add("techUnlocked", unlocked)
                    .Add("hashUploaded", hashUploaded)
                    .Add("hashNeeded", hashNeeded)
                    .Add("recipesUnlocked", recipeUnlocked?.Count ?? 0)
                    .Add("universeMatrixPointUploaded", Reflect.GetLong(history, "universeMatrixPointUploaded"))
                    .ToString();
            }
            catch (Exception ex)
            {
                return new JsonObject().Add("error", ex.GetType().Name).ToString();
            }
        }

        // ------------------------------------------------------------------ utils

        /// <summary>Enums (EItemType, EPlanetType...) need ToString; anything else stringifies.</summary>
        public static string Stringify(object v)
        {
            if (v == null) return "?";
            try { return v.ToString(); }
            catch (Exception) { return "?"; }
        }

        /// <summary>
        /// Game text (planet names, blueprint names, chat) can contain arbitrary characters and
        /// is fed back into an LLM context. Strip control characters and cap the length so a
        /// crafted name cannot smuggle format/escape sequences into the model's prompt.
        /// </summary>
        public static string Sanitize(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            var sb = new StringBuilder(s.Length);
            foreach (var c in s)
            {
                if (c < 0x20 || c == 0x7F) continue;   // control chars
                sb.Append(c);
                if (sb.Length >= 200) break;
            }
            return sb.ToString();
        }
    }
}
