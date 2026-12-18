# DSP runtime-debug

戴森球计划（Dyson Sphere Program）**运行时在线调试工具**：在游戏运行时让 MCP 客户端（Claude Code、Codex 等）读取真实游戏状态、排查问题，并在受控开关下执行暂停等调试动作。

- **`DspBridge`**：游戏内 BepInEx 插件（`net472`），只监听本机回环 HTTP，提供健康检查、状态快照和受控命令。
- **`DspMcpBridge`**：独立进程的 MCP 服务端（`net10.0`，stdio JSON-RPC），把桥接接口包装成 MCP 工具和资源。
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

## 使用方式一：精简运行包（不需要 .NET SDK）

面向只想使用在线调试的人：把维护者打好的精简运行包解压后，目录里已有预编译的 `DspMcpBridge`（含运行依赖）与 `game-side-patch`（Doorstop 3.4.0 + BepInEx 5.4.17 核心 + `DspBridge.dll`），以及运行脚本。

**运行前提**：Windows x64，系统已有 **.NET 10 运行时**（`Microsoft.NETCore.App 10.x`，.NET Runtime 即可，不必安装 SDK）。

```powershell
# 0) 自检：dotnet --list-runtimes 中应有 Microsoft.NETCore.App 10.x
dotnet --list-runtimes

# 1) 在解压目录的根下执行：检测运行时、写本机路径、生成 .mcp.json 与 MCP-REGISTRATION.txt
powershell -NoProfile -ExecutionPolicy Bypass -File tools\setup-machine.ps1

# 2) 不需要游戏的离线 MCP 自检（均应输出 ALL CHECKS PASSED）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp.ps1 -Offline
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp.ps1 -UseCmdLauncher
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-mcp-malformed.ps1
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

## 安全与分享边界

- 游戏内桥接只监听 `127.0.0.1`，使用临时 Bearer token；运行时信息在 `%LOCALAPPDATA%\DSPBridge\runtime.json`，不要提交或发到共享日志。
- `dsp_set_pause` 是唯一写工具，受游戏侧 `AllowWrites` 开关限制，默认拒绝写入。
- `tools/machine.config.ps1`、`.mcp.json`、`MCP-REGISTRATION.txt` 都由 `setup-machine.ps1` 按本机绝对路径生成，已忽略，不要提交。移动目录后请重跑配置脚本。
- 分享给只使用的人时，优先给**精简运行包**，不要把 `tools\dotnet-sdk`、`tools\nuget-packages`、`tools\refs`、本机日志或缓存打进去；仓库也不接受这些文件的提交。

## 许可

[MIT](LICENSE)
