# UG-Modeling-plugins V2 安装版（`app` 目录）

**UG-Modeling-plugins V2**（Runtime `2.0.0` / Plugin `2.0.0`，发布包 `UG-Modeling-plugins-2.0.0-v2.zip`）实机验证基线为 **`NX2506`（`Full`，`2506.0.0.0`）** 与 **`UG11`（`UG11Direct`，`11.0.0.33`）**，提供全量 **48 个 MCP 工具**；并通过宽松兼容模式支持 **NX 11 至 NX 2612+**（`major >= 11` 且 `ugraf.exe`/`NXOpen.dll` 主版本一致，默认 `-BridgeFamily Auto`：`NX 11–2412`→`UG11`，`NX 2506+`→`NX2506`；非基线版本未在本机逐一实机验证，若 API 或 C++ `libufun` 结构体变化请按目标 SDK 重编）。

安装根目录的 [README](../README.md) 给出首装、更新恢复、客户端注册（含[通用 AI 客户端自适配配置引导](../README.md#通用-ai-客户端自适配配置引导非-codex--antigravity-环境)）、`tools/verify-installed-package.py` 离线校验（期望 `version: "2.0.0"`、`tool_count: 48`、`installed_stdio: "PASS"`）与一步直执行建模流程。本目录包含运行时程序与文档，私有配置位置见上一级的 `installation.json`。

本包通过 `tools/start-mcp.ps1` 为选定的 NX 启动本机 STDIO 服务，支持一步直执行（`nx_prepare_*(..., execute=true)` / `nx_execute_plan(..., wait=true)`）、简化接管（默认绑定当前活动工作件并保留 PID/`session_epoch` 防改错窗口底线）、非阻断读错误与 `nx_unfreeze`/`nx_terminate_journal` 恢复、多选项存盘（`reopen`/`allow_overwrite`/`in_place`）、默认纯数值常量尺寸、中文 `feature_name` 与实时视口刷新。桥接连通后可用 `nx_get_capabilities` 查看实际操作范围。[功能与使用边界](docs/installed-user-guide.md) · [会话接管合同](docs/session/session-epoch-takeover.md)
