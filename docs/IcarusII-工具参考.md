# IcarusII 工具与权限参考

> **用途**：IcarusII 1.2.342 已注册工具的参数/调用/返回/风险与权限细节；自旧《DSP MOD 在线调试手册》§3.2–§3.3、§4–§9、§12 迁入，2026-12-27 按本机安装版本复核。
> **生效范围**：以下均为 IcarusII 插件/sidecar 工具，经游戏内聊天框 `!tools` / `!tool`（或 `tools\icarus-ctl.ps1`）调用；DspBridge/MCP 的工具与调用方式不同，见 [`使用说明.md`](使用说明.md)、[`DspMcpBridge/README.md`](../DspMcpBridge/README.md) 与 [`IcarusII-集成.md`](IcarusII-集成.md)。
> **与 DspBridge v1.2.0 的边界**：DspBridge 另提供 43 个 MCP 工具（含 12 个移植只读 `dsp_game_*`、诊断与 Phase 1–3 工具），但没有迁入 `game_get_progress` / `game_render_layout` / `game_analyze_area`（`game_capture_view` 由另一套参数的 `capture_view` 替代），也没有 `game_undo_last_write`；IcarusII 的蓝图/Wiki/KB/第三方 mod/脚本类工具同样不在 DspBridge。DspBridge 的 `dsp_game_get_entity` 使用自有 `DspBridge.Tools.EntityTool`，不接收针对 `IcarusII.Game.Tools.EntityTool.BuildData` 的已有 MOD Postfix 注入。
> **口径**：本机安装的是 IcarusII 1.2.342；`!tools` 才是实时注册表，升级 IcarusII 后先核对版本与 `!tools`。

## 1. 驱动工具：`tools\icarus-ctl.ps1`

| Mode / 参数 | 作用 |
|---|---|
| `status` | 读两份运行时文件并查两个 `/health`，不注入游戏输入 |
| `tool -Name <工具名>` | 发送 `!tool <Name> <ArgsJson>`；参数可用 `-ArgsJson` 或 `-ArgsFile`，默认 `{}` |
| `talk -Text "..."` | 发自然语言给游戏内 AI；需已配置模型/Key，耗时且耗 token |
| `shot [-Out path]` | `PrintWindow` 保存当前游戏窗口 PNG；黑帧改用 `dev-loop -Mode shot -Foreground` |
| `focus` | 把游戏窗口切到前台 |
| `click -X <物理px> -Y <物理px>` | 真实系统指针移动并左键点击；会抢占鼠标 |
| `key [-VK <虚拟键码>]` | 真实键盘按键；默认 Enter(13)，Esc=27，R=82 |
| `-WaitMs <毫秒>` | **发送后等多久再截图**，默认 12000；读操作常用 3000–6000，AI `talk` 常用 20000–40000 |
| `-ChatAlreadyOpen` | 跳过“按 R 开窗 + Enter 聚焦”；仅在聊天窗已经打开**且输入框已聚焦**时用 |
| `-Out <png>`、`-NoScreenshot` | 指定截图保存位置 / 不截图 |

**发送状态机**：聚焦游戏 → 按 `R` 打开聊天窗 → 按 Enter 聚焦输入框 → 粘贴命令 → 按 Enter 发送 → 等 `WaitMs` → 截图。聊天窗是开关，已开着再按 `R` 会关掉。最稳妥的脚本姿势：先 `-Mode key -VK 27` 关掉已开窗口/面板，或直接从未打开状态调用；不要在建造模式下按 `R`（会被游戏当作旋转建筑）。输入会占用系统剪贴板。

**如何传 JSON**：直接写在 `!tool` 后面的参数是 JSON 对象，键必须双引号，不能带注释/尾逗号。从 PowerShell 经多个子进程传 `-ArgsJson '{"a":1}'` 可能被剥掉引号变成 `{a:1}`。**非空参数一律推荐用 UTF-8 无 BOM 文件 + `-ArgsFile`**：

```powershell
$json = '{"entityId":6,"fields":["assembler"]}'
$argsFile = Join-Path $tmp 'entity.json'
[IO.File]::WriteAllText($argsFile, $json, [Text.UTF8Encoding]::new($false))

powershell -NoProfile -ExecutionPolicy Bypass -File $ctl -Mode tool `
  -Name game_get_entity -ArgsFile $argsFile -WaitMs 4000 -Out (Join-Path $tmp 'entity.png')
