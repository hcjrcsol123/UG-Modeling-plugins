# UG-Modeling-plugins V2 · Windows 安装与更新指南

**UG-Modeling-plugins V2**（发布包 `UG-Modeling-plugins-2.0.0-v2.zip`，Runtime `2.0.0` / Plugin `2.0.0`）用于已有获授权 NX 的 64 位 Windows。`release.json` 记录随包预编译的实机验证基线：**`NX2506`（`Full`，`2506.0.0.0`）** 与 **`UG11`（`UG11Direct`，`11.0.0.33`）**。安装器按宽松兼容策略支持 **NX 11 至 NX 2612+**（不再硬锁 4 段精确 `NXOpen.dll` 版本，同主版本月度更新自动放行，`find-nx-installations.ps1` / `install.ps1` / `config.py` / `start-nx-global.ps1` 均接受 `major >= 11` 且 `ugraf.exe` 与 `NXOpen.dll` 主版本一致的安装）；连接后用 `nx_get_capabilities` 确认所选版本与当前可用能力。

当前 `UG11Direct` 与 `NX2506` 双版本同步放开全部 **48/48 个 MCP 工具**，适用于已保存、独立打开或当前活动的毫米 `.prt` 工作件（支持从空白工作件或含手工特征/导入实体的真实工程零件开始；UG11 暂不支持装配或带外部依赖的零件，独立 Journal 暂不支持 C# 脚本）：

- **全局放开与运行时底座**：移除全局扫掠拒写与 UG11 硬编码特征白名单；默认请求超时放宽至 `45s`（上限 `300s`），IPC 信封放宽至 `512 KiB`（`524288` 字符），桥接单次派发上限 `180s`。
- **查询、基准面与草图**：`nx_query_faces` 新增 `all_cylindrical`、`all_conical`、`all_faces` 全曲面查询（保留 `all_planar` 与定向平面选择器）；`nx_prepare_datum_plane` 支持 `DATUM_CSYS` 内部平面、实体线性棱边与片体平面；`nx_prepare_sketch` 图元上限扩至 `256`，支持面外原点自动投影、移除贴边距离与长方体面限制，并允许参考线交叉。
- **实体特征与曲线**：`nx_prepare_hole` 支持平底盲孔（`tip_angle_deg=0`，默认 `118°`）及悬挑/交叉/分裂孔；`nx_prepare_boolean` 移除严格体积单调回滚限制；`nx_prepare_thread` 与 `nx_prepare_helical_groove` 支持直壁矩形槽（`flank_angle_deg=0`）、自定义 `axis_direction` 并取消特定螺纹规格排斥；`nx_prepare_spatial_curve` 支持自动单位化/正交化坐标架并覆盖 `line`、`arc`、`circle`、3D `spline` 与 3D `helix`；`nx_prepare_chamfer` 与 `nx_prepare_edge_blend` 支持 `1..32` 条边与连续多次倒角/倒圆（含球角、孔口与内角）；`nx_prepare_feature_mirror` 与 `nx_prepare_feature_pattern` 支持母体上直接镜像/阵列孔、槽与凸台。
- **扫掠、拉伸/旋转增强与草图编辑**：`nx_prepare_sweep` 支持圆/弧/样条截面、居中截面、草图路径与布尔扫掠（`create`/`unite`/`subtract`/`intersect`）；`nx_prepare_extrude` 新增拔模角（`draft_angle_deg`）、偏置/薄壁（`offset_start_mm`/`offset_end_mm`）与局部闭合环 `curve_ids`，`nx_prepare_revolve` 新增 `curve_ids`；5 对草图编辑工具（`corner`、`offset` 含 `copy_count`/`symmetric`、`pattern` 含 `mirror` 与自定义 `axis_origin_xy`/`axis_direction_xy`、`projection`、`reference_conversion`）双版本齐平放开。
- **改参、存盘与 V3 增量重构**：`nx_prepare_operation` 支持全部草图 `Driving` 数值尺寸与 3D 特征/表达式通用改参（`feature_id`/`expression_name`）；`nx_save_copy` 支持 `reopen=false`、`allow_overwrite=true` 及显式授权 `in_place=true` 原位保存；`nx_inspect_reference`、`nx_analyze_v3_reference`（移除原硬编码 `1e-12` 平行度拒判，按调用方 `angular` 公差匹配，圆柱轴线偏角上限 `1e-6 rad`）、`nx_v3_compare_design_options` 与 `nx_prepare_v3_composition`（支持非空白零件增量运行、最多 `512` 步 / `256 KB` UTF-8 JSON、不强改全局公差与强制命名前缀）均已开放。
- **工作流简化与恢复**：支持一步直执行（在 `nx_prepare_*` 中传入 `execute=true`，`nx_execute_plan` 的 `wait` 默认 `true` 同步等待终态；`execute` 默认 `false` 以保留两步预览模式）；`nx_takeover` 精简默认参数（`authorize=true`、`artifact_scope="current_work_part"`、`expected_part_path` 可选，省略 `expected_pid`/`expected_session_epoch` 时自动绑定当前会话，显式传入时严格校验）；读错误不再熔断写入或锁死 `nx_return`，提供 `nx_unfreeze` 受控解冻；`active.json` 僵尸 PID 自动清理，并提供 `nx_terminate_journal` 终止卡死 `run_journal.exe` / 监管子进程（绝不碰 `ugraf.exe`）。

