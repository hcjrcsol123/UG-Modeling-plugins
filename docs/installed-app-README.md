# UG-Modeling-plugins 安装版

安装根目录的 [README](../README.md) 给出首装、重复安装、更新恢复、客户端注册（含[通用 AI 客户端自适配配置引导](../README.md#通用-ai-客户端自适配配置引导非-codex--antigravity-环境)）和最小建模操作。程序位于本目录，私有配置的位置见上一级的 `installation.json`。

本包通过 `tools/start-mcp.ps1` 为选定的 NX 启动 STDIO 服务。客户端可用 `tools/list` 查询参数，桥接连通后用 `nx_get_capabilities` 查看实际操作范围。[功能与使用边界](docs/installed-user-guide.md) · [会话接管合同](docs/session/session-epoch-takeover.md)