```

上面的写法在本手册所有工具条目里通用：条目给出 `!tool ...` 的聊天原文和 JSON；放进脚本时把 JSON 写入 `$argsFile`，用 `-Name` 填工具名、`-ArgsFile` 填路径。空参数直接 `-Name game_get_overview` 即可。

## 2. IcarusII 权限与安全

| `PermissionLevel` | risk 0（只读） | risk 1（低风险写） | risk 2（改存档/不可撤销） |
|---|---|---|---|
| `readonly` | 自动 | 逐次弹确认 | 逐次弹确认 |
| `limited`（默认、推荐） | 自动 | 自动放行 | 逐次弹确认 |
| `takeover`（仅测试档） | 自动 | 自动放行 | **自动放行，不询问** |

本机实测日志形如 `[confirm] 权限 takeover：自动同意 game_place_marker risk=1 callId=...`、`[confirm] 权限 takeover：自动同意 game_drop_item risk=2 callId=...`。所以 `takeover` 下脚本/模型可直接改存档；只在测试档/沙盒/一次性存档使用。用完立刻切回 `limited`：聊天窗右下角「权限」→ 受限，或把 profile 与游戏目录两份 cfg 改成 `PermissionLevel = limited` 后重启。

- **risk 2 尤其注意**：`game_drop_item` 丢到地面要手动捡；`game_take_output`、`game_set_recipe`、存储等可能不可完全撤销；`ui_click` 是不可撤销的合成点击；`game_set_research` 可能浪费当前投入。先读状态、确认目标 id，再写、再读回验证。
- **撤销只有一层**：`game_undo_last_write` 只撤最近一次本插件执行的写操作；最近一次是不可撤销写（如丢物品/取成品/方位指示）会明确报错。`game_set_recipe` 的撤销只恢复配方，**不会把已退回背包的原料/成品塞回机器**。
- **蓝图文件写也走权限**：`blueprint_fs`、`blueprint_save`、`blueprint_generate` 在运行时目录记为 risk 1；其中 `blueprint_fs` 的 `rm/rmdir` 是真删除，自动放行下没有撤销。`game_copy_blueprint` 也只写蓝图文件、不改游戏存档状态。
- **第三方 mod 工具另算**：`mods_config_*`、`mods_adapter_*` 以及 manifest 动作工具按该 mod 在设置 → 工具 → mod 页的独立权限档（默认 `limited`）走确认；全局 `[Agent] PermissionLevel` 管本体内置工具。不要以为全局写了 `takeover` 就自动接管别的 mod。
- **命名陷阱**：`game_todo_write` 虽叫 write，但风险登记为 0；它只整份替换本轮的“AI 待办”视图，不写存档、不替代 `game_todo_add`。`run_script` 风险登记为 1，但只要脚本文本包含写调用，就要一次脚本级确认（`takeover` 下自动同意），最多可执行 10000 次写调用。无写调用的脚本不需要确认。

## 3. IcarusII 工具总览与调用约定

### 3.1 注册表口径

本机安装的 IcarusII `1.2.342` 在隔离握手中：

- 插件默认 18 项能力对应 **53 个注册名**：52 个可直接脚本调用的内置工具 + `ask_user`（专供 AI 对话向玩家提问，不属于无人值守调试工具）。
- 当设置中至少启用了一个第三方插件后，sidecar 多收到 `mod.bridge.v1`，增加 `mods_list`、`mods_api_list`、`mods_adapter_create`、`mods_adapter_delete`；启用 `ui.ask.v1` 时出现 `ask_user`。每个实际启用且可读配置的插件还会动态生成 `mod_<id>_config`，带 manifest 动作的生成 `mod_<id>_<action>`，因此真实游戏的 `!tools` 数量会更多，且随启用项变化。
- 反编译源码里存在处理器不等于已注册。例如 `game_export_prototypes`、`mods_config_list/get/set` 不是本基线的独立顶层工具名；不要按源码名调用。

分类计数（全部内置能力开启时）：游戏读 19（含若干只改面板/不存档的元工具）、游戏写 19（6 个 risk 1、13 个 risk 2）、第三方桥管理 4、知识库 6、蓝图 5、UI 2、脚本 1、AI 提问 1，共 57 个目录项；动态 mod 工具另计。

### 3.2 通用语法与返回

```text
!tools
!tool <精确工具名> <JSON 对象>
```

示例：`!tool game_get_overview {}`、`!tool game_get_entity {"entityId":6}`。工具名区分大小写。不确定参数是否必填时先只传必填项；不需要的可选字段直接省略，不要传 `null` 占位。`id` 类数值来自当前存档实时查询，本手册示例里的 `6/62/73` 等只演示语法，**不要照抄到另一份存档**。

通过 sidecar 直调返回的协议对象通常是 `tool_debug_result`，其中 `payload.ok` 是布尔结果，`payload.tool/source/durationMs` 说明来源，`payload.content` 是可读文本（多为 JSON 字符串），`payload.details` 是结构化结果；失败时看 `payload.error`、`details.error.code/message`。游戏内聊天窗通常只展示可读结果。常见错误码：`tool_not_found`（未注册，先 `!tools`）、`tool_unavailable`（当前能力/存档/环境不具备）、`invalid_args`、`confirmation_required`、`confirmation_denied`、`timeout`、`debug_disabled`。许多游戏工具成功时的 `details`/`data` 形如 `{"ok":true,"data":{...}}`，并附中文 `display` 摘要；读字段优先用结构化部分，`display` 是给人看的。

### 3.3 快速索引

| 分类 | 工具名（risk） |
|---|---|
| 存档/玩家/行星读 | `game_get_overview`0、`game_get_player`0、`game_get_planet`0、`game_get_power`0、`game_get_research`0、`game_get_production`0、`game_get_entity`0、`game_get_entities`0、`game_get_progress`0、`game_get_planets`0、`game_get_logistics`0 |
| 产线/画面/分析读 | `game_analyze_area`0、`game_trace_line`0、`game_render_layout`0、`game_capture_view`0 |
| 游戏目标/方位 | `game_todo_templates`0、`game_todo_list`0、`game_tether_list`0、`game_todo_write`0（仅本轮面板）；`game_todo_add`2、`game_todo_remove`2、`game_tether_add`1、`game_tether_clear`1 |
| 改机器/物品/研究 | `game_set_recipe`2、`game_set_assembler_batch`2、`game_feed_input`2、`game_take_output`2、`game_set_research`2、`game_drop_item`2、`game_place_marker`1、`game_open_panel`1、`game_undo_last_write`1、`game_copy_blueprint`1 |
| 存储器操作 | `game_storage_set_filter`2、`game_storage_set_limit`2、`game_storage_move`2、`game_storage_deposit`2、`game_storage_withdraw`2 |
| 第三方 mod 桥 | `mods_list`0、`mods_api_list`0、`mods_adapter_create`2、`mods_adapter_delete`2；动态 `mod_<id>_config`（set 为 risk 1）、`mod_<id>_<action>` |
| UI | `ui_snapshot`0、`ui_click`2 |
| 知识/Wiki（非存档状态） | `kb_search`0、`kb_get`0、`kb_recipe_tree`0、`kb_plan`0、`wiki_search`0、`wiki_page`0 |
| 蓝图文件/生成 | `blueprint_info`0、`blueprint_search`0、`blueprint_save`1、`blueprint_generate`1、`blueprint_fs`1 |
| 批处理/交互 | `run_script`1（含写调用触发确认）；`ask_user`0（仅 AI 对话） |

但**真正门控**是运行时 `!tools`、`toolCatalog` 和 `GameToolHandler` 的注册结果，不是上表推断；下文逐项给参数、示例和注意点。

## 4. 游戏状态读取工具（均 risk 0）

以下 `!tool ...` 一行就是游戏内直接调用；脚本化时按 §1 写 ArgsFile。

### 4.1 `game_get_overview` — 存档概览

- 参数：无。
- 调用：`!tool game_get_overview {}`
- 返回：存档名/键、游戏版本与 tick/时刻、是否暂停、当前行星与恒星、玩家经纬度、模式（如 peace/sandbox/combat）。这是所有后续查询的入口；示例中实测返回 `saveName`、`planet{id,name,type,factoryLoaded}`、`player.location` 等。

### 4.2 `game_get_player` — 玩家状态

- 参数：`offset?` 整数，背包分页起点默认 0；`limit?` 整数，默认 25。
- 调用：`!tool game_get_player {"offset":0,"limit":25}`
- 返回：机甲能量、护盾、反应堆能量与背包物品（`id`、名称、数量）。大背包分页取，不要一次假设全量。

### 4.3 `game_get_planet` — 行星状态

- 参数：`planetId?` 整数，省略为当前行星；`veins?` 字符串，`summary`（默认，按资源汇总）、`groups`（按位置聚合的矿脉群，已扫描远程星可用）、`nodes`（逐矿脉节点，需该星工厂已加载）、`all`；`veinOffset?` 默认 0；`veinLimit?` 默认 50、最大 200；`offset?`、`limit?` 分页。
- 调用：`!tool game_get_planet {"veins":"groups"}`、`!tool game_get_planet {"veins":"nodes","veinOffset":0,"veinLimit":50}`
- 返回：类型/半径/矿脉汇总/建筑按原型计数等；远程未加载工厂有 `factoryLoaded=false`，不要推断其建筑或精确矿点。节点/群可能很多，务必分页。

### 4.4 `game_get_power` — 电力状态

- 参数：`planetId?` 整数，省略为当前行星。
- 调用：`!tool game_get_power {}`
- 返回：需求/已供/容量/储能/满足率与充放电统计；功率单位 **kW**、储能 **kWh**。实测摘要 `需求 0 kW · 满足 100% · 储能 0 kWh` 对应字段 `demandKw/servedKw/capacityKw/storedKwh/accumulatorKw/satisfactionPct/nets/...Count`。主菜单或空存档可为 0，不等于脚本故障。

### 4.5 `game_get_research` — 研究状态

- 参数：无。调用：`!tool game_get_research {}`
- 返回：当前科技、进度、队列、研究速度、已解锁科技数。只读；切换目标用 `game_set_research`。

### 4.6 `game_get_production` — 实际产出

- 参数：`planetId?` 整数；`itemFilter?` 字符串（物品名或 id，如 `"铁块"`/`"1001"`）；`offset?`；`limit?`（默认 25）。
- 调用：`!tool game_get_production {"itemFilter":"铁块","limit":20}`
- 返回：按物品聚合的产量/消耗/库存（每分钟），按净产出升序，并给出库存可撑分钟数。看 `basis`：`stats` 是实际统计；`installed` 且 `statsEmpty=true` 表示统计桶为空，条目是按装配机推算的装机产能，**不能当实际产出，也不能据此断言没有产线**；用 `game_analyze_area` 看设备与装机。

### 4.7 `game_get_entity` — 建筑详情（MOD 调试主力）

- 参数（`planetId?` 省略当前行星）：
  - `entityId?` 整数：单栋建筑 `PlanetFactory.entityPool` 下标，来自 `game_get_entities`/截图标注/已知 ABI。
  - `entityIds?` 整数数组：批量查询最多 10 个，与 `entityId` 二选一；批量默认只回 `core`，可用 `fields` 显式加段。
  - `expectProtoId?` 整数：客户端断言期望原型；若 id 已被回收给别种建筑，返回 `stale=true`。
  - `fields?` 字符串或字符串数组：`core`、`assembler`、`miner`、`inserter`、`belt`、`storage`、`station`、`components` 中需要的段，也接受逗号分隔字符串；不传默认全量。调试具体问题时只取需要的段，`components` 最大最杂。
- 单栋：`!tool game_get_entity {"entityId":6,"fields":["core","assembler"]}`；要最简调用或看全部返回直接 `!tool game_get_entity {"entityId":6}`。
- 批量：`!tool game_get_entity {"entityIds":[6,7,8],"fields":["assembler"]}`
- 返回（按建筑类型有段）：`available`、`protoId/protoName/category`、`location`（星/行星/经纬度/高度/朝向）、`power`、`assembler`（配方 id/名称、周期、倍率、输入输出槽数量/需求/增产、工作状态如 `missing_input`/缺电/运行）、`miner`、`inserter`、`belt`、`storage`、`station` 的槽位/无人机/运输船等；`stale=true` 时丢弃该条并重新定位。
- MOD 私有组件不会自动变成结构化字段；可在 MOD 侧反射注入 `IcarusII.Game.Tools.EntityTool.BuildData` 的返回 JSON（见 §9）。

### 4.8 `game_get_entities` — 建筑列表

- 参数：`planetId?`；`protoId?` 整数按建筑原型过滤；`protoName?` 字符串按名称子串（如 `"制造台"`）；`recipeId?` 整数按当前配方过滤；`offset?` 默认 0；`limit?` 默认 25。
- 调用：`!tool game_get_entities {"protoName":"制造台","limit":10}`、`!tool game_get_entities {"recipeId":1,"offset":0,"limit":25}`
- 返回：`id`、原型、当前配方、星系/行星/经纬度、朝向。大星球分页；先用过滤器缩小范围，再把命中 `id` 交给 `game_get_entity`。

### 4.9 `game_get_progress` — 进度阶段

- 参数：无。调用：`!tool game_get_progress {}`
- 返回：派生进度阶段（电磁/炼油/钛/星际物流/翘曲/戴森球等）及判定依据、已解锁科技数、里程碑、教程、当前研究与队列。它不修改进度。

### 4.10 `game_capture_view` — 游戏内截图

- 参数：`width?` 默认 1280、上限 1600；`height?` 默认 720、上限 900；`includeEntities?` 默认 true，附带可见建筑屏幕坐标；`annotate?` 默认 true，图上画编号框并返回 `legend`；`view?` `player`（默认当前镜头）/`topdown`（临时俯视）/`orbit`（绕目标换角度）；`entityId?` 取景中心建筑；`center?` 对象含可选 `latitude,longitude,altitude,x,y,z`（x/y/z 仅旧调用）；`cameraHeight?` topdown 高度默认 60 米、10–150；`distance?` orbit 半径默认 80 米、10–500；`pitch?` orbit 俯角默认 35°、5–90；`yaw?` topdown/orbit 方位角默认 0°；`fov?` topdown/orbit 视场默认 60°、20–90。
- 调用：`!tool game_capture_view {"view":"topdown","entityId":6,"cameraHeight":60}`、`!tool game_capture_view {"view":"orbit","entityId":6,"distance":80,"pitch":35,"yaw":120}`
- 返回：JPEG 图片本身（不是文件路径）+可见建筑屏幕坐标/编号图例；不含游戏 UI。拍完自动还原玩家视角；只能拍当前行星已渲染区块，远处未加载不算空地。`annotate=false` 可关标记。

### 4.11 `game_render_layout` — 字符布局图

- 参数：`planetId?`；`entityId?` 以该建筑为中心；`radius?` 米，默认 40、范围 4–400；`cellSize?` 每格米数，可选，默认按半径约 2–8 米自动。
- 调用：`!tool game_render_layout {"entityId":6,"radius":40}`
- 返回：字符网格（**上方=+Z，左方=-X**）：物流站 `S`、生产设备 `M`、仓储 `B`、发电 `P`、采矿 `V`、分拣器 `>`、传送带 `=`。只表达类别/位置；朝向、具体配方、输入输出仍需 `game_get_entities`/`game_get_entity`/`game_analyze_area`。

### 4.12 `game_get_planets` — 星球一览

- 参数：`includeVeins?` 布尔，默认 true；要轻量列表可传 false。
- 调用：`!tool game_get_planets {"includeVeins":false}`
- 返回：银河所有行星的轨道/类型/半径、`hasFactory`、建筑数、电力汇总与已观察矿脉。未观察星 `observed=false` 或 `veinsHidden=true` 时没有矿脉数据，不能编造。`hasFactory=true` 的星可继续区域/电力分析。

### 4.13 `game_trace_line` — 产线拓扑

- 参数：`entityId` **必填**整数起点建筑；`planetId?`；`depth?` 最大跳数 1–60，默认 20；`maxNodes?` 最大节点数 2–300，默认 200。
- 调用：`!tool game_trace_line {"entityId":6,"depth":20,"maxNodes":200}`
- 返回：从起点沿传送带/分拣器连通的节点（id、名称、类别、星系/行星/经纬度、深度）和有向边。只含实体连接，不含配方流向/星际物流；`truncated=true` 是达到深度或节点上限，可重调参数，不代表线路到此为止。

### 4.14 `game_get_logistics` — 星际物流

- 参数：`itemFilter?` 物品名或 id；`planetId?` 只看一行星；`offset?` 默认 0；`limit?` 站点条数 1–40，默认 20。
- 调用：`!tool game_get_logistics {"itemFilter":"钛块","limit":20}`
- 返回：已加载工厂的物流塔汇总、供给/需求该物品的星球与站点、星际塔/轨道采集器、运输船/无人机/翘曲器数量。`supply/demand` 来自物流塔槽位远程设置；具体航线/在途量继续 `game_get_entity` 看站点。

### 4.15 `game_analyze_area` — 区域产线分析

- 参数：`planetId?`；`entityId?` 圆形中心建筑；`radius?` 米默认 60、范围 5–500；`center?` 对象同 `game_capture_view`（`latitude/longitude` 等）；不指定中心时默认以玩家为中心；`all?` true 分析整颗星球并忽略 `radius/center`；`includeEntities?` 是否列范围内建筑，默认 false；`limit?` 列建筑上限默认 40、最大 100。
- 调用：`!tool game_analyze_area {"entityId":6,"radius":60}`、`!tool game_analyze_area {"all":true}`、`!tool game_analyze_area {"all":true,"includeEntities":true,"limit":100}`
- 返回：各类建筑数量、各配方机器数与装机产能、耗电、传送带/分拣器/物流塔数量、涉及电网供需。`byRecipe` 是机器数 × 配方速度的**装机口径**，不是实际产量；实际产出用 `game_get_production`。

## 5. 写工具（确认风险后使用）

示例里的数值/名称是语法占位；先用 §4 查到当前真实 `entityId/recipeId/itemId`。除特别说明均默认当前行星。所有 risk 2 在 `limited` 下会弹确认，**无人值守批跑需测试档 + `takeover`**。

### 5.1 低风险写（risk 1）

#### `game_copy_blueprint` — 存为蓝图

- 参数：`planetId?`；`entityIds` 必填、非空整数数组，一次最多 500 个；`name?` 文件名不含 `.txt`，默认 `IcarusII-时间戳`；`dir?` 相对游戏蓝图根目录，默认 `IcarusII`，不存在自动创建。
- 调用：`!tool game_copy_blueprint {"entityIds":[6,7,8],"name":"debug-cell"}`
- 返回/注意：复用游戏原生复制逻辑写到蓝图目录，只保存文件，不建造/不粘贴；重名会自动加 `(2)/(3)`。只写蓝图文件不改存档状态。id 宜来自 `game_get_entities/analyze_area`。

#### `game_place_marker` — 放置定位标记

- 参数：`latitude` 必填数字 −90..90；`longitude` 必填数字 −180..180（均度）。只能标玩家**当前所在行星**。
- 调用：`!tool game_place_marker {"latitude":0,"longitude":0}`。优先从 `game_get_entity` 的 `location.latitude/longitude` 取真实坐标。
- 返回/注意：地图显示光柱，效果同行星视图右键；到达附近或离开行星由游戏清除。不要用猜测/截图像素换算的坐标做自动断言。

#### `game_open_panel` — 打开面板

- 参数：`panel` 必填字符串，只能 `inventory`（背包）、`tech`（科技树）、`starmap`（星图）、`marker`（标记）、`mecha`（机甲）、`replicator`（复制器）、`statistics`（统计）、`blueprint`（蓝图）。
- 调用：`!tool game_open_panel {"panel":"tech"}`。不带其他面板名；它打开原生面板，不等同于 UI 控件点击。

#### `game_tether_add` — 建立方位指示

- 参数：`kind` 必填 `planet`/`building`/`vein`；`planetId?` 整数缺省当前行星；`buildingId?` 整数，`kind=building` 必填；`veinId?` 整数，`kind=vein` 必填。
- 调用：`!tool game_tether_add {"kind":"building","buildingId":6}`、`!tool game_tether_add {"kind":"vein","veinId":123}`（`veinId` 用实际查询值）、`!tool game_tether_add {"kind":"planet","planetId":103}`。
- 返回/注意：最多同时 20 个；本星建筑/矿脉放原生定位标记，跨星用原生 `navigation.indicatorAstroId` 指向某目标星（游戏一次只支持一个导航朝向），抵达后自动改用定位标记。它是视觉方位辅助，不是可查询的存档任务/物流状态。

#### `game_tether_clear` — 清除方位指示

- 参数：无。调用：`!tool game_tether_clear {}`。清除本 mod 建的所有方位（导航朝向+标记）。先 `game_tether_list` 看有哪些。

#### `game_undo_last_write` — 撤销上一步

- 参数：无。调用：`!tool game_undo_last_write {}`
- 返回/注意：只保留一层栈、只撤本 mod 最近写；覆盖范围见 §2。写后先读回验证，不要把它当多步回滚或存档备份。

### 5.2 改存档/不可撤销写（risk 2）

#### `game_set_research` — 切换研究目标

- 参数：`techId` 必填整数科技 id 或字符串名称。
- 调用：`!tool game_set_research {"techId":"电磁学"}`（名称须为游戏已存在科技；也可用整数 id）。
- 返回/注意：可能浪费当前科技已投入进度；已完成科技拒绝，未满足前置的科技拒绝。读当前状态先 `game_get_research`。

#### `game_drop_item` — 丢弃背包物品

- 参数：`itemId` 必填整数物品 id 或字符串名称；`count?` 整数 1–500，默认 1。
- 调用：`!tool game_drop_item {"itemId":"铁块","count":1}`。
- 返回/注意：掉到当前行星地面成为可拾取垃圾，需要手动拾回；不在撤销栈，别用于清理真实存档。

#### `game_set_recipe` — 更换单台机器配方

- 参数：`buildingId` 必填整数 = 生产建筑 **entityId**；`recipeId` 必填整数 = 配方 id，`0` 表示清空配方。
- 调用：`!tool game_set_recipe {"buildingId":6,"recipeId":1}`。先 `game_get_entity` 确认是制造台/熔炉/化工厂/研究站等生产建筑及当前配方。
- 行为/注意：模拟 UI“重置配方”，会先把机器内原料/产物退回背包再切配方；撤销只恢复配方，不把退回物塞回机器。改后立刻 `game_get_entity` 读 `assembler.recipeId/status` 验证。MOD 新增配方是否可被游戏原生逻辑接受还取决于其配方类型/解锁状态，失败时看返回错误，不要盲目重复写。

#### `game_set_assembler_batch` — 批量改配方

- 参数：`selections` 必填数组 1–20 项；每项 `{buildingId:int, recipeId:int}`；同一个 `buildingId` 不能重复；`0` 仍表示清空。
- 调用：`!tool game_set_assembler_batch {"selections":[{"buildingId":6,"recipeId":1},{"buildingId":7,"recipeId":1}]}`
- 行为/注意：每台先退回库存再切配方；任何一台预检失败整批不执行；只弹一次确认、只压一层撤销。先逐台读状态并保存列表，失败后可逐台核对是否全未执行。

#### `game_storage_set_filter` — 设置存储过滤

- 参数：`buildingId` 必填存储建筑 entityId（箱子/储液罐/物流站仓储）；`itemId` 必填整数物品 id，`0` 清除过滤器。
- 调用：`!tool game_storage_set_filter {"buildingId":73,"itemId":1101}`、清空 `{"buildingId":73,"itemId":0}`。
- 注意：已占用且物品不同的格子跳过、不替换物品；返回里核对实际生效格。

#### `game_storage_set_limit` — 设置存储上限

- 参数：`buildingId` 必填存储建筑 entityId；`limit` 必填整数 = **允许使用的格数**，范围 0..总格数，不是禁止格数。
- 调用：`!tool game_storage_set_limit {"buildingId":73,"limit":4}`。改完用 `game_get_entity` 看 `storage` 段容量/可用格。

#### `game_storage_move` — 两台存储间移库

- 参数：`sourceId`、`targetId` 必填整数存储建筑 entityId；`itemId` 必填整数物品 id；`count` 必填整数要移动数量。
- 调用：`!tool game_storage_move {"sourceId":73,"targetId":74,"itemId":1101,"count":50}`
- 注意：先预检目标容量/过滤器，目标放不下时整笔不执行；源库存不足时移动可用部分并返回 `remaining`。要按返回实际核对源/目标，别只看“已调用”。

#### `game_storage_deposit` — 背包存入存储

- 参数：`buildingId` 必填存储建筑 entityId；`itemId` 必填整数物品 id；`count` 必填整数存入数量。
- 调用：`!tool game_storage_deposit {"buildingId":73,"itemId":1101,"count":50}`。
- 注意：从背包拿出来放进箱子/罐/物流站仓储；存储满时只放入能放下的，剩余退回背包。

#### `game_storage_withdraw` — 从存储取到背包

- 参数：`buildingId` 必填存储建筑 entityId；`itemId` 必填整数；`count` 必填整数。
- 调用：`!tool game_storage_withdraw {"buildingId":73,"itemId":1101,"count":50}`。
- 注意：背包满时只取能放下的，剩余留在存储；用 `game_get_player`/`game_get_entity` 核对。

#### `game_feed_input` — 直接投料

- 参数：`buildingId` 必填生产建筑 entityId；`itemId` 必填整数配方所需原料物品 id；`count` 必填整数，最多 500，至少 1。
- 调用：`!tool game_feed_input {"buildingId":6,"itemId":1001,"count":10}`。
- 注意：从背包直接进该机器输入缓冲，不经过分拣器/传送带；只接受当前配方需要的物品。这是绕过物流链的调试注料，不是验证供料产线的替代；验证后读 `assembler.inputs`。

#### `game_take_output` — 取出已产成品

- 参数：`buildingId` 必填生产建筑 entityId。
- 调用：`!tool game_take_output {"buildingId":6}`。
- 注意：只取当前已产出的成品，保留配方；背包满时只取能放下的部分并返回剩余。它被登记为不可撤销/不进撤销栈；先确认目标，再读背包与机器输出。

#### `game_todo_add` — 新增原生游戏目标

- 参数：`group?` 字符串分组名，默认 `"游戏目标"`；`goals` 必填数组，每项 `{templateId:int 必填, title?:string 可选显示名默认模板名, params?:number[] 覆盖原生 DeterminatorParams, itemId?:int 当模板 param0 为物品 id 时用, count?:int 当 param1 为目标数量时用}`。
- 先用 `!tool game_todo_templates {}` 查真实模板 id/默认 params；示例：`!tool game_todo_add {"group":"MOD调试","goals":[{"templateId":1,"title":"示例目标"}]}`（`1` 只是示例，实际调用需换成模板查询得到的真实 id）。
- 注意：目标判定复用原生 `GoalDeterminator`；不要编造 templateId。创建后用 `game_todo_list` 看新目标/进度。

#### `game_todo_remove` — 删除 AI 创建的原生目标

- 参数：`groupId?` 整数删整组；`goalId?` 整数删单个子目标；至少给一个实际存在的 id。
- 调用：先 `!tool game_todo_list {}`，再 `!tool game_todo_remove {"goalId":<实际id>}` 或 `{"groupId":<实际id>}`。
- 注意：只管理 AI/调试创建的目标；不要拿它删 `game_todo_write` 的轮内待办（用新的 `game_todo_write` 替换列表）。两者 id 命名空间不同。

### 5.3 游戏目标与方位辅助

#### `game_todo_templates`（risk 0）

- 无参数。`!tool game_todo_templates {}`。返回原生 `GoalProto` 模板 id、名称、判断器、等级、父分组、默认参数；它是 `game_todo_add` 的前置查询。

#### `game_todo_list`（risk 0）

- 无参数。`!tool game_todo_list {}`。读 AI 创建的原生目标、当前值/目标值/阶段，以及 `todo=true` 的轮内待办；`goalPanelOff=true` 表示目标面板被关闭（玩家在目标面板设置改为“关键节点”或“事无巨细”才显示），不是没有目标。

#### `game_todo_write`（risk 0，仅本轮面板）

- 参数：`todos` 必填数组（实现上限 20 条）；每项 `{content:string 必填一句话, status:"pending"|"in_progress"|"completed" 必填}`。`content` 去首尾空白后非空、不超过 200 字、不能含换行、整份列表不能有重复文案。
- 调用：`!tool game_todo_write {"todos":[{"content":"检查供电","status":"in_progress"},{"content":"复测配方产出","status":"pending"}]}`
- 行为：写/替换游戏左侧“游戏目标”面板第一组“AI 待办”；每次整份替换，`{"todos":[]}` 清空；completed 打勾划线。值只在当前 AI 轮内有效，轮结束 sidecar 自动撤掉；`!tool` 直调只是调试这个面板，**不落存档、不驱动任务系统**。运行时按 risk 0 登记，不弹写确认；不要把它当持久化任务存储，也别用它替代 `game_todo_add/remove` 管理原生目标。

#### `game_tether_list`（risk 0）

- 无参数。`!tool game_tether_list {}`。列当前方位指示：行星/建筑/矿脉及名称；只读。与 `game_tether_add/clear` 配对，不是 `game_get_entity` 的 ID 来源。

## 6. 第三方 MOD：列表、配置与动作适配

前置：在游戏里打开 IcarusII 设置 → 工具 → mod 页签，至少开启一个第三方插件。未开启时 `mods_list` 等不注册；插件的加载失败/启用状态不应靠 MCP/桥外猜测。独立策略文件：`<游戏目录>\BepInEx\config\icarus-ii\mods.json`（`mods` 下每 GUID 的 `enabled`、默认 `permission:"limited"`），通常由设置页维护。

### 6.1 发现工具

#### `mods_list`（risk 0，需已开启其他 mod）

- 参数：无。调用：`!tool mods_list {}`
- 返回：除 IcarusII 外当前已启用的 BepInEx 插件：GUID、短 id、名称、版本、程序集、`configCount`、`loadFailed`、`adapter` 状态（`none` 表示只有配置可读，没有动作适配）。`loadFailed=true` 只报告，不尝试读写其配置。

#### `mods_api_list`（risk 0）

- 参数：`guid` 必填字符串，来自 `mods_list` 的 GUID（不是显示名）。
- 调用：`!tool mods_api_list {"guid":"com.example.mymod"}`
- 返回：该插件程序集里可 bind 的 public static 方法（类型/方法/参数/返回），附 `uiTexts`（插件窗口文字）与 `configHints`（配置说明）。只读元数据，不执行代码。`uiTexts` 为空可先打开该 mod 窗口再查；方法名只是线索，不能猜测语义、参数类型或虚构方法。

### 6.2 给第三方 MOD 建/删动作适配器

#### `mods_adapter_create`（risk 2）

- 参数：`guid` 必填 GUID；`replace?` 布尔，默认 false；`tools` 必填数组 1–12 个：
  - `name` 必填短名，只允许小写字母/数字/下划线；最终注册名是 `mod_<id>_<name>`。
  - `title?`、`description?`、`timeoutMs?`（整数 500–30000）。
  - `parameters?` 标准 JSON Schema 对象，供工具入参校验；类型只能写 `integer/number/boolean/string/array/object`，不要写 `int/bool/float` 等别名。
  - `invoke` 必填 `{type:string 程序集类型全名, method:string 公开静态方法名, args?:array 参数映射}`；`undo?` 可选同结构。
- 约束：只绑公开静态方法；支持的基础参数类型 int/long/float/double/bool/string/enum，不绑对象/委托；先 `mods_api_list` 拿真实签名，控制在 1–3 个、优先只读/可逆。创建写入 `<游戏目录>\BepInEx\config\icarus-ii\bridge\<guid>.json` 并热载，下轮可用。空参数的只读动作最小骨架（自行替换真实类型/方法/GUID，不能原样执行）：

```json
{"guid":"com.example.mymod","replace":false,"tools":[{"name":"dump_state","title":"导出MOD状态","description":"只读导出当前状态","invoke":{"type":"MyMod.DebugApi","method":"DumpState"}}]}
```

- 调用：`!tool mods_adapter_create <上述真实JSON>`。带 `args` 的映射格式以 `mods_api_list`/manifest 规范为准；没把握不要创建，先查 API。创建后 `!tools` 应出现对应 `mod_*`，`mods_list.adapter` 可查来源/数量。

#### `mods_adapter_delete`（risk 2）

- 参数：`guid` 必填字符串。调用：`!tool mods_adapter_delete {"guid":"com.example.mymod"}`。
- 只删 `config/icarus-ii/bridge` 下该适配器并热载；随包/内置适配器不受影响。删除后动作工具消失，配置工具仍可用。

### 6.3 每插件动态配置工具 `mod_<id>_config`

对已启用且 `configCount>0` 的插件，sidecar 自动生成一个工具，名字在前缀 `mod_` 后是插件**短 id**、后缀 `_config`（准确名字从 `!tools` 查，不是拿 GUID 直接拼）。底层处理名 `mods_config_list/get/set` 不是独立顶层工具；直调解包工具即可。三个动作共用同一参数表：

| 字段 | 类型 | list | get | set |
|---|---|---|---|---|
| `action` | `"list"｜"get"｜"set"`，必填 | 分页列配置 | 读单项 | 写单项 |
| `section` | 字符串，可选 | 可按分组过滤 | 可选；建议给准确分组 | **必填** |
| `key` | 字符串 | — | **必填** | **必填** |
| `value` | 字符串/数字/布尔 | — | — | **必填**，即使为 `false`/`0` 也要显式提供；按该配置项类型解析 |
| `offset` | 整数 ≥0 | 起点，默认 0 | — | — |
| `limit` | 整数 1–200 | 每页条数，默认 50 | — | — |

```text
!tool mod_example_config {"action":"list","section":"General","offset":0,"limit":50}
!tool mod_example_config {"action":"get","section":"General","key":"EnableSomething"}
!tool mod_example_config {"action":"set","section":"General","key":"EnableSomething","value":false}
```

- `list` 返回该插件 `guid,name,entries,total,offset,limit,truncated`；条目包含配置说明/当前值等，读原作者写的 `description` 判断含义。
- `get` 返回当前条目；`set` 返回 `guid,section,key,old,value,changed,display`。同值不落盘（`changed=false`）；成功会触发 BepInEx 配置更新回调，但不少 MOD 只在启动读值，仍要重启游戏才按新值运行。类型无法解析会报错，不要拿字符串硬塞枚举/数字。
- `set` 由 sidecar 以 risk 1 发起并按该 MOD 的独立权限确认：默认 `limited` 可直接写该 MOD 配置；要完全无人值守也确认该 mod 权限；不要为了调一个数值把全局档随意切走。配置工具只能改已有 `ConfigEntry`，新增/删除配置项不在范围内；带 manifest 的动作工具同样由该 MOD 权限约束，名字为 `mod_<id>_<action>`，具体入参见 `!tools`/适配器 manifest。

## 7. UI 与脚本自动化

### 7.1 `ui_snapshot`（risk 0）— uGUI 可交互控件快照

- 参数：`filter?` 字符串，按显示文字或层级路径过滤，不区分大小写；`includeHidden?` 布尔，包含未激活节点，默认 false。
- 调用：`!tool ui_snapshot {"filter":"建筑"}`、`!tool ui_snapshot {}`
- 返回：`controls` 数组、`count`、`display`。控件含 `path`（层级路径带 `#序号`，唯一标识）、`type`（如 Button/InputField/Toggle）、`label`（显示文字/名）、`interactable`、`active`，Toggle/InputField 还带值。实测摘录：

