# UG-Modeling-plugins V2

## 项目导航

UG-Modeling-plugins V2（Runtime `2.0.0` / Plugin `2.0.0`）通过本机 STDIO 连接 AI 客户端，通过 NXOpen 桥接 Siemens NX，实机验证基线为 **NX2506 (`Full`, `2506.0.0.0`)** 与 **UG11 (`UG11Direct`, `11.0.0.33`)**，提供双版本全量对齐的 **48 项** MCP 工具；同时支持 **NX 11 至 NX 2612+** 宽松兼容模式（详见[版本兼容策略](#版本兼容策略nx-11--nx-2612)）。建模对象由用户的任务和当前 NX 工作零件决定；处理 STEP（`.stp` 或 `.step`）模型时，先在 NX 中打开或导入文件，再读取实体和几何并选择合适的建模操作。

| 要做的事 | 入口 |
| --- | --- |
| 在已有 NX 的 Windows 上首装或更新 | [V2 交付包](artifacts/releases/UG-Modeling-plugins-2.0.0-v2.zip) · [GitHub 发布](https://github.com/hcjrcsol123/UG-Modeling-plugins) · [Windows 安装指南](docs/installed-README.md) · [产物索引](artifacts/README.md) |
| 查看功能范围、建模规范与会话合同 | [功能与使用边界](docs/installed-user-guide.md) · [会话接管合同](docs/session/session-epoch-takeover.md) |
| 在 Codex 加载插件和建模规则 | [本地插件安装](docs/installed-README.md#在-codex-中安装本地插件) · [插件清单](plugins/nx-sketch-mcp/plugin.json) · [NX 建模 Skill](plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md) |
| 在其他 AI 客户端中自适配配置 | [通用 AI 客户端自适配引导](#通用-ai-客户端自适配配置引导非-codex--antigravity-环境) · [安装版指南](docs/installed-README.md#通用-ai-客户端自适配配置引导非-codex--antigravity-环境) |
| 了解或修改 MCP 服务与桥接 | [Python 服务](src/nx_sketch_mcp/server.py) · [NXOpen 桥接](src/bridge/README.md) |
| 配置或启动服务 | [客户端配置示例](config/mcp-client.local.example.json) · [桥接配置示例](config/bridge.local.example.json) · [STDIO 入口](tools/runtime/mcp_stdio.py) |
| 识别本机 NX 或排查连接故障 | [安装检测与故障定位](#安装检测与故障定位) · [安装与桥接诊断脚本](tools/diagnostics/) |
| 构建、打包或更新已有安装 | [编译桥接](tools/build/build-nx-bridge.ps1) · [编译原生参考几何](tools/build/build-reference-native.ps1) · [组装 V2 发布包](tools/build/build-release.ps1) · [本地更新脚本](tools/install/install-local.ps1) |
| 运行安装后离线自检 | [安装包离线校验脚本](tools/install/verify-installed-package.py) |

## V2 核心能力与工作流简化

公共工具的参数可通过 `tools/list` 查询；连接后用 `nx_get_capabilities` 确认版本（`2.0.0`）与已装入的适配器。NX2506（`Full` / `native_model`）与 UG11（`UG11Direct` / `ug11_direct`）已全量对齐 **48 项**工具（已移除旧版块参数绑定冒烟工具，新增 `nx_unfreeze` 与 `nx_terminate_journal`）。

### 建模与分析能力（R01–R22）

- **通用写域与查询**：解除扫掠写限制与 UG11 硬编码特征白名单，支持含手工特征的真实零件（`R01`、`R09`）；`nx_query_faces` 新增 `all_cylindrical`、`all_conical`、`all_faces` 全曲面枚举（`R17`）。
- **基准面与草图**：`nx_prepare_datum_plane` 支持 `DATUM_CSYS` 内部基准面、实体线性棱边与片体平面（`R10`）；`nx_prepare_sketch` 单草图图元上限提升至 `256`，支持 `face_frame` 投影、放宽后的 `selector_face` 与参考线交叉（`R11`）。
- **5 对草图编辑工具**：`corner`、`offset`（多份复制/对称）、`pattern`（线性/自定义镜像轴）、`projection`、`reference_conversion` 全面放宽并双版本齐平（`R13`）。
- **拉伸、旋转与扫掠**：`nx_prepare_extrude` 支持拔模角、偏置/薄壁与局部闭合环 `curve_ids`，`nx_prepare_revolve` 支持局部闭合环 `curve_ids`（`R12`）；`nx_prepare_sweep` 支持圆/弧/样条与居中截面、草图路径及布尔扫掠（`unite`/`subtract`/`intersect`）（`R08`）。
- **孔、布尔、螺纹与空间曲线**：`nx_prepare_hole` 支持悬挑出口面、平底盲孔（`tip_angle_deg=0`）与交叉/分裂孔（`R07`）；`nx_prepare_boolean` 移除体积严格单调限制（`R16`）；`nx_prepare_thread` 与 `nx_prepare_helical_groove` 均支持自定义 `axis_direction` 并双版本放开，且 `nx_prepare_helical_groove` 支持 `flank_angle_deg=0` 直壁槽（`R15`）；`nx_prepare_spatial_curve` 支持轴向自动单位化/正交化以及 3D 样条和 3D 螺旋线（`R14`）。
- **倒斜角、边倒圆、镜像与阵列**：`nx_prepare_chamfer` 与 `nx_prepare_edge_blend` 支持 `1..32` 条边与连续操作（球角、孔口等）（`R02`、`R03`）；`nx_prepare_feature_mirror` 与 `nx_prepare_feature_pattern` 支持直接在母体上镜像/阵列孔、槽、凸台等特征（`R04`、`R05`）。
- **通用改参、V3 组合与独立 Journal**：`nx_prepare_operation` 支持全量草图 `Driving` 尺寸（`sketch_id` + `constraint_id`，不限于 mm）与 3D 特征/表达式通用数值改参（`feature_id` 和/或 `expression_name`，与草图模式互斥）（`R06`）；`nx_prepare_v3_composition` 放开非空白零件增量组合（最多 `512` 步 / `256 KiB`，移除 `v3_` 命名前缀锁定并保留当前工作件公差），`nx_analyze_v3_reference` 与 `nx_v3_compare_design_options` 提供 `design_guidance` 与圆周阵列审查提示（`R20`）；`nx_run_journal` / `nx_get_journal` / `nx_terminate_journal` 支持独立批处理 Python Journal（UG11 保持 Python 3.4 批处理隔离，不强塞 `ugraf.exe` 主线程）（`R22`）。
- **通信与超时底座**：默认请求超时 `45s`（上限 `300s`），IPC 信封上限 `512KiB`，单次派发超时 `180s`（`R18`）。

### 工作流简化与恢复（S01–S06）

- **通用轻验真与实时视口刷新（`S01`）**：以通用更新与实体一致性校验替代旧式解析推导证明，每次特征/参数修改 `DoUpdate` 成功后自动调用 `part.Views.Refresh()` 实时刷新 UG 窗口。
- **一步直执行（`S02`）**：全部 21 个 `nx_prepare_*` 工具均支持 `execute=true`（一次调用完成准备、执行并等待结果）；`nx_execute_plan` 默认 `wait=true`。
- **拆解连坐死锁与受控恢复（`S03`）**：只读错误不再触发写熔断；`nx_return` 永不锁死；新增 `nx_unfreeze` 清理写门禁冻结；陈旧 Journal `active.json` 自动清理，新增 `nx_terminate_journal` 安全终止卡死的 `run_journal.exe`/supervisor 子进程而不触碰 `ugraf.exe`（`R21`、`R22`）。
- **简化存盘（`S04`）**：`nx_save_copy` 支持 `reopen=false`（跳过重开往返）、`allow_overwrite=true`（含覆盖原子备份恢复）以及 `in_place=true` 原位保存（`R19`）。
- **精简接管默认项（`S06`）**：`nx_takeover` 所有参数均为可选，默认 `authorize=true`、`artifact_scope="current_work_part"`，并自动绑定当前活动进程 PID 与 `session_epoch`（仍保留显式传入时的校验防误改窗口）。

## 工程建模原则与安全底线

- **手工建模风格与“设为常量”尺寸**：遵循工程师手工建模习惯并兼顾简洁步骤，不局限于草图，按几何特征直接选用原生建模工具。草图驱动尺寸与 3D 特征参数**默认设为常量**（纯数值原生表达式 `p#=<num>`），方便用户在 NX 中直接双击修改；仅在用户明确要求参数化联动时才创建命名表达式或公式关联。
- **特征树中文语义命名**：全部 14 个原生几何/特征创建工具及 `nx_prepare_v3_composition` 实体步骤均支持可选 UTF-8 `feature_name`（`<= 128` 字符，优先中文，禁止 `\`、`:`、`*` 与控制字符），并在 `nx_inspect_part` / `nx_inspect_sketch` 中读回 `"name"` 字段。
- **保留的核心安全底线（`R23`）**：
  1. **NX 主 STA 线程单飞队列**：所有 NXOpen 调用经由桥接串行派发，避免并发闪退。
  2. **双 SDK 独立编译与隔离**：NX2506（`Full`）与 UG11（`UG11Direct`）独立构建与适配，`M2Bridge.dll` 零 NXOpen 依赖；UG11 独立 Journal 保持批处理隔离。
  3. **会话绑定与事务回滚**：保留 PID / `session_epoch` 绑定校验防止改错窗口，保留单特征失败自动 `UndoToMark` 回滚避免遗留脏几何。
- **仅限本机 IPC**：全部桥接通信与服务严格限制在本机回环（`127.0.0.1`）或私有本机管道，严禁暴露到公网。

## 环境与构建

### 版本兼容策略（NX 11 – NX 2612+）

- **实机验证基线**：`UG11 (11.0.0.33)`（`UG11Direct`）与 `NX2506 (2506.0.0.0)`（`Full`）。
- **宽松版本校验**：不再硬锁 4 段精确 `NXOpen.dll` 版本号；同主版本月度更新自动放行，`find-nx-installations.ps1`、`install.ps1`、`config.py` 与 `start-nx-global.ps1` 均接受 `major >= 11` 且 `ugraf.exe` 与 `NXOpen.dll` 主版本一致的安装。
- **默认桥接路由（`install.ps1 -BridgeFamily Auto`，默认）**：`NX 11` 与 `NX 12–2412` 默认绑定随包 `UG11`（`UG11Direct`）桥接；`NX 2506` 与 `NX 2512/2606/2612+` 默认绑定随包 `NX2506`（`Full`）桥接（`NXOpen.dll` 为弱命名 `PublicKeyToken=null`，且 NX 2506–2612+ 保持 `.NET Framework 4.8`）。进阶用户可通过 `-BridgeFamily UG11|NX2506` 覆盖（UG11 / NX 11 不能强制使用 `NX2506` 桥接），或使用 `build-nx-bridge.ps1` + `build-reference-native.ps1` 按目标 SDK 自编 `NX<major>` 桥接。
- **兼容模式说明**：除 `11.0.0.33` 与 `2506.0.0.0` 外，其他版本均以**兼容模式**运行（未在本机逐一实机验证）。若中间或更新版 NX 移除了已弃用 API 或改动了 `ReferenceGeometryNative.dll` 依赖的 C++ `libufun` 结构体，请针对目标 NX SDK 重新编译桥接。
- **NX 2612 共存提示**：在 NX 2612（Designcenter 2612）上，本插件（本机 Named-Pipe/STDIO）与 Siemens 官方 Designcenter MCP Server 不冲突，可使用不同的 MCP 服务名共存（避免同时对同一已打开零件并发写入）。

发布包用户直接使用预编译桥接，目标机需预装 64 位 Python 3.11 及以上（CPython 3.11+；安装器与启动器会按顺序检查 `PATH` 中可用的 `python.exe`，跳过未配置的 WindowsApps 占位别名，若未找到则回退 `py.exe -3`，并保留 `-I -B`）、PowerShell 7.x、Windows PowerShell 5.1、.NET Framework 4.8 系列及所选的匹配 NX 和许可。开发机另需匹配的 NXOpen/UGOPEN SDK 与 C#、C++ 编译工具。

在仓库根目录，以本机 NX 根目录替换示例路径（`NX2506` 与 `UG11` 必须使用不同的输出目录）：

```powershell
$env:UGII_BASE_DIR = 'C:\Path\To\NX2506'
$BridgeBuild = 'C:\Path\To\NewEmptyBridgeBuild'
pwsh -NoProfile -File tools/build/build-nx-bridge.ps1 -OutputDirectory $BridgeBuild
pwsh -NoProfile -File tools/build/build-reference-native.ps1 -OutputDirectory $BridgeBuild

$env:UGII_BASE_DIR = 'C:\Path\To\NX11'
$Ug11Build = 'C:\Path\To\NewEmptyUg11Build'
pwsh -NoProfile -File tools/build/build-nx-bridge.ps1 -TargetFamily UG11Direct -OutputDirectory $Ug11Build
pwsh -NoProfile -File tools/build/build-reference-native.ps1 -OutputDirectory $Ug11Build

$nx2506Build = Get-Content -Raw "$BridgeBuild/bridge-build.json" | ConvertFrom-Json
$ug11BuildInfo = Get-Content -Raw "$Ug11Build/bridge-build.json" | ConvertFrom-Json
pwsh -NoProfile -File tools/build/build-release.ps1 `
    -BuildRoot $BridgeBuild -NxOpenVersion $nx2506Build.nxopen_version `
    -Ug11BuildRoot $Ug11Build -Ug11NxOpenVersion $ug11BuildInfo.nxopen_version `
    -OutputZip .\UG-Modeling-plugins-2.0.0-v2.zip
```

## 安装检测与故障定位

在项目根的 PowerShell 中运行以下只读命令，发现本机候选或显式指定目录选择其一：

```powershell
./tools/diagnostics/find-nx-installations.ps1
$roots = @('C:\Path\To\NX11', 'C:\Path\To\NX2506')
$report = ./tools/diagnostics/find-nx-installations.ps1 -NxRoot $roots -SelectRoot $roots[0] | ConvertFrom-Json
$report | Select-Object result, selected_root
```

输出为 JSON：`selected`（附 `selected_root`）、`selection_required`（多候选，配合 `-SelectRoot`）、`not_found` 或 `installation_unconfirmed` / `selection_unconfirmed`（查看 `candidates[].missing`、`files` 与 `reason`）。检测读取 `ugraf.exe`、`run_journal.exe`、`NXOpen.dll`、`NXOpen.UF.dll`、`NXOpen.Utilities.dll` 和 `NXOpenUI.dll`，凡 `major >= 11` 且 `ugraf.exe` 与 `NXOpen.dll` 主版本一致即视为已识别（附 `major_version` 与 `recommended_bridge_family`）；具体操作许可由所选 NX 会话的实际调用确认。

| 观察到的结果 | 如何处理 |
| --- | --- |
| `LAUNCH_CONFIGURATION_INVALID` 或 `STARTUP_LOAD_FAILED` | 检查启动配置、可执行文件与所需 DLL；桥接装入失败时在 `token_file` 所在目录查看 `startup.last_error.txt`。 |
| `READY_TIMEOUT` 或 `BRIDGE_TIMEOUT` | 检查所选 NX 窗口是否有待处理对话框，用 `nx_bridge_status` 查看桥接状态。 |
| 许可服务器无法连接或功能许可缺失 | 保留原始数值码、操作与 NX 版本，交许可管理员核查许可服务或对应功能授权。 |
| `INBOUND_ISOLATION_UNAVAILABLE` | 查看 `network_diagnostic`，按下方命令读取生效的入站 TCP 防火墙策略。 |
| 写操作返回 `UNKNOWN` 或 `writes_halted` | 先用 `nx_get_operation` 查询并核实模型状态，确认安全后再调用 `nx_unfreeze` 恢复；`nx_return` 随时可交回所有权。 |
| 独立 Journal 批处理卡死 | 调用 `nx_terminate_journal`（不触碰 `ugraf.exe`）；陈旧 `active.json` 会自动清理。 |

需要单独排查防火墙时，从已选报告读取实际程序路径：

```powershell
if ($report.result -eq 'selected') {
    $selected = $report.candidates | Where-Object { $_.root -eq $report.selected_root }
    ./tools/diagnostics/verify-nx-local-network.ps1 -NxExe $selected.files.ugraf.path
}
```

## 连接与现有安装更新

Codex 使用发布包安装器提供的[本地插件](docs/installed-README.md#在-codex-中安装本地插件)注册 STDIO 服务。其他 MCP 客户端可参考 `config/mcp-client.local.example.json`；从源码运行时参考 `config/bridge.local.example.json`，按如下方式启动（真实配置、令牌和模型保存在私有位置）：

```powershell
$ProjectRoot = (Resolve-Path .).Path
python -B "$ProjectRoot\tools\runtime\mcp_stdio.py" --config "$ProjectRoot\config\bridge.local.json"
```

自动启动需配置 `launch.nx_executable`（指向 `ugraf.exe`）与 `launch.startup_directory`（仅含 `M2Startup.dll` 的专用 `startup` 目录），启动器从本机非空 Process/User/Machine 环境按序继承 `SPLM_LICENSE_SERVER` 和 `UGII_LANG`。

`tools/install/install-local.ps1` **只更新已经配置好的安装**（要求目标目录存在 `installation.json` 且 `source_root` 匹配当前源码树）。先正常保存并关闭 NX、Journal 和 helper，再执行：

```powershell
pwsh -NoProfile -File tools/install/install-local.ps1 -BuildRoot $BridgeBuild -Version 2.0.0
```

更新后重新连接 MCP 客户端以加载 `2.0.0` 版本与 48 项工具 Schema。全新部署请从 `UG-Modeling-plugins-2.0.0-v2.zip` 根目录运行 `install.ps1`。

## 通用 AI 客户端自适配配置引导（非 Codex / Antigravity 环境）

核心运行时（`app\tools\start-mcp.ps1` → 纯标准库 Python STDIO MCP 服务 + `plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md`）在 Windows 上与具体客户端解耦，Claude Code、Claude Desktop、Cursor、VS Code / GitHub Copilot、Gemini CLI、Cline、Roo Code、Windsurf、OpenCode 及其他支持本机 STDIO MCP 的 Windows 客户端均可复用同一套运行时。

可将以下引导直接发给正在使用的 AI 助手（未经确认勿覆盖已有配置、勿自动启动或强关 NX）：

```text
请根据我的 Windows 本机环境，为当前 AI 客户端自适配配置 UG-Modeling-plugins V2（2.0.0，48 项 NX 建模 MCP 工具）：

1. 检查本机环境（只读）：
   - 运行 tools/diagnostics/find-nx-installations.ps1（安装版位于 app/tools/diagnostics/）识别本机 NX 11–NX 2612+ 目录（实机验证基线：UG11 11.0.0.33 / NX2506 2506.0.0.0；其余版本按兼容模式绑定，默认 -BridgeFamily Auto）；多版本先向我确认目标版本。
   - 运行 find-nx-launch-entries.ps1 -NxExe "<NxRoot>\NXBIN\ugraf.exe" 查看日常启动入口；直启则记录 -DirectLaunch / -NxMode，否则确认 .lnk 路径。
   - 检查 64 位 CPython >= 3.11（跳过 WindowsApps 占位别名；无合格项时检查 py.exe -3）、PowerShell 7（pwsh.exe）、Windows PowerShell 5.1 与 .NET Framework 4.8 系列。
   - 确认独立本地安装根（建议 %LOCALAPPDATA%\NX-Sketch-MCP；双版本共存请分目录区分 UG11 与 NX2506）。

2. 安装或更新独立运行时并做离线自检：
   - 首装或从发布包更新：在 UG-Modeling-plugins-2.0.0-v2.zip 根目录用 PowerShell 7 运行 install.ps1，传入 -NxRoot、-InstallRoot 及启动入口参数。
   - 仅更新源码关联安装：关闭 NX/客户端后运行 tools/install/install-local.ps1。
   - 执行离线 STDIO 冒烟（不启动 NX）：
     <python> -I -B "<InstallRoot>\app\tools\verify-installed-package.py" "<InstallRoot>\app"

3. 探测当前 AI 客户端的配置文件路径与 JSON Schema 并合入 MCP 项（保留已有项）：
   - command：<pwsh.exe 绝对路径>
   - args：["-NoProfile", "-NonInteractive", "-File", "<InstallRoot>\\app\\tools\\start-mcp.ps1"]
   - 无需写入令牌或 NX 路径（start-mcp.ps1 自动读取 <InstallRoot>\installation.json）。
   - 常见差异：mcpServers（Antigravity、Codex 插件 mcp.json [用户 config.toml 用 mcp_servers]、Claude Code、Claude Desktop、Cursor、Cline、Roo Code、Windsurf、Gemini CLI）；servers（VS Code / GitHub Copilot）；mcp.servers / mcp.<name>（OpenCode，type: "local"，command 为字符串数组）。

4. 接入建模 Skill 与核心原则：
   - 源文件：plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md（安装版位于 <InstallRoot>\app\codex-marketplace\plugins\nx-sketch-mcp\skills\nx-modeling\SKILL.md）；参考 docs/installed-user-guide.md 与 docs/session/session-epoch-takeover.md。
   - 保留核心规则：手工建模风格、默认“设为常量”纯数值尺寸（p#=<num>）、中文 feature_name、串行调用、PID/session_epoch 绑定安全、UNKNOWN 先查 nx_get_operation 再按需 nx_unfreeze、卡死 Journal 用 nx_terminate_journal、完成后 nx_return。

5. 重载与最小验证：
   - 提醒我重载客户端以加载 48 项工具（tools/list）。
   - 仅在我同意后调用 nx_ensure_ready 与 nx_get_capabilities 确认版本 2.0.0 与适配器，并汇报变更文件与待确认项。
```

## 基本使用

1. 调用 `nx_ensure_ready` 准备或复用 NX 连接；`nx_bridge_status` 和 `nx_bridge_ping` 用于诊断。
2. 调用 `nx_takeover`（所有参数可选，默认 `authorize=true`、`artifact_scope="current_work_part"`，自动绑定当前活动 PID 与 `session_epoch`；如需指定文件副本则传 `artifact_scope="saved_independent_copy"` 与 `expected_part_path`）。
3. 建模时可直接传入 `execute=true` 在任意 `nx_prepare_*` 工具上一步完成准备、执行与等待（也可先准备计划，再调用默认 `wait=true` 的 `nx_execute_plan`）；按需传入中文 `feature_name` 与纯数值常量尺寸。需要独立回读时调用 `nx_verify_part`。
4. 存盘使用 `nx_save_copy`（按需选用 `reopen=false`、`allow_overwrite=true`、`in_place=true`）。
5. 完成后调用 `nx_return` 交回人工（即使曾发生写冻结也可安全返回）；若此前写结果 `UNKNOWN` 或冻结，先用 `nx_get_operation` 核查状态后再调用 `nx_unfreeze`。独立 Journal 批处理卡死时使用 `nx_terminate_journal`（不触碰 `ugraf.exe`）。

真实 NX 操作请串行执行，避免热替换已加载的 DLL。详细接口与边界见[功能与使用边界](docs/installed-user-guide.md)与 [NX 建模 Skill](plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md)。