所有原生特征/草图/基准面/空间曲线创建工具及 `nx_prepare_v3_composition` 实体步骤均支持可选 UTF-8 `feature_name` 参数（<= 128 字符，优先中文，禁止 `\`、`:`、`*` 与控制字符），并在 `nx_inspect_part` / `nx_inspect_sketch` 中读回 `"name"` 字段。特征与参数修改 `DoUpdate` 成功后自动刷新视口（`RefreshViews`）。具体支持范围见随包功能说明（`app/docs/installed-user-guide.md`）与 `nx_get_capabilities`。

## 目标机准备

| 由谁提供 | 组件与用途 |
| --- | --- |
| 目标机预装 | 64 位 CPython 3.11+（`python.exe` 在 `PATH` 中，找不到合格版本时回退 `py.exe -3`，安装器与启动器会跳过未配置的 WindowsApps 占位别名并保留 `-I -B`；服务只用标准库）；PowerShell 7.x（`pwsh.exe` 在客户端 PATH 中，用于安装和 STDIO）；Windows PowerShell 5.1（用于启动 NX 和读取系统策略）。 |
| 目标机预装 | .NET Framework 4.8 / 4.8.1；所选 NX 11–NX 2612+（实机验证基线：UG11 `11.0.0.33`、NX2506 `2506.0.0.0`）的 `NXBIN`、`managed` 运行库、有效许可及对应 Windows 运行组件。 |
| 发布包 | `UG-Modeling-plugins-2.0.0-v2.zip` 根目录的 `install.ps1`、`release.json`、本指南；`app` 下包含 Python 服务、启动与诊断脚本、功能文档和 Codex 本地插件。 |
| 发布包预编译 | 按 `NX2506` 与 `UG11` 双系列各自提供 `4 + 1` 共 5 项（合计 10 项二进制产物）：`app/native/<系列>/M2` 含 `M2Bridge.dll`、`M2Entry.dll`、`M2JsonlHelper.exe`、`ReferenceGeometryNative.dll` 4 项，`app/native/<系列>/nx-profile/startup/M2Startup.dll` 1 项。NXOpen 由目标机已安装的 NX 提供。 |

## 从 ZIP 首装或更新

以下命令在 **PowerShell 7** 中运行。先将 `UG-Modeling-plugins-2.0.0-v2.zip` 解压到独立于安装目录的文件夹，并进入含 `install.ps1` 的目录；若从网络下载，先执行 `Unblock-File -LiteralPath <ZIP路径>` 再解压。更新或重装前，先断开使用该安装的 MCP 客户端，正常保存并退出 NX、Journal 和桥接 helper。

```powershell
python.exe -I -B -c "import sys, struct; print(sys.version.split()[0], struct.calcsize('P') * 8)"
# 若 PATH 中无可用 64 位 Python 3.11+（或命中 WindowsApps 占位别名），可改用：py.exe -3 -I -B -c "import sys, struct; print(sys.version.split()[0], struct.calcsize('P') * 8)"
$PSVersionTable.PSVersion
$report = & ./app/tools/diagnostics/find-nx-installations.ps1 | ConvertFrom-Json
$report.candidates | Select-Object root, family, major_version, recommended_bridge_family, status
$nxRoot = Read-Host '请输入要使用的 NX 安装根目录（包含 NXBIN）'
$installRoot = Join-Path $env:LOCALAPPDATA 'NX-Sketch-MCP'
$icons = & ./app/tools/diagnostics/find-nx-launch-entries.ps1 -NxExe "$nxRoot/NXBIN/ugraf.exe" | ConvertFrom-Json
$icons.entries | Format-List name,path,argument_mode,working_directory
$iconPath = Read-Host '请输入平时能启动建模功能的那个 .lnk 的完整路径'
./install.ps1 -NxRoot $nxRoot -InstallRoot $installRoot -LaunchShortcut $iconPath
```

**桥接选择与兼容模式（`-BridgeFamily`）：** 默认为 `Auto`——`NX 11` 与 `NX 12–2412` 绑定随包 `UG11`（`UG11Direct`）桥接，`NX 2506` 与 `NX 2512/2606/2612+` 绑定随包 `NX2506`（`Full`）桥接（`NXOpen.dll` 为弱命名 `PublicKeyToken=null`，NX 2506–2612+ 保持 `.NET Framework 4.8`）。进阶用户可传 `-BridgeFamily UG11|NX2506`（UG11 / NX 11 不能强制使用 `NX2506` 桥接），或通过 `build-nx-bridge.ps1` + `build-reference-native.ps1` 编译目标 SDK 的 `NX<major>` 桥接。除实机验证基线 `11.0.0.33` 与 `2506.0.0.0` 外，其他版本均以**兼容模式**运行（未在本机逐一实机验证；若遇 API 移除或 `ReferenceGeometryNative.dll` 的 C++ `libufun` 结构体变化，请针对目标 NX SDK 重新编译）。

**按日常建模入口选择启动方式。** 上述命令会查找直接指向所选 `ugraf.exe` 的桌面/开始菜单快捷方式，也可以指定自定义 `.lnk`。`argument_mode` 区分无参数（`none`）、`-nx`（`nx`）和自定义参数（`custom`）。不要选用 Viewer 等非建模图标；运行前启动器会核对快捷方式目标版本是否仍匹配。

- 平时直接运行 `ugraf.exe -nx` 时，可跳过选图标步骤，使用 `./install.ps1 -NxRoot $nxRoot -InstallRoot $installRoot -DirectLaunch -NxMode`。
- 平时直接双击 `ugraf.exe` 时，使用 `-DirectLaunch`。
- 若企业环境依赖批处理或中转脚本配置许可，请由管理员提供同一用户下等效的直接 NX 快捷方式和许可环境。

首装请选择专用新目录。安装器会写入 `installation.json`、`mcp-config.json`、`app` 和 `sessions`，首次启动桥接时自动生成私有令牌。双版本共存时可为 UG11 和 NX2506 分别建立独立安装目录，切换版本前先归还并正常退出已连接的 NX 窗口。

**更新或重装同一版本**时，直接运行 `./install.ps1 -NxRoot $nxRoot -InstallRoot $installRoot` 即可沿用原有启动入口、私有配置、令牌和会话目录；若显式传入启动参数，需与现有配置一致。

安装或更新完成后，建议运行离线包校验确认 V2 版本、48 个工具与 STDIO 握手正常：

```powershell
python.exe -I -B "$installRoot/app/tools/verify-installed-package.py" "$installRoot/app"
```

期望输出 `version: "2.0.0"`、`tool_count: 48`、`installed_stdio: "PASS"`（并确认包含 `nx_unfreeze` 与 `nx_terminate_journal`）。

## 在 Codex 中安装本地插件

安装器在 `app/codex-marketplace` 生成本地插件市场，插件通过 `pwsh.exe` 启动本次安装的 `app/tools/start-mcp.ps1` 并读取 `installation.json` 中的私有配置。安装器不修改 Codex 配置，也不安装 Windows 服务。

在目标 Codex 用户环境中执行：

```powershell
codex plugin marketplace add "$installRoot/app/codex-marketplace"
codex plugin add nx-sketch-mcp@nx-sketch-local
codex plugin list
```

启动新的 Codex 会话，确认 `nx-modeling` Skill 和 NX 工具可见。每个 Codex 环境只保留一个 `nx-sketch-mcp` 提供者；若此前通过 `codex mcp add` 手动注册过同名或同一服务，请先移除或停用手动条目。

更新安装后，关闭使用插件的会话，重新执行 `codex plugin remove nx-sketch-mcp@nx-sketch-local` 和 `codex plugin add nx-sketch-mcp@nx-sketch-local` 刷新缓存（仅移除 Codex 缓存，不影响本机程序与私有配置）。切换安装根或 NX 版本时，同时使用 `codex plugin marketplace remove nx-sketch-local` 更换市场路径。

## 其他客户端的本机 STDIO 命令

其他支持 `mcpServers` 的客户端可生成如下配置并合入客户端设置（每个客户端只保留一个提供者）：

```powershell
$entry = Join-Path $installRoot 'app/tools/start-mcp.ps1'
$shellExe = (Get-Command pwsh.exe -CommandType Application | Select-Object -First 1).Source
$server = @{ command = $shellExe; args = @('-NoProfile','-NonInteractive','-File',$entry) }
@{ mcpServers = @{ 'nx-sketch-mcp' = $server } } | ConvertTo-Json -Depth 5
```

启动脚本会自动定位安装根目录的 `installation.json` 和 `mcp_config`（默认 `mcp-config.json`），无需在客户端中传入令牌或 NX 路径。

## 通用 AI 客户端自适配配置引导（非 Codex / Antigravity 环境）

本包核心运行时（`app\tools\start-mcp.ps1` → 纯标准库 Python STDIO MCP 服务 + `skills\nx-modeling\SKILL.md`）在 Windows 上与具体客户端无关；`app\codex-marketplace` 仅是随包提供的 Codex 默认包装。Claude Code、Claude Desktop、Cursor、VS Code / GitHub Copilot、Gemini CLI、Cline、Roo Code、Windsurf、OpenCode 或其他支持本机 STDIO MCP 的 Windows 客户端，均可由其 AI 助手按本机环境自适配接入，无需额外多清单安装包。

可将以下引导清单直接交给当前客户端的 AI 助手执行（保留已有配置、不要未经确认自动启动或强关 NX）：

```text
请根据我的 Windows 本机环境，为当前 AI 客户端自适配配置已解压/已安装的 UG-Modeling-plugins V2（2.0.0）：

