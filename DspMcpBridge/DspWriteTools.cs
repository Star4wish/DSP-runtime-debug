using System.ComponentModel;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DspMcpBridge;

/// <summary>
/// Write tools (risk level L1: reversible, no lasting effect on the save).
///
/// Gates, in order (doc 5.9):
///  1. The op must exist in the bridge's closed-by-default CommandRouter.
///  2. The game-side config <c>[Bridge] AllowWrites</c> must be true. That value is read
///     from runtime.json on EVERY call (and runtime.json is rewritten on hot-reload), so
///     flipping it in the config file is picked up within ~2 s without restarting anything.
///  3. Nothing above L1 exists here at all. There is no delete-save, no overwrite-save,
///     no quit-game, and above all no eval/reflection-invoke op -- exposing arbitrary code
///     execution would make every other guard meaningless (doc 5.9.1, L4 red line).
///
/// StubMode note (D-B5): the client-side AllowWrites pre-check is skipped when
/// <c>DSP_BRIDGE_STUB</c> is set, so offline verification can exercise the write path and
/// its error semantics without a running game / runtime.json. The stub file itself is the
/// authority for the response in that mode.
/// </summary>
[McpServerToolType]
public sealed class DspWriteTools
{
    private readonly DspClient _dsp;
    private readonly ILogger<DspWriteTools> _log;

    public DspWriteTools(DspClient dsp, ILogger<DspWriteTools> log)
    {
        _dsp = dsp;
        _log = log;
    }