```json
{"controls":[{"path":"/IcarusIICanvas/Panel#0/chat-index#1/.../new-conversation#1","type":"Button","label":"new-conversation","interactable":true,"active":true}],"count":54,"display":"列出 54 个可交互控件"}
```

- 限制：只列当前可见、可交互的 **uGUI Selectable 系**控件；自绘/OnGUI 窗口、Burst/ComputeBuffer 绘制格子、不是 Selectable 的自定义控件不会出现。实测 IcarusII 自己的聊天窗可枚举；`UITechNode.button` 之类 `UIButton : MonoBehaviour` 技术树节点不在其中。找不到不能证明界面没打开；用 `icarus-ctl -Mode shot`/`dev-loop -Mode shot -Foreground` 看实际画面，或调用专用 `game_open_panel` 等工具。
- 控件快照是只读；UI 动画/切页后 path 可能变化，每次点击前用新快照。

### 7.2 `ui_click`（risk 2）— 合成点击控件

- 参数：`path` 必填字符串，必须原样传 `ui_snapshot` 返回的完整路径（含 `#序号`）。
- 调用：先快照定位，再 `!tool ui_click {"path":"<刚返回的完整path>"}`，随后再调 `!tool ui_snapshot {}`（或同一 `filter`）对比控件/值变化。
- 只点快照里存在且 `interactable=true` 的控件；它派发 uGUI `PointerClick`，**不是**物理鼠标移动：不触发真实 hover/拖拽/碰撞相关流程，语义未知且不可撤销。返回 `path/label/display` 只是“已派发”，不等于 UI 实际完成；无变化要如实判失败。控件乱序/自绘界面不要硬编码单次快照 path。
- 对真实指针悬停/拖拽/自绘窗口：用 `icarus-ctl -Mode click -X -Y` 或 `dev-loop -Mode click`，并截图前后对比。CUA 的 window-message 鼠标移动不触发 Unity 悬停；`icarus-ctl` 的 Win32 系统输入/真实指针才会。