1. 检查本机环境（只读）：
   - 运行 app/tools/diagnostics/find-nx-installations.ps1 识别 NX 11–NX 2612+ 安装路径（实机验证基线：UG11 11.0.0.33 / NX2506 2506.0.0.0；其余版本按兼容模式运行）；多个候选时先向我确认目标版本。
   - 运行 app/tools/diagnostics/find-nx-launch-entries.ps1 -NxExe "<NxRoot>\NXBIN\ugraf.exe" 查看日常建模快捷方式；若我直启则记录 -DirectLaunch（或 -DirectLaunch -NxMode），否则确认目标 .lnk。
   - 检查 64 位 CPython >= 3.11（按顺序检测 PATH 中的 python.exe，跳过未配置的 WindowsApps 占位别名；无合格项时检查 py.exe -3）、pwsh.exe（PowerShell 7）、Windows PowerShell 5.1 和 .NET Framework 4.8 系列。
   - 确认独立本地安装根（建议 %LOCALAPPDATA%\NX-Sketch-MCP；双版本共存请分目录）。

2. 安装/更新运行时并离线自检：
   - 用 PowerShell 7 在解压根目录运行 ./install.ps1（首装或更新均适用，按需传 -NxRoot、-InstallRoot、启动入口参数及可选 -BridgeFamily Auto|UG11|NX2506）。
   - 对已有源码关联安装（installation.json 含匹配的 source_root），更新请改用仓库的 tools/install/install-local.ps1。
   - 使用检出的 64 位 Python >= 3.11 运行离线校验：
     <python> -I -B "<InstallRoot>\app\tools\verify-installed-package.py" "<InstallRoot>\app"
   - 核对输出：version == "2.0.0"、tool_count == 48、installed_stdio == "PASS"。

