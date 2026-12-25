# UG-Modeling-plugins · Windows 安装与更新指南

本包用于已有获授权 NX 的 64 位 Windows。`release.json` 记录 UG11 和 NX2506 各自对应的 NXOpen 版本。安装器按本机实际发现的安装目录和 SDK 版本选择桥接；连接后用 `nx_get_capabilities` 确认所选版本和当前支持的建模操作。

`UG11Direct` 适用于已保存、独立且单独打开的毫米 `.prt` 文件，可从空白工作件或含受支持导入实体的工作件开始。支持平面查询（`nx_query_faces`）、创建基准面、五种草图放置方式（主平面、自由坐标系、显式指定的平面、选择器选取的平面、基准面）及多图元闭合组合轮廓。草图编辑支持圆角、倒角、偏置、阵列、镜像、投影和参考状态转换。可执行拉伸、旋转、实体布尔运算、倒斜角、边倒圆、特征镜像和特征阵列，支持简单孔、沉头孔、埋头孔、标准符号螺纹孔、单头 60° 实体外螺纹和螺旋齿槽，支持用 `nx_prepare_spatial_curve` 创建独立空间曲线（`line`、`arc`、`circle`）与用 `nx_prepare_sweep` 沿连续相切的路径创建实体或片体扫掠，并支持参考零件只读快照读取（`nx_inspect_reference`）、受控只读 V3 参考零件候选识别与边界诊断（`nx_analyze_v3_reference`）、纯本地 V3 设计方案对比（`nx_v3_compare_design_options`）、V3 组合建模（`nx_prepare_v3_composition`）以及块参数绑定（`nx_prepare_block_binding`）。可修改受支持的驱动尺寸，并另存新副本后重开。所有原生特征/草图/基准面/空间曲线创建工具及 `nx_prepare_v3_composition` 实体步骤均支持可选 UTF-8 `feature_name` 参数（<= 128 字符，优先中文，禁止 `\`、`:`、`*` 与控制字符），并在 `nx_inspect_part` / `nx_inspect_sketch` 中读回 `"name"` 字段。UG11 暂不支持装配或带外部依赖的零件。当前 `UG11Direct` 已放行全部 47/47 个工具（含均已验证的独立 Python Journal 派发 `nx_run_journal` 与持久化回读 `nx_get_journal`，用于在无交互式 NX/helper 进程时通过本机 `run_journal.exe` 执行受信任 Python 脚本并只读回读状态与观测记录；暂不支持 C# Journal）。UG11 和 NX2506 的具体支持范围见随包功能说明（`app/docs/installed-user-guide.md`）与 `nx_get_capabilities`。

## 目标机准备

| 由谁提供 | 组件与用途 |
| --- | --- |
| 目标机预装 | 64 位 CPython 3.11+（`python.exe` 在 `PATH` 中，找不到合格版本时回退 `py.exe -3`，安装器与启动器会跳过未配置的 WindowsApps 占位别名并保留 `-I -B`；服务只用标准库）；PowerShell 7.x（`pwsh.exe` 在客户端 PATH 中，用于安装和 STDIO）；Windows PowerShell 5.1（用于启动 NX 和读取系统策略）。 |
| 目标机预装 | .NET Framework 4.8 / 4.8.1；所选 UG11 或 NX2506 的 `NXBIN`、`managed` 运行库、有效许可及对应 Windows 运行组件。 |
| 发布包 | 根目录的 `install.ps1`、`release.json`、本指南；`app` 下包含 Python 服务、启动与诊断脚本、功能文档和 Codex 本地插件。 |
| 发布包预编译 | 按 `NX2506` 与 `UG11` 双系列各自提供 `4 + 1` 共 5 项（合计 10 项二进制产物）：`app/native/<系列>/M2` 含 `M2Bridge.dll`、`M2Entry.dll`、`M2JsonlHelper.exe`、`ReferenceGeometryNative.dll` 4 项，`app/native/<系列>/nx-profile/startup/M2Startup.dll` 1 项。NXOpen 由目标机已安装的 NX 提供。 |

## 从 ZIP 首装或更新

以下命令在 **PowerShell 7** 中运行。先将 ZIP 解压到独立于安装目录的文件夹，并进入含 `install.ps1` 的目录；若从网络下载，先执行 `Unblock-File -LiteralPath <ZIP路径>` 再解压。更新或重装前，先断开使用该安装的 MCP 客户端，正常保存并退出 NX、Journal 和桥接 helper。

```powershell
python.exe -I -B -c "import sys, struct; print(sys.version.split()[0], struct.calcsize('P') * 8)"
# 若 PATH 中无可用 64 位 Python 3.11+（或命中 WindowsApps 占位别名），可改用：py.exe -3 -I -B -c "import sys, struct; print(sys.version.split()[0], struct.calcsize('P') * 8)"
$PSVersionTable.PSVersion
$report = & ./app/tools/diagnostics/find-nx-installations.ps1 | ConvertFrom-Json
$report.candidates | Select-Object root, family, status
$nxRoot = Read-Host '请输入要使用的 NX 安装根目录（包含 NXBIN）'
$installRoot = Join-Path $env:LOCALAPPDATA 'NX-Sketch-MCP'
$icons = & ./app/tools/diagnostics/find-nx-launch-entries.ps1 -NxExe "$nxRoot/NXBIN/ugraf.exe" | ConvertFrom-Json
$icons.entries | Format-List name,path,argument_mode,working_directory
$iconPath = Read-Host '请输入平时能启动建模功能的那个 .lnk 的完整路径'
./install.ps1 -NxRoot $nxRoot -InstallRoot $installRoot -LaunchShortcut $iconPath
```

**按日常建模入口选择启动方式。** 上述命令会查找直接指向所选 `ugraf.exe` 的桌面/开始菜单快捷方式，也可以指定自定义 `.lnk`。`argument_mode` 区分无参数（`none`）、`-nx`（`nx`）和自定义参数（`custom`）。不要选用 Viewer 等非建模图标；运行前启动器会核对快捷方式目标版本是否仍匹配。

- 平时直接运行 `ugraf.exe -nx` 时，可跳过选图标步骤，使用 `./install.ps1 -NxRoot $nxRoot -InstallRoot $installRoot -DirectLaunch -NxMode`。
- 平时直接双击 `ugraf.exe` 时，使用 `-DirectLaunch`。
- 若企业环境依赖批处理或中转脚本配置许可，请由管理员提供同一用户下等效的直接 NX 快捷方式和许可环境。

首装请选择专用新目录。安装器会写入 `installation.json`、`mcp-config.json`、`app` 和 `sessions`，首次启动桥接时自动生成私有令牌。双版本共存时可为 UG11 和 NX2506 分别建立独立安装目录，切换版本前先归还并正常退出已连接的 NX 窗口。

**更新或重装同一版本**时，直接运行 `./install.ps1 -NxRoot $nxRoot -InstallRoot $installRoot` 即可沿用原有启动入口、私有配置、令牌和会话目录；若显式传入启动参数，需与现有配置一致。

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
请根据我的 Windows 本机环境，为当前 AI 客户端自适配配置已解压/已安装的 UG-Modeling-plugins：

1. 检查本机环境（只读）：
   - 运行 app/tools/diagnostics/find-nx-installations.ps1 识别 NX11 / NX2506 安装路径；多个候选时先向我确认目标版本。
   - 运行 app/tools/diagnostics/find-nx-launch-entries.ps1 -NxExe "<NxRoot>\NXBIN\ugraf.exe" 查看日常建模快捷方式；若我直启则记录 -DirectLaunch（或 -DirectLaunch -NxMode），否则确认目标 .lnk。
   - 检查 64 位 CPython >= 3.11（按顺序检测 PATH 中的 python.exe，跳过未配置的 WindowsApps 占位别名；无合格项时检查 py.exe -3）、pwsh.exe（PowerShell 7）、Windows PowerShell 5.1 和 .NET Framework 4.8 系列。
   - 确认独立本地安装根（建议 %LOCALAPPDATA%\NX-Sketch-MCP；双版本共存请分目录）。

2. 安装/更新运行时并离线自检：
   - 用 PowerShell 7 在解压根目录运行 ./install.ps1（首装或更新均适用，按需传 -NxRoot、-InstallRoot 及启动入口参数）。
   - 对已有源码关联安装（installation.json 含匹配的 source_root），更新请改用仓库的 tools/install/install-local.ps1。
   - 使用检出的 64 位 Python >= 3.11 运行离线冒烟检查：
     <python> -I -B "<InstallRoot>\app\tools\verify-installed-package.py" "<InstallRoot>\app"

3. 探测当前客户端配置路径与 JSON Schema 并合入 MCP 条目（不要覆盖其他服务，同一客户端只保留一个提供者）：
   - 统一入口命令：<pwsh.exe 绝对路径>，参数：["-NoProfile", "-NonInteractive", "-File", "<InstallRoot>\\app\\tools\\start-mcp.ps1"]。
   - 无需配置令牌或 NX 路径，start-mcp.ps1 会自动读取安装根目录的 <InstallRoot>\installation.json。
   - 常见 Schema 差异（修改前请先核实当前客户端实际读取的配置文件路径）：
     * mcpServers（command 字符串 + args 数组）：Antigravity、Codex（仅插件 mcp.json；用户 config.toml 使用 [mcp_servers]）、Claude Code（.mcp.json）、Claude Desktop（%APPDATA%\Claude\claude_desktop_config.json）、Cursor、Cline、Roo Code、Windsurf、Gemini CLI（~/.gemini/settings.json）等。
     * servers：VS Code / GitHub Copilot（用户 mcp.json 或工作区 .vscode/mcp.json）。
     * mcp.servers（或 mcp.<name>，以当前版本 schema 为准；"type": "local"，command 为字符串数组）：OpenCode（~/.config/opencode/opencode.json）。

4. 接入 SKILL.md 与安全/接管规则：
   - Skill 位于 <InstallRoot>\app\codex-marketplace\plugins\nx-sketch-mcp\skills\nx-modeling\SKILL.md（源码仓库位于 plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md）。
   - 边界与接管合同位于 <InstallRoot>\app\docs\installed-user-guide.md 与 <InstallRoot>\app\docs\session\session-epoch-takeover.md。
   - 按当前客户端原生机制引用或安装：SKILL.md / .agents/skills/、AGENTS.md、CLAUDE.md、.cursor/rules/、.github/copilot-instructions.md、GEMINI.md 等；Claude Desktop 不自动注入 SKILL.md，请提示我将核心规则放入 Project instructions。
   - 保留关键约束：先获授权再 nx_takeover、串行执行、UNKNOWN/停写立即停止且不重放不强关、收尾调用 nx_return。

5. 重载与确认：
   - 提示我重载/信任该 MCP 服务并核对 tools/list。
   - 仅在我授权后调用 nx_ensure_ready 与 nx_get_capabilities；汇报已修改文件、自检结果和待人工确认项。
```