### 7.3 `run_script`（risk 1）— 沙箱 JavaScript 批处理

- 参数：`code` 必填字符串脚本正文（非空、有长度上限）；`timeoutMs?` 整数 100–120000，默认 30000；`maxCalls?` 整数 1–10000，默认 100。
- DSL：`dsp.call(工具名, 参数对象)` **同步**返回 JSON 字符串（需 `JSON.parse`）；`console.log(...)` 收集到 `logs`；脚本最后必须 `return` 可 JSON 序列化值。没有 `fs/net/process/require`；不要用 `Date.now/Math.random`（结果不确定），不要把 `dsp.call` 放进 `try/catch`（调用挂起靠异常实现，吞掉会报错）；需要处理结果就在调用后解析返回对象。
- 纯读示例（隔离 sidecar 实测 `ok:true`，返回 `value.answer=42`、`logs:["sandbox-ok"]`、`calls:0`、`limits:{timeoutMs,maxCalls}`，不触游戏状态）：

```javascript
const k = 6 * 7;
console.log("sandbox-ok");
return {answer: k};
```

- 调用游戏工具的只读批量示例：

```javascript
const ids = [6, 7, 8];
const rows = [];
for (const id of ids) {
  const r = JSON.parse(dsp.call("game_get_entity", {entityId: id, fields: ["assembler"]}));
  rows.push({id, ok: r.ok, status: r.ok ? r.data.assembler.status : r.error});
}
return rows;
```

