# STDIO 接入（UG-Modeling-plugins V2 / 2.0.0）

入口为 `tools/runtime/mcp_stdio.py`；基于 Python 3.11+（64 位）标准库，使用 `-I -B` 隔离并禁止生成字节码缓存；协议为 UTF-8 JSONL，`stdout` 仅输出协议消息，诊断信息走 `stderr`。客户端 `args` 为：`-I`、`-B`、入口脚本绝对路径、`--config`、配置文件绝对路径。

`config/` 提供配置模板，连接字段包含 `pipe_name`、`token_file`、`helper_path`、`timeout_seconds`（默认 `45.0`，范围 `0.1..300.0`）及可选 `launch` 启动配置，不包含 token 明文。桥接信封上限为 `512 KiB`（`524288` 字符），主线程派发超时 `180 s`。

- Entry 未加载或 token 文件不存在时返回 `BRIDGE_NOT_READY`；超时不表示 NX 操作已取消。
- 只读查询异常不会触发写熔断或锁死 `nx_return`。
- 写入超时或结果未知时先核查状态，不要盲目重放；需要恢复时可调用 `nx_unfreeze` 解冻或 `nx_return` 安全归还，卡死的独立 Journal 子进程用 `nx_terminate_journal` 清理（不影响 `ugraf.exe`）。
- 能力、加载、接管与验收说明见[项目说明](../../README.md)。桥接状态与连通性可通过 `nx_bridge_status`、`nx_bridge_ping` 与 `nx_get_capabilities`（双版本 48 项工具）查询。