## 从工具发现到最小建模

1. 在客户端查看已发现的工具清单（参数以 `tools/list` 为准）。如需在启动 NX 前确认安装完整性，可运行 `python.exe -I -B "$installRoot/app/tools/verify-installed-package.py" "$installRoot/app"`（若 `PATH` 中无可用 64 位 Python 3.11+，改用 `py.exe -3 -I -B`）。
2. 检查启动所需的本机入站防火墙规则：`& "$installRoot/app/tools/verify-m2-local-network.ps1" -NxExe "$nxRoot/NXBIN/ugraf.exe"`。若缺少规则，由管理员按需运行 `& "$installRoot/app/tools/diagnostics/block-nx-inbound.ps1" -NxExe "$nxRoot/NXBIN/ugraf.exe"`，再切回客户端身份复查至 `confirmed`。
3. 调用 `nx_ensure_ready`。返回 `STARTING` 时处理 NX 窗口中的许可或启动提示后重试；返回 `READY` 后，可用 `nx_get_capabilities` 和 `nx_bridge_status` 确认适配器与会话状态。在已连接的 NX 窗口打开独立的毫米 `.prt`（或导入 STEP 后另存为独立毫米 `.prt`）。
4. 取得用户明确授权后调用 `nx_takeover`，传入当前 PID、`expected_session_epoch`、零件绝对路径、`artifact_scope=saved_independent_copy` 和 `authorize=true`，并用 `nx_inspect_part` 获取当前修订。每次操作使用独立的 `operation_id` 和当前会话凭据。
5. 调用 `nx_prepare_sketch` 生成草图计划，经 `nx_execute_plan` 执行、`nx_get_operation` 确认完成，并用 `nx_verify_part` 回读草图 ID 和修订。
6. 调用 `nx_prepare_extrude` 选择该草图并设置拉伸方向、方式与限值，执行后查询结果并回读实体与特征。
7. 如需保存结果，调用 `nx_save_copy`（指定新路径并设 `reopen=true`），按操作结果更新 `new_ownership_id` 与 `new_binding_epoch`。收尾调用 `nx_return`，确认 `HUMAN_OWNED` 且 `safe_for_human=true`。若遇 `UNKNOWN` 或停写，立即停止写入并按原 `operation_id` 排查。