- 含写操作：写调用必须**字面量** `dsp.call("game_set_recipe", {buildingId: 6, recipeId: 1})` 等，工具名不能用变量拼；整段脚本执行前只确认一次，确认后最多 10000 次写调用；仍受 `maxCalls` 和时间预算。动态拼写写工具名/未出现在确认卡里的写名会被拒绝。`limited` 下会等待一次脚本级确认，`takeover` 自动同意；因此含写脚本无人值守同样只在测试档。
- 传参：用 PowerShell 的 `@{}` + `ConvertTo-Json -Compress` 生成含换行的 `code` 字符串写 UTF-8 无 BOM 文件，走 `-ArgsFile`：

```powershell
$code = @'
const ids = [6, 7, 8];
const out = [];
for (const id of ids) {
  const r = JSON.parse(dsp.call("game_get_entity", {entityId: id, fields: ["assembler"]}));
  out.push({id, ok: r.ok, status: r.ok ? r.data.assembler.status : r.error});
}
return out;
'@
$argsFile = Join-Path $tmp 'run-read.json'
$payload = @{code = $code; timeoutMs = 30000; maxCalls = 100} | ConvertTo-Json -Compress
[IO.File]::WriteAllText($argsFile, $payload, [Text.UTF8Encoding]::new($false))
powershell -NoProfile -ExecutionPolicy Bypass -File $ctl -Mode tool -Name run_script -ArgsFile $argsFile -WaitMs 5000
```