3. 探测当前客户端配置路径与 JSON Schema 并合入 MCP 条目（不要覆盖其他服务，同一客户端只保留一个提供者）：
   - 统一入口命令：<pwsh.exe 绝对路径>，参数：["-NoProfile", "-NonInteractive", "-File", "<InstallRoot>\\app\\tools\\start-mcp.ps1"]。
   - 无需配置令牌或 NX 路径，start-mcp.ps1 会自动读取安装根目录的 <InstallRoot>\installation.json。
   - 常见 Schema 差异（修改前请先核实当前客户端实际读取的配置文件路径）：
     * mcpServers（command 字符串 + args 数组）：Antigravity、Codex（仅插件 mcp.json；用户 config.toml 使用 [mcp_servers]）、Claude Code（.mcp.json）、Claude Desktop（%APPDATA%\Claude\claude_desktop_config.json）、Cursor、Cline、Roo Code、Windsurf、Gemini CLI（~/.gemini/settings.json）等。
     * servers：VS Code / GitHub Copilot（用户 mcp.json 或工作区 .vscode/mcp.json）。
     * mcp.servers（或 mcp.<name>，以当前版本 schema 为准；"type": "local"，command 为字符串数组）：OpenCode（~/.config/opencode/opencode.json）。

4. 接入 SKILL.md 与核心规则：
   - Skill 位于 <InstallRoot>\app\codex-marketplace\plugins\nx-sketch-mcp\skills\nx-modeling\SKILL.md（源码仓库位于 plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md）。
   - 边界与接管合同位于 <InstallRoot>\app\docs\installed-user-guide.md 与 <InstallRoot>\app\docs\session\session-epoch-takeover.md。
   - 按当前客户端原生机制引用或安装：SKILL.md / .agents/skills/、AGENTS.md、CLAUDE.md、.cursor/rules/、.github/copilot-instructions.md、GEMINI.md 等；Claude Desktop 不自动注入 SKILL.md，请提示我将核心规则放入 Project instructions。
   - 保留核心约束：先获授权再 nx_takeover（保留 PID/session_epoch 防改错窗口底线）、主线程串行执行、单特征失败自动 UndoToMark、工程师手工建模风格（默认纯数值常量尺寸与中文 feature_name）、遇 UNKNOWN/停写先排查再按需 nx_unfreeze、收尾调用 nx_return。