    [McpServerTool(Name = "dsp_set_pause", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("暂停或继续游戏（调用 GameMain.Pause / Resume）。L1 可逆写操作：不改变存档内容，"
               + "只影响游戏是否推进时间。需要游戏侧配置 [Bridge] AllowWrites = true（约 2 秒热加载生效），"
               + "否则会被拒绝并给出原因。适合在观察某个状态时冻结时间，避免数据一直变。")]
    public async Task<CallToolResult> SetPauseAsync(
        [Description("true = 暂停，false = 继续。")] bool paused,
        CancellationToken ct)
    {
        var result = await RunWriteAsync("set_pause", new { paused }, ct).ConfigureAwait(false);
        _log.LogInformation("set_pause({Paused}) 已发送", paused);
        return result;
    }

    [McpServerTool(Name = "dsp_dev_take_item", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("调试用 L1 写操作：用原版取物语义从建筑仓库取出 count 个 itemId，放进玩家背包"
               + "（StorageComponent.TakeItem 分成品质点，Player.TryAddItemToPackage 收货）。"
               + "若背包未收下全部（背包满），余量会带着对应剩余 inc 放回仓库，返回 remaining/returned/returnedInc/lost。"
               + "返回 taken/points/perItem/playerAdded 与取后仓库逐项 gridCount/gridPoints/gridPerItem。"
               + "需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> DevTakeItemAsync(
        [Description("星球选择器（可选，省略为当前星球）：星球 ID 字符串（如 \"1-3-2\" / \"132\"）。")] string planetId = null,
        [Description("可选：按 factoryIndex 直接指定。-1 表示不用。")] int planetIndex = -1,
        [Description("仓库所在建筑实体的 id（正整数）。")] int entityId = 0,
        [Description("物品 id（正整数）。")] int itemId = 0,
        [Description("尝试取出的件数，默认 1。")] int count = 1,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("dev_take_item",
            new { planetId, planetIndex, entityId, itemId, count = count <= 0 ? 1 : count }, ct).ConfigureAwait(false);
        _log.LogInformation("dev_take_item(entity={EntityId}, item={ItemId}, count={Count}) 已发送", entityId, itemId, count);
        return result;
    }

    [McpServerTool(Name = "dsp_step_ticks", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：仅在暂停态可用，精准推进 1..60 个逻辑帧（GameMain.Resume → 等待 gameTick 前进 → 自动 Pause 恢复暂停），"
               + "用于逐帧观察产线变化。返回 startTick/endTick/advancedTicks/pausedAfter/elapsedMs/completed。"
               + "请先 dsp_set_pause {paused:true}；若游戏未暂停会返回 invalid_args。超时/取消会自动恢复暂停。")]
    public async Task<CallToolResult> StepTicksAsync(
        [Description("推进的逻辑帧数，1..60，默认 1。")] int count = 1,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("step_ticks", new { count = count <= 0 ? 1 : count }, ct).ConfigureAwait(false);
        _log.LogInformation("step_ticks({Count}) 已发送", count);
        return result;
    }

    [McpServerTool(Name = "dsp_load_save", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：后台无焦点自动读档（主菜单与存档内均可用，无需按 Esc）。"
               + "saveName 支持 \"$latest\"（按 saveTime 选最新有效存档，默认）、\"$continue\"（对齐原版 _lastexit_ → _autosave_0），"
               + "或显式存档名（可带或不带 .dsv）。discardCurrent=true 时切档不会覆盖 _lastexit_。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> LoadSaveAsync(
        [Description("目标存档：\"$latest\"（默认）、\"$continue\" 或显式存档名。")] string saveName = "$latest",
        [Description("是否跨帧等待 GameLoader 完成进档后再返回，默认 true。")] bool waitReady = true,
        [Description("当前已在存档内时，是否跳过保存当前状态到 _lastexit_，默认 false。")] bool discardCurrent = false,
        [Description("可选：临时覆盖沙盒工具开关（true/false），省略保持存档自身设置。")] bool? sandboxOverride = null,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("load_save",
            new { saveName = string.IsNullOrWhiteSpace(saveName) ? "$latest" : saveName, waitReady, discardCurrent, sandboxOverride },
            ct).ConfigureAwait(false);
        _log.LogInformation("load_save({SaveName}, wait={Wait}, discard={Discard}) 已发送", saveName, waitReady, discardCurrent);
        return result;
    }

    [McpServerTool(Name = "dsp_save_game", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 受限测试存档工具（仅在存档内可用，严禁主菜单 Demo 态存盘）。"
               + "强制校验原版保留档名黑名单（_lastexit_/_autosave_0..3/_autosave_tmp/_autosave_errored）与 "
               + "[Bridge] AllowedSavePrefixes 前缀白名单（默认 test_,qs_,mh_,pse_,mut_,py_,rs_,md_,_bridge_），"
               + "杜绝覆盖玩家正式存档。与 dsp_load_save 配对可完成纯后台存读档往返闭环。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SaveGameAsync(
        [Description("要保存的测试存档名（不含路径，须匹配 AllowedSavePrefixes 白名单）。")] string saveName,
        [Description("目标测试存档已存在时是否允许覆盖，默认 true。")] bool overwrite = true,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("save_game", new { saveName, overwrite }, ct).ConfigureAwait(false);
        _log.LogInformation("save_game({SaveName}, overwrite={Overwrite}) 已发送", saveName, overwrite);
        return result;
    }

    [McpServerTool(Name = "dsp_set_window_mode", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：在游戏进程主线程内无焦点切换窗口模式（无需 Alt+Enter 或抢前台，主菜单与存档内均可用）。"
               + "支持 mode = windowed / offscreen / background / show / fullscreen，配合 SWP_NOACTIVATE 置底或移出虚拟桌面。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SetWindowModeAsync(
        [Description("目标模式：windowed / offscreen / background / show / fullscreen。")] string mode = "background",
        [Description("可选：目标窗口宽度（<=0 保持当前/默认）。")] int width = 0,
        [Description("可选：目标窗口高度（<=0 保持当前/默认）。")] int height = 0,
        [Description("仅 mode=show 时生效：是否同时激活到前台，默认 false（保持无焦点）。")] bool activate = false,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("set_window_mode",
            new { mode = string.IsNullOrWhiteSpace(mode) ? "background" : mode, width, height, activate },
            ct).ConfigureAwait(false);
        _log.LogInformation("set_window_mode({Mode}, {Width}x{Height}, activate={Activate}) 已发送", mode, width, height, activate);
        return result;
    }

    // ================================================================== Phase 2: UGUI action (L1)

    [McpServerTool(Name = "dsp_ui_action", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：通用 UGUI 无焦点交互（主菜单与存档内均可用，不抢焦点、不占鼠标）。"
               + "可先用 dsp_ui_inspect 取得 path，或通过 nameContains/textContains（多匹配需传 index）定位。"
               + "支持 action = click / set_toggle / set_text / set_value。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> UiActionAsync(
        [Description("动作：click / set_toggle / set_text / set_value。")] string action = "click",
        [Description("推荐：来自 dsp_ui_inspect 的精确路径（大小写不敏感）。")] string path = null,
        [Description("可选：Canvas/路径子串过滤。")] string rootContains = null,
        [Description("可选：控件名或路径子串。")] string nameContains = null,
        [Description("可选：控件文本或当前值子串。")] string textContains = null,
        [Description("可选：类型过滤（all / button / toggle / input / dropdown / slider）。")] string kind = "all",
        [Description("多匹配时的下标（0-based）；-1 表示要求唯一匹配。")] int index = -1,
        [Description("set_text 时要填入的文本。")] string text = null,
        [Description("set_toggle 时目标布尔值。")] bool boolValue = false,
        [Description("set_value 时目标数值（Slider 浮点 / Dropdown 整数索引）。")] double numValue = 0.0,
        [Description("set_text 时是否同时触发 onEndEdit，默认 true。")] bool submit = true,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("ui_action",
            new { action, path, rootContains, nameContains, textContains, kind, index, text, boolValue, numValue, submit },
            ct).ConfigureAwait(false);
        _log.LogInformation("ui_action({Action}, path={Path}) 已发送", action, path);
        return result;
    }

    // ================================================================== Phase 3: structured factory write tools (L1)

    [McpServerTool(Name = "dsp_open_panel", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：在后台直接打开/关闭原版 UI 面板（零模拟按键，仅存档内可用）。"
               + "panel 支持 inventory / tech_tree / starmap / replicator / production / blueprints / mecha / mech_lab / control_panel / dashboard / dyson_editor / globemap / close_all。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> OpenPanelAsync(
        [Description("面板名称。")] string panel,
        [Description("true = 打开，false = 关闭。")] bool open = true,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("open_panel", new { panel, open }, ct).ConfigureAwait(false);
        _log.LogInformation("open_panel({Panel}, open={Open}) 已发送", panel, open);
        return result;
    }

    [McpServerTool(Name = "dsp_set_inspect", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：直接设置或清除玩家当前检视目标（actionInspect.inspectId），便于后续工具省略 entityId 或配合调试面板查看。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SetInspectAsync(
        [Description("目标 id（entityId 等）；clear=true 或 <=0 时清除检视。")] int entityId = 0,
        [Description("对象类型：Entity / Vegetable / Vein / Prebuild / Enemy / Ruin / Craft，默认 Entity。")] string objectType = "Entity",
        [Description("true = 清除当前检视目标。")] bool clear = false,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("set_inspect", new { entityId, objectType, clear }, ct).ConfigureAwait(false);
        _log.LogInformation("set_inspect({Type}, {Id}, clear={Clear}) 已发送", objectType, entityId, clear);
        return result;
    }

    [McpServerTool(Name = "dsp_set_recipe", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：设置或清除制造台/熔炉/研究站的配方（recipeId=0 清除），并按原版规则将旧原料（含 inc）与产物退回玩家背包。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SetRecipeAsync(
        [Description("星球数字 id（0 = 当前星球）。")] int planetId = 0,
        [Description("建筑实体 id。")] int entityId = 0,
        [Description("目标配方 id（0 = 清除）。")] int recipeId = 0,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("set_recipe", new { planetId, entityId, recipeId }, ct).ConfigureAwait(false);
        _log.LogInformation("set_recipe(entity={EntityId}, recipe={RecipeId}) 已发送", entityId, recipeId);
        return result;
    }

    [McpServerTool(Name = "dsp_set_storage_filter", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：设置储物箱禁用格数（bans）与/或指定槽位的物品过滤（slotIndex + filterItemId，0 = 清除过滤）。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SetStorageFilterAsync(
        [Description("星球数字 id（0 = 当前星球）。")] int planetId = 0,
        [Description("储物箱实体 id。")] int entityId = 0,
        [Description("可选：禁用格数（0..size）。")] int? bans = null,
        [Description("可选：过滤槽位下标（0-based）。")] int slotIndex = -1,
        [Description("过滤物品 id（0 = 清除过滤）。")] int filterItemId = 0,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("set_storage_filter", new { planetId, entityId, bans, slotIndex, filterItemId }, ct).ConfigureAwait(false);
        _log.LogInformation("set_storage_filter(entity={EntityId}, bans={Bans}, slot={Slot}, filter={Filter}) 已发送", entityId, bans, slotIndex, filterItemId);
        return result;
    }

    [McpServerTool(Name = "dsp_set_station_slot", ReadOnly = false, Destructive = false,
                   Idempotent = true, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：调用原版 PlanetTransport.SetStationStorage 配置行星/星际物流塔槽位（物品、上限、本地/星际供需模式）。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SetStationSlotAsync(
        [Description("星球数字 id（0 = 当前星球）。")] int planetId = 0,
        [Description("物流塔实体 id。")] int entityId = 0,
        [Description("槽位下标（0-based）。")] int slotIndex = 0,
        [Description("物品 id（0 = 清空槽位）。")] int itemId = 0,
        [Description("存储上限。")] int max = 0,
        [Description("本地模式：None / Supply / Demand。")] string localLogic = "None",
        [Description("星际模式：None / Supply / Demand。")] string remoteLogic = "None",
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("set_station_slot", new { planetId, entityId, slotIndex, itemId, max, localLogic, remoteLogic }, ct).ConfigureAwait(false);
        _log.LogInformation("set_station_slot(entity={EntityId}, slot={Slot}, item={Item}) 已发送", entityId, slotIndex, itemId);
        return result;
    }

    [McpServerTool(Name = "dsp_set_research", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：控制科技研究队列（action = start / enqueue / remove / dequeue / clear_queue）。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> SetResearchAsync(
        [Description("动作：start / enqueue / remove / dequeue / clear_queue。")] string action = "enqueue",
        [Description("科技 id（start / enqueue / remove 时必填）。")] int techId = 0,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("set_research", new { action, techId }, ct).ConfigureAwait(false);
        _log.LogInformation("set_research({Action}, tech={TechId}) 已发送", action, techId);
        return result;
    }

    [McpServerTool(Name = "dsp_storage_transfer", ReadOnly = false, Destructive = false,
                   Idempotent = false, OpenWorld = false, UseStructuredContent = false)]
    [Description("L1 写操作：在玩家背包与储物箱/物流塔之间双向转移物品（direction = take / put），完整保留原版 inc 增产/品质点数守恒，余量自动退回。需要 [Bridge] AllowWrites = true。")]
    public async Task<CallToolResult> StorageTransferAsync(
        [Description("星球数字 id（0 = 当前星球）。")] int planetId = 0,
        [Description("建筑实体 id（储物箱或物流塔）。")] int entityId = 0,
        [Description("方向：take（建筑->背包）或 put（背包->建筑）。")] string direction = "take",
        [Description("物品 id。")] int itemId = 0,
        [Description("转移数量，默认 1。")] int count = 1,
        CancellationToken ct = default)
    {
        var result = await RunWriteAsync("storage_transfer", new { planetId, entityId, direction, itemId, count = count <= 0 ? 1 : count }, ct).ConfigureAwait(false);
        _log.LogInformation("storage_transfer({Dir}, entity={EntityId}, item={Item}, count={Count}) 已发送", direction, entityId, itemId, count);
        return result;
    }

    // ------------------------------------------------------------------ shared write path

    private async Task<CallToolResult> RunWriteAsync(string op, object args, CancellationToken ct)
    {
        try
        {
            // Live check: runtime.json is tiny and is rewritten by the game on hot-reload.
            // Skipped in StubMode so offline tests reach the stub response (D-B5).
            if (!StubMode.Enabled && !_dsp.AllowWrites)
            {
                return DspReadTools.Error("writes_disabled",
                    "游戏侧写操作开关是关闭的（[Bridge] AllowWrites = false），该命令未发送。",
                    "编辑 BepInEx\\config\\org.yourname.dspbridge.cfg，把 [Bridge] AllowWrites 改成 true；约 2 秒热加载生效，无需重启游戏。");
            }

            var json = await _dsp.CommandAsync(op, args, ct).ConfigureAwait(false);
            // DspReadTools.Ok maps top-level "error" / "ok":false to IsError uniformly.
            return DspReadTools.Ok(json);
        }
        catch (DspClient.DspUnavailableException ex)
        {
            return DspReadTools.Error("game_unavailable", ex.Message, "启动游戏并进入存档后重试。");
        }
        catch (OperationCanceledException)
        {
            return DspReadTools.Error("cancelled", "调用被取消（超时或用户中断）。", "重试一次。");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "写操作 {Op} 失败", op);
            return DspReadTools.Error("internal_error", ex.GetType().Name + ": " + ex.Message,
                "这是 MCP server 自身的异常，请报告。");
        }
    }
}