- 单次查询直接用对应工具；只有批量/循环/聚合才值得上脚本。写脚本返回里 `calls` 是实际总调用数，`ok:true` 仅代表脚本正常返回，逐项业务失败仍在各行结果里。

### 7.4 AI 对话工具 `ask_user`

`ask_user` 只由模型在对话中用来向玩家弹带选项的问题（一次最多 8 题、每题最多 4 选项、`allowMultiple` 可多选、可自定义输入，等待最长约 10 分钟）。需要人工点选，**不适合 `!tool` 批处理/无人值守**；调试写入确认应通过权限档设计而不是尝试用 `ask_user` 绕过。

## 8. 知识、Wiki 与蓝图工具（辅助资料，不是存档调试主路径）

这些也是 IcarusII 注册的本地/sidecar 工具，可用 `!tool` 调，但主要给游戏内 AI 查配方/机制/蓝图或产线规划。`kb_*` 需要先进入存档，sidecar 从游戏导出原型建立知识库（通常约 1 秒）；未建立会返回 `kb_unavailable`。`wiki_*`、`blueprint_search/info/save` 需要网络，失败看 `warnings/error` 不应当成功。结果引用遵守来源署名/许可；查 MOD 自己的私有实现应读源码，不要把本体知识库当 MOD 数值来源。

