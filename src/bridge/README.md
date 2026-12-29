# NX .NET 桥接

此目录包含 **UG-Modeling-plugins V2（`2.0.0`）** 的 NX2506（`Full`，`2506.0.0.0`）与 UG11（`UG11Direct`，`11.0.0.33`）／.NET Framework 4.8 本机桥接与原生建模实现。双版本已对齐全部 **48 项** MCP 公共工具（已移除旧版块参数绑定冒烟工具与 `Ug11BlockBindingAdapter.cs`，新增 `nx_unfreeze` 写门禁恢复与 Python 侧 `nx_terminate_journal`；`V3BlockBindingSnapshot` 作为内部 DTO 仍由 V3 组合复用）。通过 `session/NxFeatureNameHelper.cs` 为受支持的新建特征与草图提供可选 UTF-8 中文 `feature_name` 命名及读回；实际可用工具与参数以客户端 `tools/list` 和 `nx_get_capabilities` 为准，工具定义位于 Python 服务。功能范围与使用边界见[功能与使用边界](../../docs/installed-user-guide.md)，会话接管与故障隔离见[会话接管合同](../../docs/session/session-epoch-takeover.md)。

- **IPC 与会话底座（`M2Bridge.dll`）**：`session/BridgeServer.cs`、`session/SessionModelContract.cs`、`session/FeatureOperationContract.cs` 和 `session/JsonlHelper.cs` 维护本机 IPC（信封上限 `512 KiB`、派发超时 `180 s`）、所有权（PID / `session_epoch`）、NX 主 STA 线程单飞队列、修订、计划与操作生命周期。**`M2Bridge.dll` 严禁引用任何 `NXOpen` 或 `UFSession` 类型**。
- **NXOpen 入口与通用验真（`M2Entry.dll`）**：`session/NxEntry.cs` 接入 NXOpen adapter；`session/SimpleFeatureVerification.cs` 提供统一更新验真（`VerifyUpdate`）、实体一致性检查（`VerifyBodiesConsistent`）、双版本安全体获取（`GetFeatureBodies`，UG11 条件编译走 `BodyFeature` 强转）、`UndoToMark` 失败回滚及 `RefreshViews(part)` 视口实时刷新（仅编译进 `Full` 与 `UG11Direct*` 变体，不进入 `M2Bridge.dll`、`UG11Minimum` 或 `UG11ReadOnly`）。
- **建模与重建适配器**：`session/OpenModelAdapter.cs` 负责模型读取、建模分派、验证与保存选项（`reopen` / `allow_overwrite` / `in_place`）；`sketch/`、`solids/` 和 `geometry/` 分别组织草图、实体特征（含 `NxFeatureFactory.cs` 与 `NxHelicalFactory.cs` 等）和空间几何实现，`reference_rebuild/` 包含参考件重建的原生建模与读取实现。
- **启动入口与独立 Journal**：`session/NxStartup.cs` 通过 NX Startup 入口加载已配置的 Bridge／Entry，只建立桥接，不接管或读取模型。独立 Python Journal 的执行、陈旧锁清理与 `nx_terminate_journal` 终止逻辑位于 Python 服务（UG11 保持 Python 3.4 批处理隔离，不强塞 `ugraf.exe` 主线程）。

## 构建与语法约束

- **C# 5.0 语法红线**：`tools/build/build-nx-bridge.ps1` 使用离线 `csc.exe /langversion:5 /platform:x64 /optimize+` 编译。**禁止任何 C# 6+ 语法**（如 `$"..."`、`?.`、`?[`、`nameof(...)`、表达式体成员 `=>`、`out var`、模式匹配、自动属性初始化器）。
- **双 SDK 独立构建**：在项目根分别设置 `UGII_BASE_DIR` 并指定不同的 `-OutputDirectory` 运行 `tools/build/build-nx-bridge.ps1`（NX2506 默认 `-TargetFamily Full`，UG11 使用 `-TargetFamily UG11Direct`）。构建依赖本机 NXOpen 程序集；供应商程序集和本机构建产物不随源码分发。替换已加载 DLL 前须正常退出相关 NX 会话，禁止热替换。

## 运行约定与安全底线

- 保留三条核心安全底线：NX 主 STA 线程单飞队列、双 SDK 独立编译与 `M2Bridge.dll` 零 NXOpen 隔离、PID / `session_epoch` 会话绑定与单特征 `UndoToMark` 回滚。
- 只读错误不触发写熔断，`nx_return` 永不锁死；写结果进入 `UNKNOWN` 或冻结后先查 `nx_get_operation` 并核实状态，再调用 `nx_unfreeze` 恢复。
- 单位为毫米，公共角度字段以各工具契约为准；默认“设为常量”纯数值原生表达式（`p#=<num>`）。修改后重新查询对象标识，Tag 不跨会话复用。
- C# 包围盒接口为 `UFSession.Modl.AskBoundingBox(tag, double[])`；圆弧半径与角度采用 `double`。Python 与 C# 的 NXOpen 命名及重载不同，不能直接互换。运行和本地配置见[项目说明](../../README.md)。