## 建模规范

- **灵活遵循工程师手工建模风格并简化步骤**：按清晰、可追溯的结构与工艺顺序组织特征树（基准、主体成形、孔/槽/镜像/阵列以及倒斜角与边倒圆等修饰特征），在“手工风格清晰度”与“步骤简洁度”之间做好平衡，方便后续尺寸与特征局部修改、关联再生及另存重开。
- **不局限于草图，按几何性质自由选用原生特征与高级建模方法**：需要后续调整的平面轮廓按需采用可编辑原生草图并补齐闭合、定位约束与驱动尺寸；基准面、孔与螺纹孔、外螺纹、螺旋齿槽、空间曲线、扫掠、拉伸、旋转、布尔、阵列/镜像、倒斜角、边倒圆、参数/块绑定，以及授权范围内的 `nx_run_journal` 复杂高级建模均可直接使用。
- **特征树命名优先使用中文**：创建基准面、草图、空间曲线及各类建模特征时，优先通过可选 `feature_name` 参数（UTF-8、<= 128 字符，禁止 `\`、`:`、`*` 与控制字符；或在授权 `nx_run_journal` 脚本中调用 `SetName`）赋予直观中文语义名（如 `顶面基准面`、`底座轮廓草图`、`主体底座拉伸`、`主安装孔`、`外缘倒斜角`、`边倒圆`），并通过 `nx_inspect_part` / `nx_inspect_sketch` 读回 `"name"`；内部对象绑定仍使用 `journal_id` 等标识。

## 恢复与排障

- **安装或更新中断**：若安装器已自动回滚，解除占用等原因后重试即可。若安装根遗留 `.nx-install-stage-*` 目录，先关闭相关客户端和 NX，按目录内 `transaction.json` 核对并恢复已有受管文件或清理本次新建的半成品目录，再重新安装。
- **启动或连接失败**：`STARTUP_LOAD_FAILED` 时查看配置中 `token_file` 同目录下的 `startup.last_error.txt`，检查版本匹配、DLL 解除阻止状态和 NX 运行库；`READY_TIMEOUT` 时检查 NX 窗口弹窗、许可提示和 `nx_bridge_status`；操作报许可错误时记录操作名、版本和原始返回码交许可管理员处理。
- **老安装兼容**：仅配置了手动桥接、无 `launch` 字段的旧安装更新时可省略 `-LaunchShortcut`、`-DirectLaunch`、`-NxMode` 以保留原配置。自动启动与独立 Journal 依赖匹配的 `launch.nx_executable`（独立 Journal 使用同一 NX 的 `run_journal.exe`）。