### 8.1 知识库 6 项

#### `kb_search`（risk 0）

- 参数：`query` 必填字符串（名称、数字 id 或 SID，如 `"量子芯片"`/`"1201"`/`"coil"`）；`kinds?` 字符串数组过滤，可用 `item/recipe/tech/model/vein/signal/tip/tutorial/milestone/goal/prompt/glossary/achievement/journal` 等；`limit?` 整数 1–30，默认 8；`spoiler?` `none` 只要无剧透/`low` 默认/`story` 含剧情教程。
- 调用：`!tool kb_search {"query":"铁块","kinds":["item","recipe"],"limit":8}`
- 返回搜索命中（kind/id/名称等）；之后用 `kb_get` 取完整条目或 `kb_recipe_tree` 展开。

#### `kb_get`（risk 0）

- 参数：`kind` 必填类别（`item/recipe/tech/model/vein/signal/tip/tutorial/...`，用 `kb_search` 返回的 kind）；`idOrName` 必填数字 id、名称或 SID。
- 调用：`!tool kb_get {"kind":"item","idOrName":"铁块"}`。按精确类别+标识读本体条目完整字段。

#### `kb_recipe_tree`（risk 0）

- 参数：`item` 必填物品名/id/SID；`amount?` 数字 >0 目标数量默认 1；`rate?` 数字 >0 目标每分钟产量，给出时**忽略 amount**；`depth?` 整数 1–16 默认 8；`recipeId?` 整数指定根物品的替代配方；`from?` `ore`（默认从原矿）/`smelted`（从冶炼产物）/指定物品名或 id 作为起点。
- 调用：`!tool kb_recipe_tree {"item":"铁块","rate":60}`、`{"item":"铁块","amount":10,"from":"ore"}`
- 返回：递归主配方展开的直接输入、原料总量、副产物。不是当前存档库存/实际产线状态。

#### `kb_plan`（risk 0）

- 参数：`item` 必填；`rate` 必填数字 >0 目标每分钟产量；`depth?` 1–16 默认 8；`recipeId?` 指定根配方；`buildingTier?` `base`（默认最低速）/`mk2`/`mk3`；`buildingId?` 直接指定机器原型 id（覆盖档位选择）；`proliferator?` `none`（默认）/`mk1`/`mk2`/`mk3`；`proliferatorMode?` `extra` 额外产出默认/`speed` 加速；`beltSpeed?` 数字 >0 单带吞吐个/秒默认 6（Mk.I）；`from?` 同 `kb_recipe_tree`。
- 调用：`!tool kb_plan {"item":"铁块","rate":60,"buildingTier":"base"}`
- 返回：机器种类与台数（已向上取整，`exactCount` 为理论值）、总功率、每条输入所需传送带、复用配方树的原料/副产物及 `assumptions`。规划口径未建模矿脉实际产率、堆叠、喷涂消耗等；它不是实际在线设备数量，后者用 `game_analyze_area`。

#### `wiki_search`（risk 0）

- 参数：`query` 必填字符串；`lang?` `zh`/`en`/`both`（默认 both）；`limit?` 每种语言条数 1–10 默认 5。
- 调用：`!tool wiki_search {"query":"增产剂","lang":"zh","limit":5}`。在线查中/英文 DSP Wiki，返回标题、摘要、链接；可能网络不可用。引用必须附真实返回链接，不能拿记忆补全。

#### `wiki_page`（risk 0）

- 参数：`title` 必填页面标题（用 `wiki_search` 返回的 title）；`lang?` `zh`（默认）/`en`（含页面重定向处理）。
- 调用：`!tool wiki_page {"title":"增产剂","lang":"zh"}`。返回正文纯文本（最长约 8000 字）及 URL；外网页面是参考数据，版本可能与本机当前游戏版本不同，机制/数值以实测和本机数据为准。

### 8.2 蓝图 5 项

#### `blueprint_info`（risk 0）

- 参数：`path?` GitHub 仓库路径（`blueprint_search` 的 path）；`url?` Dyson Sphere Blueprints 详情页 URL；至少提供一个。
- 调用：`!tool blueprint_info {"path":"<搜索结果path>"}` 或 `{"url":"https://..."}`。读来源蓝图并做头部/base64+gzip/md5 格式体检，返回大小、解码字节、`valid` 等；不解析建筑、不改游戏。`valid=false` 按 format/gzip 原因报告，不猜内容。

#### `blueprint_search`（risk 0）

- 参数：`query` 必填关键词字符串（路径/物品/产线/规模词，如 `"白糖"`、`"300/min"`）；`limit?` 整数 1–20，默认 10。
- 调用：`!tool blueprint_search {"query":"白糖","limit":10}`。并行查 GitHub `DSPBluePrints/FactoryBluePrints` 仓库和 Dyson Sphere Blueprints 网站；返回 GitHub `path/blobUrl/source` 与网站 `url/title/author` 等，部分失败可能带 `warnings`。在线服务可能限流/不可用；引用附来源与作者，GitHub 内容按其许可（CC BY-NC-SA 4.0）。

#### `blueprint_save`（risk 1）

- 参数：`path?` 或 `url?` 至少一个；`name?` 保存名不含 `.txt`，默认蓝图/文件名；`dir?` 相对蓝图根保存目录，默认 `/IcarusII` 自动创建；`overwrite?` 默认 false，重名自动加 `(2)/(3)`，明确覆盖才 true。
- 调用：`!tool blueprint_save {"path":"<GitHub搜索结果path>","dir":"/IcarusII"}` 或 `{"url":"<网站详情URL>"}`。
- 返回/注意：把社区蓝图下载保存到游戏蓝图目录，不粘贴/不自动建造；保存后再开蓝图界面使用。来源版权归原作者，保留链接/署名，不再分发超出许可。

#### `blueprint_generate`（risk 1）

- 参数：`item` 必填物品名或 id；`rate` 必填数字目标每分钟产量 >0；`buildingTier?` `base` 默认最低速/`mk2`/`mk3`；`beltType?` 整数 0–2 默认 2（蓝带）；`insertType?` 整数 0–3 默认 2（极速）；`rows?` 1–8 默认 1（超宽自动加行）；`supply?` `belt` 默认走原料标签/`station` 行首物流站接出料带（最多 3 种原料）；`layout?` `auto` 默认单总线放不下先试工厂布局再拆张/`bus` 只用单条混带/`factory` 分模块物流站供货整线一张图；`stackSize?` 1–4 集装堆叠默认 1；`depth?` 配方展开 1–16 默认 8；`from?` `ore` 默认原矿/`smelted` 从冶炼产物/指定物品名或 id 起；`dir?` 相对蓝图根保存目录默认 `/IcarusII`；`name?` 文件名；`author?` 作者默认“自动生成”；`version?` 版本默认当前游戏版本；`attributes?` 蓝图属性字符串；`description?` 简介。
- 调用：`!tool blueprint_generate {"item":"铁块","rate":60}`、`!tool blueprint_generate {"item":"铁块","rate":60,"buildingTier":"mk2","beltType":2,"insertType":2,"rows":2,"layout":"auto"}`
- 返回/注意：按知识库真实本体配方从起点生成机器+传送带+分拣器+连接槽位并保存游戏蓝图文件；需要先进存档等 KB 建立。是自动生成设计/文件，不是当前工厂状态，也不会自动建成；生成后需玩家在游戏内粘贴验证。若 `kb_unavailable` 或布局错误，先确认 KB/参数，不要把生成文件存在当游戏验收通过。

