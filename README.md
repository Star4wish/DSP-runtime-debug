# DSP runtime-debug

戴森球计划（Dyson Sphere Program）**运行时在线调试工具**（**v1.1.0**，33 个 MCP 工具 + 6 个资源）：在游戏运行时让 MCP 客户端（Claude Code、Codex 等）**纯后台无焦点**读取真实游戏状态、枚举/自动读写测试存档、排查 Harmony 补丁与异常，并在受控开关下执行暂停、单步推进、切窗口模式等调试动作。

- **`DspBridge`**：游戏内 BepInEx 5 插件（`net472`，单 DLL 零第三方依赖），只监听本机回环 HTTP（`127.0.0.1:17890`），内置 Harmony 后台保活（失焦不暂停、可选失焦静音）、无焦点窗口化/置底/移屏、存档枚举/自动读档/前缀白名单测试存档、IcarusII 只读工具核心与 MOD 诊断工具。
- **`DspMcpBridge`**：独立进程的 MCP 服务端（`net10.0`，stdio JSON-RPC，ModelContextProtocol 2.2.0），把桥接接口包装成 33 个 MCP 工具与 6 个 `dsp://` 资源。
- 游戏未启动、未进存档或上游返回异常数据时，工具返回可读的业务错误，不破坏 MCP 协议；token 不进入给模型的文本。

本仓库只跟踪**源码、脚本与文档**。二进制、SDK、NuGet 缓存、游戏引用程序集和本机生成的配置均由 `.gitignore` 排除。

## 目录

| 路径 | 说明 |
|---|---|
| `DspBridge/` | 游戏内插件源码（BepInEx 5，零第三方依赖） |
| `DspMcpBridge/` | MCP 服务端源码（ModelContextProtocol 2.2.0） |
| `tools/` | 启动、安装、验证与维护脚本 |
| `game-side-patch/` | 游戏侧二进制来源与安装说明（模板在仓库，二进制不入库） |
| `docs/` | 详细使用说明、依赖与构建、踩坑排查、IcarusII 集成 |
| `DspBridge/README.md` / `DspMcpBridge/README.md` | 两个组件的接口与实现要点 |

## 使用方式一：下载精简运行包（只需安装 .NET 10 Runtime，无需 SDK）

面向只想使用在线调试的用户：到本仓库 **Releases** 页面下载 `DSP-runtime-debug-v1.1.0-win-x64.zip` 解压即可。包内已包含预编译的 `DspMcpBridge`（含全部 NuGet 运行依赖）与 `game-side-patch`（Doorstop 3.4.0 + BepInEx 5.4.17 核心 + `DspBridge.dll`）以及全套运行/安装/验证脚本。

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

## 新增能力（v1.1.0 + Phase 1 后台无焦点与自动存读档）

- **后台常驻保活**：Harmony Postfix 接管 `DSPGame.DetermineProgramStateInBackground`，配置 `[Bridge] KeepRunningInBackground = true` 时即使游戏设置开启“后台暂停”，失焦后主线程也持续响应 MCP/HTTP；`MuteInBackground = true` 可在失焦时自动静音。
- **进程内无焦点窗口控制**：`dsp_set_window_mode`（`windowed` / `offscreen` / `background` / `show` / `fullscreen`），使用 `SWP_NOACTIVATE` 置底或移出虚拟桌面左侧，替代抢焦点的 `Alt+Enter`。
- **存档枚举与自动读档**：`dsp_list_saves`（L0 只读，按 `saveTimeUtc` 识别真正最新存档，排除 `_autosave_tmp`）与 `dsp_load_save`（L1，支持 `$latest` / `$continue` / 显式存档名、`discardCurrent=true` 不覆盖 `_lastexit_`）。
- **受限测试存档**：`dsp_save_game`（L1，仅存档内可用，拒绝主菜单 Demo 态；硬拒绝原版保留档名；强制 `[Bridge] AllowedSavePrefixes` 前缀白名单防止覆盖玩家正式存档）。
- **冷启动免干预进档**：`[Bridge] AutoLoadSave` + `AutoLoadOnce`（或 `tools\dev-loop.ps1 -Mode up -LoadSave latest -Background -RequireSave`）。

## 安全与分享边界

- 游戏内桥接只监听 `127.0.0.1`，使用临时 Bearer token；运行时信息在 `%LOCALAPPDATA%\DSPBridge\runtime.json`，不要提交或发到共享日志。
- L1 写工具（`dsp_set_pause`、`dsp_dev_take_item`、`dsp_step_ticks`、`dsp_load_save`、`dsp_save_game`、`dsp_set_window_mode`）均受游戏侧 `[Bridge] AllowWrites` 总开关（~2s 热加载）门控，默认 `false` 拒绝写入；`dsp_save_game` 额外强制测试前缀白名单与保留档名黑名单。
- `tools/machine.config.ps1`、`.mcp.json`、`MCP-REGISTRATION.txt` 都由 `setup-machine.ps1` 按本机绝对路径生成，已忽略，不要提交。移动目录后请重跑配置脚本。
- 分享给只使用的人时，优先给 **Releases 中的精简运行包**，不要把 `tools\dotnet-sdk`、`tools\nuget-packages`、`tools\refs`、本机日志或缓存打进去；仓库也不接受这些文件的提交。

## 许可

[MIT](LICENSE)
