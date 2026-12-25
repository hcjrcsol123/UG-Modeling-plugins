# UG-Modeling-plugins

## 项目导航

UG-Modeling-plugins 通过本机 STDIO 连接客户端，通过 NXOpen 桥接 Siemens NX（支持 NX2506 与 UG11）。建模对象由用户的任务和当前 NX 工作零件决定。处理 STEP（`.stp` 或 `.step`）模型时，先在 NX 中打开或导入文件，然后读取本次模型的实体和几何，选择适用的建模操作。

| 要做的事 | 入口 |
| --- | --- |
| 在已有 NX 的 Windows 上首装或更新 | [V5 交付包](artifacts/releases/UG-Modeling-plugins-0.23.1-v5.zip) · [GitHub 发布](https://github.com/hcjrcsol123/UG-Modeling-plugins) · [Windows 安装指南](docs/installed-README.md) · [产物索引](artifacts/README.md) |
| 查看功能范围、建模规范与会话合同 | [功能与使用边界](docs/installed-user-guide.md) · [会话接管合同](docs/session/session-epoch-takeover.md) |
| 在 Codex 加载插件和建模规则 | [本地插件安装](docs/installed-README.md#在-codex-中安装本地插件) · [插件清单](plugins/nx-sketch-mcp/plugin.json) · [NX 建模 Skill](plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md) |
| 在其他 AI 客户端中自适配配置 | [通用 AI 客户端自适配引导](#通用-ai-客户端自适配配置引导非-codex--antigravity-环境) · [安装版指南](docs/installed-README.md#通用-ai-客户端自适配配置引导非-codex--antigravity-环境) |
| 了解或修改 MCP 服务与桥接 | [Python 服务](src/nx_sketch_mcp/server.py) · [NXOpen 桥接](src/bridge/README.md) |
| 配置或启动服务 | [客户端配置示例](config/mcp-client.local.example.json) · [桥接配置示例](config/bridge.local.example.json) · [STDIO 入口](tools/runtime/mcp_stdio.py) |
| 识别本机 NX 或排查连接故障 | [安装检测与故障定位](#安装检测与故障定位) · [安装与桥接诊断脚本](tools/diagnostics/) |
| 构建、打包或更新已有安装 | [编译桥接](tools/build/build-nx-bridge.ps1) · [编译原生参考几何](tools/build/build-reference-native.ps1) · [组装 V5 发布包](tools/build/build-release.ps1) · [本地更新脚本](tools/install/install-local.ps1) |
| 运行离线测试 | [测试目录](tests/) · [安装器测试](tests/installation/test_install.py) |

公共工具的参数可通过 `tools/list` 查询。连接后用 `nx_get_capabilities` 确认版本和已装入的适配器。NX2506（`Full` / `native_model`）与 UG11（`UG11Direct` / `ug11_direct`）均已对齐全部 47 项公共工具，覆盖基准面、草图与草图编辑（圆角、倒角、偏置、阵列/镜像、投影与参考状态转换）、拉伸和旋转、孔与标准螺纹孔、实体外螺纹与螺旋齿槽、实体布尔、倒斜角和边倒圆、特征镜像和阵列、空间曲线与扫掠，以及参考几何分析、设计方案对比、组合重建、块参数绑定和独立 Python Journal（`nx_run_journal` / `nx_get_journal`）。

建模时遵循灵活手工风格与步骤简化原则，不局限于草图，按几何性质选用原生特征或高级建模方法；全部 14 个原生几何/特征创建工具及 `nx_prepare_v3_composition` 实体步骤均支持可选 UTF-8 `feature_name` 参数（<= 128 字符，优先中文，禁止 `\`、`:`、`*` 与控制字符），并在 `nx_inspect_part` / `nx_inspect_sketch` 中读回 `"name"` 字段。详细几何条件与边界见[功能与使用边界](docs/installed-user-guide.md)。

## 环境与构建

以下是开发机的构建步骤。发布包用户直接使用预编译桥接，目标机需预装 64 位 Python 3.11 及以上（CPython 3.11+；安装器与启动器会按顺序检查 `PATH` 中可用的 `python.exe`，跳过未配置的 WindowsApps 占位别名，若未找到则回退 `py.exe -3`，并保留 `-I -B`）、PowerShell 7.x、Windows PowerShell 5.1、.NET Framework 4.8 系列及所选的匹配 NX 和许可。开发机另需匹配的 NXOpen/UGOPEN SDK 和 C#、C++ 编译工具。

在仓库根目录，以本机 NX 根目录替换示例路径：

```powershell
$env:UGII_BASE_DIR = 'C:\Path\To\NX2506'
$BridgeBuild = 'C:\Path\To\NewEmptyBridgeBuild'
pwsh -NoProfile -File tools/build/build-nx-bridge.ps1 -OutputDirectory $BridgeBuild
pwsh -NoProfile -File tools/build/build-reference-native.ps1 -OutputDirectory $BridgeBuild
```

双版发布包分别读取在不同目录构建的 NX2506 和 UG11 制品，并核对实际编译记录的 SDK 版本。`UG11Direct` 构建 UG11 正式直接建模桥接。给两个系列选不同的输出目录，为 ZIP 选新的文件名：

```powershell
$env:UGII_BASE_DIR = 'C:\Path\To\NX11'
$Ug11Build = 'C:\Path\To\NewEmptyUg11Build'
pwsh -NoProfile -File tools/build/build-nx-bridge.ps1 -TargetFamily UG11Direct -OutputDirectory $Ug11Build
pwsh -NoProfile -File tools/build/build-reference-native.ps1 -OutputDirectory $Ug11Build
$nx2506Build = Get-Content -Raw "$BridgeBuild/bridge-build.json" | ConvertFrom-Json
$ug11BuildInfo = Get-Content -Raw "$Ug11Build/bridge-build.json" | ConvertFrom-Json
pwsh -NoProfile -File tools/build/build-release.ps1 -BuildRoot $BridgeBuild -NxOpenVersion $nx2506Build.nxopen_version -Ug11BuildRoot $Ug11Build -Ug11NxOpenVersion $ug11BuildInfo.nxopen_version -OutputZip .\UG-Modeling-plugins-0.23.1-v5.zip
```

## 安装检测与故障定位

在项目根的 PowerShell 中运行以下只读命令。第一条从环境变量、Windows 安装登记和常用目录发现候选。第二条演示显式给定目录并选择其中一版，请替换为本机实际路径。

```powershell
./tools/diagnostics/find-nx-installations.ps1
$roots = @('C:\Path\To\NX11', 'C:\Path\To\NX2506')
$report = ./tools/diagnostics/find-nx-installations.ps1 -NxRoot $roots -SelectRoot $roots[0] | ConvertFrom-Json
$report | Select-Object result, selected_root
```

输出为 JSON。单个已识别版本返回 `selected` 和 `selected_root`。发现多个候选时返回 `selection_required`，可用 `-SelectRoot` 指定其中一个。找不到 NX 时返回 `not_found`，可用 `-NxRoot` 指向包含 `NXBIN` 的目录。对于 `installation_unconfirmed` 或 `selection_unconfirmed`，查看 `candidates[].missing`、`files` 和 `reason`。所选根仅用于本次报告。启动器实际使用现有配置中的 `launch.nx_executable`。

检测读取 `ugraf.exe`、`run_journal.exe`、`NXOpen.dll`、`NXOpen.UF.dll`、`NXOpen.Utilities.dll` 和 `NXOpenUI.dll`。版本族由 `ugraf.exe` 和 `NXOpen.dll` 的文件版本共同识别。`license_environment.sources` 只列可见变量的名称及来源。具体操作的许可要由所选 NX 会话的实际调用确认。

| 观察到的结果 | 如何处理 |
| --- | --- |
| `LAUNCH_CONFIGURATION_INVALID` 或 `STARTUP_LOAD_FAILED` | 按返回消息检查启动配置、所选可执行文件和所需 DLL。桥接装入失败时，在配置的 `token_file` 所在目录就地查看 `startup.last_error.txt`，核对本次进程和目标 NX 版本。 |
| `READY_TIMEOUT` 或 `BRIDGE_TIMEOUT` | 检查所选 NX 窗口是否有待处理的对话框，用 `nx_bridge_status` 检查本机桥接。启动或管道超时单独出现时，许可和网络原因均待确认。 |
| NX 或许可管理器明确报告许可服务器无法连接 | 保留原始数值码，交许可管理员核查许可服务和目标机到服务的连接。无需转发完整许可配置。 |
| 某项操作明确报告所需许可功能缺失或不可用 | 记录操作、NX 版本和实际返回码，请许可管理员核查该功能的授权和可用席位。结论限于该操作。 |
| `INBOUND_ISOLATION_UNAVAILABLE` | 查看启动器返回的 `network_diagnostic`。按下方命令读取所选可执行文件的生效策略，必要时由网络管理员处理。该检查只涉及 NX 入站 TCP 规则，许可服务器连接另查。 |
| 操作返回 `UNKNOWN` 或 `writes_halted` | 停止后续写入，使用原 `operation_id` 查询 `nx_get_operation` 并检查可能的副作用。不得重放或自动解冻。 |

需要单独排查防火墙时，可从已选报告取得实际程序路径。报告含状态、原因、下一步和可用的 Windows 错误标识。未确认启动所需策略时，脚本输出 JSON 后报错。

```powershell
if ($report.result -eq 'selected') {
    $selected = $report.candidates | Where-Object { $_.root -eq $report.selected_root }
    ./tools/diagnostics/verify-nx-local-network.ps1 -NxExe $selected.files.ugraf.path
}
```

## 连接与现有安装更新

Codex 使用发布包安装器提供的[本地插件](docs/installed-README.md#在-codex-中安装本地插件)注册 STDIO 服务，每套 Codex 配置选择一套实际 NX 安装。其他 MCP 客户端可参考 `config/mcp-client.local.example.json`，填入安装后的绝对路径。开发人员从源码运行时可使用 `config/bridge.local.example.json`，填写自己的桥接路径，并按以下方式启动。真实配置、令牌和模型应保存在私有位置。

```powershell
$ProjectRoot = (Resolve-Path .).Path
python -B "$ProjectRoot\tools\runtime\mcp_stdio.py" --config "$ProjectRoot\config\bridge.local.json"
```

自动启动另需本机 NX 可执行文件、启动 profile 和对应的绝对路径配置。`launch.nx_executable` 指向 `ugraf.exe`，`launch.startup_directory` 指向专用 profile 的 `startup` 目录，其中的启动 DLL 只能是 `M2Startup.dll`；需要正确部署桥接程序集及私有会话配置。启动器从本机非空 Process、User、Machine 值按序继承 `SPLM_LICENSE_SERVER` 和 `UGII_LANG`。不会自动发现 NX 路径。

`tools/install/install-local.ps1` **只更新已经配置好的安装**，要求安装根已有 `installation.json`，且其 `source_root` 匹配当前源码树；它不创建首次安装、客户端注册、配置或令牌。默认安装根为 `$env:CODEX_HOME\nx-sketch-mcp`，未设置时为当前用户目录下 `.codex\nx-sketch-mcp`。请先正常保存并关闭 NX、Journal 和 helper，再构建并运行：

```powershell
pwsh -NoProfile -File tools/install/install-local.ps1 -BuildRoot $BridgeBuild -Version 0.23.1
```

更新后重新连接 MCP 客户端以加载版本与工具 schema。新部署可从最终 ZIP 根目录运行 `install.ps1`。

## 通用 AI 客户端自适配配置引导（非 Codex / Antigravity 环境）

核心运行时（`app\tools\start-mcp.ps1` → 纯标准库 Python STDIO MCP 服务 + `plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md`）在 Windows 上与具体客户端解耦；`plugins/codex-marketplace` 仅是随包默认打包形式。因此无需重装专门的多客户端安装包，Claude Code、Claude Desktop、Cursor、VS Code / GitHub Copilot、Gemini CLI、Cline、Roo Code、Windsurf、OpenCode 及其他支持本机 STDIO MCP 的 Windows 客户端均可复用同一套运行时。

可将以下引导说明直接发给用户正在使用的 AI 助手，由其先检查本机环境并按当前客户端格式完成自适配配置（未经用户确认不要覆盖已有配置、不要自动启动或强关 NX）：

```text
请根据我的 Windows 本机环境，为当前 AI 客户端自适配配置 UG-Modeling-plugins（NX 建模 MCP 服务）：

1. 检查本机环境（只读）：
   - 运行 tools/diagnostics/find-nx-installations.ps1（安装版位于 app/tools/diagnostics/）识别本机 NX11 / NX2506 目录；若检测到多版本，先向我确认目标版本。
   - 运行 find-nx-launch-entries.ps1 -NxExe "<NxRoot>\NXBIN\ugraf.exe" 查看日常建模快捷方式；若我平时直启则记录 -DirectLaunch / -NxMode，否则确认目标 .lnk 路径。
   - 检查 64 位 CPython >= 3.11（按顺序检测 PATH 中的 python.exe，跳过 WindowsApps 占位别名；无合格项时检查 py.exe -3）、PowerShell 7（pwsh.exe）、Windows PowerShell 5.1 与 .NET Framework 4.8 系列。
   - 确认独立本地安装根（建议 %LOCALAPPDATA%\NX-Sketch-MCP；双版本共存请分目录，例如单独目录区分 UG11 与 NX2506）。

2. 安装或更新独立运行时并做离线自检：
   - 首装或从发布包更新：在 ZIP 根目录用 PowerShell 7 运行 install.ps1（即源码 tools/install/install-release.ps1），传入 -NxRoot、-InstallRoot 及选定的启动入口参数。
   - 仅更新已有源码关联安装（installation.json 中 source_root 匹配当前仓库）：关闭 NX/客户端后运行 tools/install/install-local.ps1。
   - 用检出的 64 位 Python >= 3.11 执行：
     <python> -I -B "<InstallRoot>\app\tools\verify-installed-package.py" "<InstallRoot>\app"
     确认离线 STDIO 冒烟通过（不启动 NX）。

3. 探测当前 AI 客户端的实际配置路径与 JSON Schema 并合入 MCP 项（保留已有项，同一客户端只保留一个提供者）：
   - 启动命令：<pwsh.exe 绝对路径>（若客户端 PATH 含 pwsh.exe 也可直接核实）
   - 参数数组：["-NoProfile", "-NonInteractive", "-File", "<InstallRoot>\\app\\tools\\start-mcp.ps1"]
   - 无需在客户端配置中写入令牌或 NX 路径（start-mcp.ps1 会自动读取安装根目录的 <InstallRoot>\installation.json）。
   - 常见 Schema 差异（请先核实当前客户端实际生效的配置文件路径再编辑）：
     * mcpServers（command 字符串 + args 数组）：Antigravity、Codex（仅插件 mcp.json；用户 config.toml 使用 [mcp_servers]）、Claude Code（.mcp.json）、Claude Desktop（%APPDATA%\Claude\claude_desktop_config.json）、Cursor、Cline、Roo Code、Windsurf、Gemini CLI（~/.gemini/settings.json）等。
     * servers：VS Code / GitHub Copilot（用户 mcp.json 或工作区 .vscode/mcp.json）。
     * mcp.servers（或 mcp.<name>，以当前版本 schema 为准；"type": "local"，且 command 为字符串数组）：OpenCode（~/.config/opencode/opencode.json）。

4. 接入建模 Skill 与安全/接管规则：
   - 源文件：仓库 plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md（安装版位于 <InstallRoot>\app\codex-marketplace\plugins\nx-sketch-mcp\skills\nx-modeling\SKILL.md）；规则参考 docs/installed-user-guide.md 与 docs/session/session-epoch-takeover.md（安装版位于 <InstallRoot>\app\docs\）。
   - 按当前客户端原生机制接入：SKILL.md / .agents/skills/、AGENTS.md、CLAUDE.md、.cursor/rules/、.github/copilot-instructions.md、GEMINI.md 等；Claude Desktop 无自动 SKILL.md 注入，请提示我将其写入 Project instructions 或在会话中引用。
   - 务必保留安全与接管约束：先授权再 nx_takeover、串行执行、UNKNOWN/停写立即停止且不重放不强关、完成后 nx_return。

5. 重载与最小验证：
   - 提醒我重载/信任客户端以加载工具清单（tools/list）。
   - 仅在我明确同意后调用 nx_ensure_ready 与 nx_get_capabilities 确认版本和适配器；报告修改过的配置文件、已验证项及待我手动确认项。
```

## 基本使用

1. 调用 `nx_ensure_ready` 准备或复用连接；`nx_bridge_status` 和 `nx_bridge_ping` 用于诊断。未加载桥接的普通 NX 会话可能要求人工处理。
2. 经用户明确授权后，`nx_takeover` 指定目标零件路径、进程和作用域；使用当前返回的所有权、绑定和修订凭据（严格接管协议见[会话接管合同](docs/session/session-epoch-takeover.md)）。
3. 对支持的操作准备计划（可按需传入中文 `feature_name`），执行并通过 `nx_get_operation` 查询，再用 `nx_verify_part` 独立回读。保存副本需满足相应作用域和重新打开条件。
4. 使用 `nx_return` 安全交回人工。结果为 UNKNOWN 或停写时停止写入，不重放、不自动解冻；先核查实际状态和副作用。不要跨会话复用 Tag 或操作凭据。

真实 NX 操作需串行，禁止热替换已加载的 DLL 或强制终止 NX。详细接口、建模规范与边界见[功能与使用边界](docs/installed-user-guide.md)与 [NX 建模 Skill](plugins/nx-sketch-mcp/skills/nx-modeling/SKILL.md)。