#### `blueprint_fs`（risk 1）— 受限蓝图文件操作

- 参数：`op` 必填：`pwd/cd/ls/cat/mkdir/write/rm/rmdir`；`path?` 虚拟路径，相对当前目录或以 `/` 开头的蓝图根目录；`content?` `op=write` 时的蓝图 `.txt` 原文；`recursive?` ls 递归/rmdir 递归，默认 false；`confirm?` boolean，`rm/rmdir` **必须传 true**；`overwrite?` write 是否覆盖同名文件默认 false；`raw?` cat 是否回蓝图原文默认 false（只回元数据）；`details?` ls 是否解析 `.txt` 元数据默认 false；`limit?` ls 最多条目 1–1000，默认 200。
- 示例：`!tool blueprint_fs {"op":"pwd"}`；`{"op":"ls","path":"/IcarusII","details":true,"limit":50}`；`{"op":"cd","path":"/IcarusII"}`；`{"op":"cat","path":"/IcarusII/name.txt","raw":true}`；`{"op":"mkdir","path":"/IcarusII/debug"}`；`{"op":"write","path":"/IcarusII/debug/note.txt","content":"..."}`；`{"op":"rm","path":"/IcarusII/debug/note.txt","confirm":true}`。
- 注意：只能在游戏蓝图根目录沙箱内操作，不能访问根外；`write/rm/rmdir` 是真文件写入/删除，`confirm:true` 是工具参数不是二次询问；在 `takeover`/该档自动放行下会直接删。只清理自己创建的测试蓝图；有共有/生成蓝图时不要递归删除。


## 9. 给 MOD 开发者的组合用法

### 9.1 定位一栋“不工作”的 MOD/原版建筑

```text
!tool game_get_entities {"protoName":"制造台","limit":10}
!tool game_get_entity {"entityId":6,"fields":["core","assembler"]}
!tool game_get_entity {"entityId":6,"fields":["components"]}
```

先用列表确认 id、类型和配方；详情里先看 `available/stale`，再看 `assembler.status`、输入输出槽库存与需求、`power` 供电满足/功率。通用详情不足时取 `components` 看原始组件池字段；仍不足时是明确信号：MOD 专属状态未暴露，要么加只读诊断接口/配置，要么在 MOD 侧把内部状态放进 `game_get_entity` 的 JSON。已有范例：`DSP-MolecularHub\Common\IcarusInject.cs` 用反射/postfix 往 `IcarusII.Game.Tools.EntityTool.BuildData` 私有静态方法返回结果中加 `molecularHub`；必须容忍 IcarusII 未安装、私有成员随版本变化而跳过，不要把它当稳定公开 ABI。

### 9.2 改配方 → 读回验证 → 撤销的边界

仅在一次性测试档、已允许 risk2 写的条件下：

```text
!tool game_get_entity {"entityId":6,"fields":["assembler"]}
!tool game_set_recipe {"buildingId":6,"recipeId":1}
!tool game_get_entity {"entityId":6,"fields":["assembler"]}
!tool game_undo_last_write {}
!tool game_get_entity {"entityId":6,"fields":["assembler"]}
```

这里的 `1` 是示例配方 id，务必换成当前版本真实配方。验证点是改后的 `assembler.recipeId`/配方名与运行状态，而不是只看日志打印完成；撤销后确认配方字段恢复，但机器原料是否被退回背包是另一个状态，不能断言“完全回到调用前”。批量最多 20 台、任何预检失败整批不动；批量写前先备份存档。

### 9.3 仓储/物品：每步读回

先用 `game_get_entity` 的 `storage` 段/`game_get_player` 背包取得真实存储实例 entityId、物品 id、容量/过滤，再调用 `game_storage_set_filter/set_limit/move/deposit/withdraw` 或 `game_feed_input/take_output`。返回里的 `remaining`/实际移动量才是结果；满仓、过滤器不匹配、源不足都可能只用部分或整笔拒绝。不要拿“调用完成”替代核对源、目标、背包三个位置。

### 9.4 UI 验收双通道

- MOD 原生或克隆出的标准 Button/InputField/Toggle，可 `ui_snapshot` 查路径/label/互动状态 → `ui_click` → 再快照并读底层 `game_*` 验证持久化。
- 自绘合成器窗口/ComputeBuffer 格子、科技树节点、拖拽、悬停提示、复杂滚动：先 `icarus-ctl -Mode shot -Out ...`（或 dev-loop -Foreground）确认真实画面；用 `icarus-ctl -Mode click -X -Y` 的真实指针点击；截图前后与 `game_get_entity` 数据交叉验证。需要真实拖动、按住 W/A/S/D 平移或滚轮时，`icarus-ctl` 的单次 `click/key` 不够，要用能持续按住键/滚动真实指针的方式并让游戏保持前台。提醒：合成窗口等可能不对 `ui_snapshot` 暴露，不能把控件树为空当界面未显示；也不能把 `ui_click` 返回“已点击”当逻辑成功。

### 9.5 第三方 MOD 配置排查

1. `!tools` 是否出现 `mod_<id>_config`？没有则先在 IcarusII 设置 → 工具 → mod 开启该 MOD，或该插件启动太晚没有生成配置工具/加载失败。
2. `!tool mods_list {}` 看 GUID/id、`loadFailed`、`adapter`，`!tool mod_<id>_config {"action":"list","limit":200}` 看配置说明/当前值。
3. `get` 核对精确 `section/key`；`set` 按配置项类型给字符串/数字/布尔，看返回 `old/value/changed`。同值不改；需要重启才生效的 MOD 不要误判“设置工具无效”。
4. 动作不是配置项：有 manifest 的自定义动作工具直接看 `!tools`；没有 manifest 的才用 `mods_api_list` 找真实静态方法，再考虑 `mods_adapter_create`。优先把 MOD 开关/调试参数做成 `ConfigEntry`，比临时生成绑定工具更稳定、可回滚。

### 9.6 无人值守回归的最小闭环

```powershell
# 前置：一致性测试档；cfg 按任务需要设 limited 或测试用 takeover，改后已重启
powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode up -RequireSave
powershell -NoProfile -ExecutionPolicy Bypass -File tools\icarus-ctl.ps1 -Mode status

# 逐条执行：读 -> 写（仅测试档） -> 读回验证；每条按 §1 用 ArgsFile 传参
powershell -NoProfile -ExecutionPolicy Bypass -File $ctl -Mode tool -Name game_get_overview -ArgsJson "{}" -WaitMs 4000 -Out (Join-Path $tmp 'overview.png')

# 回归工具包自身；Icarus 具体 MOD 行为按自己的验收命令/截图/读回
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-all.ps1 -RequireLive

# 正常收尾：权限降回 limited；-Writes off；优雅退出
powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode down
```

`-WaitMs` 不是工具超时保证：界面卡顿/确认弹窗可能使截图时结果尚未返回。确定性读一般短等待够用，批量脚本、蓝图生成、AI `talk` 要加长并看日志 `[tool] 完成`/实际截图。自动化回归前备份测试存档；`takeover` 写错就是真实改档，`game_undo_last_write` 只有一层且不是完整回滚。
