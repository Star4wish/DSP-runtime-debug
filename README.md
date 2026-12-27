# DSP runtime-debug

戴森球计划（Dyson Sphere Program）**运行时在线调试工具**（**v1.2.0**，43 个 MCP 工具 + 6 个资源）：在游戏运行时让 MCP 客户端（Claude Code、Codex 等）**纯后台无焦点**读取真实游戏状态、离屏截图、检视/点击任意 UGUI（含自定义 MOD 面板）、枚举/自动读写测试存档、结构化配置产线/物流塔/研究队列，并在受控开关下执行暂停、单步推进、切窗口模式等调试动作。

- **`DspBridge`**：游戏内 BepInEx 5 插件（`net472`，单 DLL 零第三方依赖），只监听本机回环 HTTP（`127.0.0.1:17890`），完整覆盖 **Phase 1（后台保活 + 无焦点窗口 + 存读档）+ Phase 2（离屏截图 + 通用 UGUI 自动化）+ Phase 3（结构化产线写工具）**。
- **`DspMcpBridge`**：独立进程的 MCP 服务端（`net10.0`，stdio JSON-RPC，ModelContextProtocol 2.2.0），把桥接接口包装成 **43 个 MCP 工具**与 6 个 `dsp://` 资源。
- 游戏未启动、未进存档或上游返回异常数据时，工具返回可读的业务错误，不破坏 MCP 协议；token 不进入给模型的文本。

本仓库只跟踪**源码、脚本与文档**。二进制、SDK、NuGet 缓存、游戏引用程序集和本机生成的配置均由 `.gitignore` 排除。

## 目录

| 路径 | 说明 |
|---|---|
| `DspBridge/` | 游戏内插件源码（BepInEx 5，零第三方依赖） |
| `DspMcpBridge/` | MCP 服务端源码（ModelContextProtocol 2.2.0） |
| `tools/` | 启动、安装、验证与维护脚本 |
| `game-side-patch/` | 游戏侧二进制来源与安装说明（模板在仓库，二进制不入库） |
| `docs/` | 详细使用说明、依赖与构建、踩坑排查、IcarusII 集成、IcarusII 工具与权限参考 |
| `DspBridge/README.md` / `DspMcpBridge/README.md` | 两个组件的接口与实现要点 |

## 使用方式一：下载精简运行包（只需安装 .NET 10 Runtime，无需 SDK）

面向只想使用在线调试的用户：到本仓库 **Releases** 页面下载 `DSP-runtime-debug-v1.2.0-win-x64.zip` 解压即可。包内已包含预编译的 `DspMcpBridge`（含全部 NuGet 运行依赖）与 `game-side-patch`（Doorstop 3.4.0 + BepInEx 5.4.17 核心 + `DspBridge.dll`）以及全套运行/安装/验证脚本。