5. 重载与确认：
   - 提示我重载/信任该 MCP 服务并核对 tools/list（48 个工具）。
   - 仅在我授权后调用 nx_ensure_ready 与 nx_get_capabilities；汇报已修改文件、自检结果和待人工确认项。
```

## 从工具发现到最小建模

1. 在客户端查看已发现的工具清单（48 个工具，参数以 `tools/list` 为准）。如需在启动 NX 前确认安装完整性，可运行 `python.exe -I -B "$installRoot/app/tools/verify-installed-package.py" "$installRoot/app"`（若 `PATH` 中无可用 64 位 Python 3.11+，改用 `py.exe -3 -I -B`），确认 `installed_stdio: "PASS"`。
2. 检查启动所需的本机入站防火墙规则：`& "$installRoot/app/tools/verify-m2-local-network.ps1" -NxExe "$nxRoot/NXBIN/ugraf.exe"`。若缺少规则，由管理员按需运行 `& "$installRoot/app/tools/diagnostics/block-nx-inbound.ps1" -NxExe "$nxRoot/NXBIN/ugraf.exe"`，再切回客户端身份复查至 `confirmed`。
3. 调用 `nx_ensure_ready`。返回 `STARTING` 时处理 NX 窗口中的许可或启动提示后重试；返回 `READY` 后，可用 `nx_get_capabilities` 和 `nx_bridge_status` 确认适配器与会话状态。在已连接的 NX 窗口打开独立的毫米 `.prt`（空白件或含已有特征的真实零件均可，或导入 STEP 后另存为独立毫米 `.prt`）。
4. 取得用户授权后调用 `nx_takeover`：默认 `authorize=true`、`artifact_scope="current_work_part"`、`expected_part_path` 可选，省略 `expected_pid`/`expected_session_epoch` 时会自动绑定当前会话（若多窗口或需锁定指定窗口，显式传入 `expected_pid` 与 `expected_session_epoch` 严格校验）。`current_work_part` 与 `saved_independent_copy` 同等可写。随后用 `nx_inspect_part` 获取当前修订与特征列表。
5. **一步直执行（推荐）**：调用 `nx_prepare_sketch(..., execute=true)` 直接创建草图并完成视口刷新；再调用 `nx_prepare_extrude(..., execute=true)` 拉伸成体。如需先预览计划再执行，可保持 `execute=false`（默认），随后调用 `nx_execute_plan(plan_id=..., wait=true)` 同步等待终态（`wait=false` 为异步派发后用 `nx_get_operation` 轮询）。可用 `nx_verify_part` 按需回读草图/实体与修订。
6. 如需保存结果，调用 `nx_save_copy`：默认 `reopen=true`、`allow_overwrite=false`、`in_place=false`；按场景可设 `reopen=false`（仅保存副本不重开）、`allow_overwrite=true`（允许覆盖目标文件）或显式授权 `in_place=true`（原位保存当前零件）。若触发重开，按返回结果更新 `new_ownership_id` 与 `new_binding_epoch`。
7. 收尾调用 `nx_return`，确认 `HUMAN_OWNED` 且 `safe_for_human=true`。读操作错误不会熔断写入或锁死 `nx_return`；若遇写入停滞，先按原 `operation_id` 排查，确认安全后可调用 `nx_unfreeze` 解冻；若独立 Journal 卡死，调用 `nx_terminate_journal`（不触碰 `ugraf.exe`）。

## 建模规范与安全底线

- **工程师手工建模风格与简洁步骤**：按清晰、可追溯的工艺顺序组织特征树（基准、主体成形、孔/槽/扫掠/镜像/阵列以及倒斜角与边倒圆等修饰特征），兼顾结构清晰度与步骤简洁度，方便后续局部改参、关联再生与重开。
- **默认“设为常量”纯数值常量尺寸**：草图驱动尺寸与 3D 特征参数默认创建为原生纯数值常量（`p#=<num>`），不自动重命名自定义表达式、不自动建立公式关联；仅在用户明确要求参数化公式关联时才建公式。
- **特征树语义中文命名**：创建基准面、草图、空间曲线及各类建模特征时，优先通过可选 `feature_name` 参数（UTF-8、<= 128 字符，禁止 `\`、`:`、`*` 与控制字符；或在授权 `nx_run_journal` 脚本中调用 `SetName`）赋予直观中文名（如 `顶面基准面`、`底座轮廓草图`、`主体底座拉伸`、`主安装孔`、`外缘倒斜角`、`边倒圆`），并通过 `nx_inspect_part` / `nx_inspect_sketch` 读回 `"name"`。
- **实时视口联动**：特征与参数修改 `DoUpdate` 成功后自动刷新当前零件视图（`RefreshViews`），打开的 UG 窗口实时可见每一步建模。
- **保留的三条安全底线**：
  1. **NX 主 STA 线程单飞队列**：桥接侧串行派发所有 NXOpen 调用，防止并发调用导致 UG 闪退。
  2. **双 SDK 独立编译与 UG11 适配**：`NX2506` 与 `UG11` 各自隔离编译；`UG11` 独立 Journal 保持 Python 3.4 批处理模式，不强塞 `ugraf.exe` 主线程。
  3. **基础会话绑定与事务回滚**：保留 PID/`session_epoch` 绑定校验防改错窗口，单特征失败自动 `UndoToMark` 避免遗留脏半成品。所有通信严格限制在本机回环（`127.0.0.1`）或私有 IPC，严禁暴露到公网。

## 恢复与排障

- **安装或更新中断**：若安装器已自动回滚，解除占用等原因后重试即可。若安装根遗留 `.nx-install-stage-*` 目录，先关闭相关客户端和 NX，按目录内 `transaction.json` 核对并恢复已有受管文件或清理本次新建的半成品目录，再重新安装。
- **启动或连接失败**：`STARTUP_LOAD_FAILED` 时查看配置中 `token_file` 同目录下的 `startup.last_error.txt`，检查版本匹配、DLL 解除阻止状态和 NX 运行库；`READY_TIMEOUT` 时检查 NX 窗口弹窗、许可提示和 `nx_bridge_status`；操作报许可错误时记录操作名、版本和原始返回码交许可管理员处理。
- **写入冻结或 Journal 卡死**：读操作报错不会锁死 `nx_return` 或写入；遇到写入冻结时先通过 `nx_get_operation` 排查原操作状态，再调用 `nx_unfreeze` 恢复；独立 Journal 异常退出残留 `active.json` 会随 PID 检查自动清理，仍在卡死时调用 `nx_terminate_journal` 清理 `run_journal.exe` / 监管子进程（绝不影响 `ugraf.exe`）。
- **老安装兼容**：仅配置了手动桥接、无 `launch` 字段的旧安装更新时可省略 `-LaunchShortcut`、`-DirectLaunch`、`-NxMode` 以保留原配置。自动启动与独立 Journal 依赖匹配的 `launch.nx_executable`（独立 Journal 使用同一 NX 的 `run_journal.exe`）。