**唯一运行前提**：Windows x64，安装 **.NET 10 Runtime**（`Microsoft.NETCore.App 10.x`，[微软官方下载](https://dotnet.microsoft.com/download/dotnet/10.0) 安装 “.NET Runtime 10.0” 即可，不需要安装 SDK）。

```powershell
# 0) 自检：dotnet --list-runtimes 中应有 Microsoft.NETCore.App 10.x
dotnet --list-runtimes

# 1) 在解压目录的根下执行：检测运行时、写本机路径、生成 .mcp.json 与 MCP-REGISTRATION.txt
powershell -NoProfile -ExecutionPolicy Bypass -File tools\setup-machine.ps1

# 2) 安装游戏侧文件（游戏需先关闭；在管理员 PowerShell 中运行）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\install-game-side.ps1
#    或使用 r2modman 的用户：
#    powershell -NoProfile -ExecutionPolicy Bypass -File tools\install-r2modman-profile.ps1

# 3) 不需要游戏的离线 MCP 自检（均应输出 ALL CHECKS PASSED）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp.ps1 -Offline
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp.ps1 -UseCmdLauncher
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp-malformed.ps1

# 4) 一键后台启动并自动读入最新存档（全程无需抢焦点、无需点击）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\dev-loop.ps1 -Mode up -LoadSave latest -Background -RequireSave
```

`setup-machine.ps1` 会自动识别精简布局：只要预编译产物齐全，即使系统没有 SDK，也只做环境检查与客户端路径配置，**不会尝试重新编译或运行 `dotnet run`**。如果游戏不在常见位置，加 `-GameDir "<游戏目录>"`。游戏侧安装、注册方法与实时验证（`tools\verify-live.ps1`、`tools\verify-mcp-live.ps1`）见 `docs/使用说明.md`；如果游戏当前正在运行，不要覆盖安装游戏侧文件。

## 使用方式二：从源码构建（开发者）

完整源码工程仍按原流程构建与验证：

```powershell
# 1) 从本机游戏与 BepInEx 生成编译引用（tools\refs、tools\bepinex-lib 不入库）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\fetch-refs.ps1

# 2) 一次性配置：检查引用与 SDK、编译两个工程、运行离线测试
powershell -NoProfile -ExecutionPolicy Bypass -File tools\setup-machine.ps1 -GameDir "<游戏目录>"

# 3) 全部离线验证（无游戏时自动跳过实测套件）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\test-all.ps1
```

工具链优先使用 `tools\dotnet-sdk\dotnet.exe`（便携 SDK 目录被忽略，可自备）；没有时回退到系统 `PATH` 上的 `dotnet`。在完整源码布局中，缺少编译引用或 SDK 会如实报告，不会静默跳过构建；编译引用齐全且已有预编译产物、但没有 SDK 时，可以自动进入运行时模式（或在配置好引用后使用 `-SkipBuild` 只写本机路径）。

详细要求、构建产物和完整命令见 [`docs/使用说明.md`](docs/使用说明.md) 与 [`docs/依赖与构建.md`](docs/依赖与构建.md)。

## 新增能力（v1.2.0：Phase 1 + Phase 2 + Phase 3 全部落地）

- **Phase 1（后台保活、无焦点窗口与自动存读档）**：
  - Harmony Postfix 接管 `DSPGame.DetermineProgramStateInBackground`（`KeepRunningInBackground` / `MuteInBackground` / `BackgroundOnStartup`）。
  - `dsp_set_window_mode`：进程内 `Screen.SetResolution` + `SWP_NOACTIVATE` 置底或移出虚拟桌面。
  - `dsp_list_saves`（L0，按 `saveTimeUtc` 标记最新有效档）、`dsp_load_save`（L1，`$latest` / `$continue` / 显式档名 + `discardCurrent=true`）、`dsp_save_game`（L1，仅存档内 + 保留名黑名单 + `AllowedSavePrefixes` 前缀白名单）。
  - `[Bridge] AutoLoadSave` + `tools\dev-loop.ps1 -Mode up -LoadSave latest -Background -RequireSave`。
- **Phase 2（后台视觉与通用 UGUI 自动化）**：
  - `dsp_capture_view`（L0）：离屏 `RenderTexture` 3D 截图（支持 `entityId` 俯视并在 `finally` 恢复相机）；可选 `includeUi=true` 走后台 `PrintWindow`（DIB 内存位图，最小化自动回退 `RenderTexture`）。
  - `dsp_ui_inspect`（L0）与 `dsp_ui_action`（L1）：遍历激活 `Canvas`（原版与自定义 MOD 面板），后台无焦点执行 `click` / `set_toggle` / `set_text` / `set_value`。
- **Phase 3（结构化产线写工具，均为 L1 仅存档内）**：
  - `dsp_open_panel`、`dsp_set_inspect`、`dsp_set_recipe`（含旧物料与 `inc` 退回背包）、`dsp_set_storage_filter`、`dsp_set_station_slot`、`dsp_set_research`、`dsp_storage_transfer`（双向且保留 `inc` 守恒）。

## 安全与分享边界

- 游戏内桥接只监听 `127.0.0.1`，使用临时 Bearer token；运行时信息在 `%LOCALAPPDATA%\DSPBridge\runtime.json`，不要提交或发到共享日志。
- 所有 L1 写工具均受游戏侧 `[Bridge] AllowWrites` 总开关（~2s 热加载）门控，默认 `false` 拒绝写入；`dsp_save_game` 额外强制测试前缀白名单与保留档名黑名单。
- `tools/machine.config.ps1`、`.mcp.json`、`MCP-REGISTRATION.txt` 都由 `setup-machine.ps1` 按本机绝对路径生成，已忽略，不要提交。移动目录后请重跑配置脚本。
- 分享给只使用的人时，优先给 **Releases 中的精简运行包**，不要把 `tools\dotnet-sdk`、`tools\nuget-packages`、`tools\refs`、本机日志或缓存打进去；仓库也不接受这些文件的提交。

## 许可

[MIT](LICENSE)
