# UG-Modeling-plugins V2 功能与使用边界

**UG-Modeling-plugins V2**（运行库与插件版本均为 `2.0.0`，正式发布包 `UG-Modeling-plugins-2.0.0-v2.zip`）在实机验证基线 **NX2506（`Full`，`2506.0.0.0`）** 与 **UG11（`UG11Direct`，`11.0.0.33`）** 上同步全量对齐 **48 项**公共 MCP 工具（新增 `nx_unfreeze` 与 `nx_terminate_journal`，已移除旧版冒烟块绑定工具），并通过宽松兼容模式覆盖 **NX 11 至 NX 2612+**。安装、客户端连接（含非 Codex / Antigravity 客户端的[通用 AI 客户端自适配配置引导](../../README.md#通用-ai-客户端自适配配置引导非-codex--antigravity-环境)）、最小建模和排障步骤见[安装指南](../../README.md)。工具参数以客户端 `tools/list` 为准；连接桥接后可通过 `nx_get_capabilities` 查看当前 NX 版本、已加载适配器和可用能力。

## 版本兼容边界（NX 11 – NX 2612+）

- **实机验证基线**：仅 `UG11 (11.0.0.33)`（`UG11Direct`）与 `NX2506 (2506.0.0.0)`（`Full`）完成本机实机验证。
- **宽松版本匹配**：不再硬锁 4 段精确 `NXOpen.dll` 版本号；同主版本月度更新自动放行，`find-nx-installations.ps1`、`install.ps1`、`config.py` 与 `start-nx-global.ps1` 均接受 `major >= 11` 且 `ugraf.exe` 与 `NXOpen.dll` 主版本一致的 NX 安装。
- **默认桥接选择（`install.ps1 -BridgeFamily Auto`，默认）**：`NX 11` 与 `NX 12–2412` 绑定随包 `UG11`（`UG11Direct`）桥接；`NX 2506` 与 `NX 2512/2606/2612+` 绑定随包 `NX2506`（`Full`）桥接（`NXOpen.dll` 为弱命名 `PublicKeyToken=null`，NX 2506–2612+ 保持 `.NET Framework 4.8`）。进阶用户可通过 `-BridgeFamily UG11|NX2506` 覆盖（UG11 / NX 11 不能强制使用 `NX2506` 桥接），或用 `build-nx-bridge.ps1` + `build-reference-native.ps1` 按目标 SDK 自编 `NX<major>` 桥接。
- **兼容模式诚实声明**：除 `11.0.0.33` 与 `2506.0.0.0` 外，其余版本均运行在**兼容模式**下（未在本机逐一实机验证）；若中间或更新版本 NX 移除了已弃用 API 或改动了 `ReferenceGeometryNative.dll` 依赖的 C++ `libufun` 结构体，请针对该目标 NX SDK 重新编译。
- **NX 2612 共存说明**：在 NX 2612（Designcenter 2612）环境下，本本机 Named-Pipe/STDIO 插件与 Siemens 官方 Designcenter MCP Server 不冲突，可使用独立 MCP 服务名共存（避免同时对同一已打开零件并发写入）。

## 核心工程建模风格

- **灵活遵循工程师手工建模风格并简化步骤**：按清晰、可追溯的结构与工艺顺序组织特征树（基准 → 主体成形 → 孔、槽、扫掠、特征阵列/镜像 → 倒斜角与边倒圆），避免过度拆分，便于后续局部返工。
- **默认“设为常量”纯数值常量尺寸**：默认所有草图驱动尺寸、3D 特征参数与脚本尺寸均创建为纯数值常量（原生 `p#=<num>`），不自动重命名自定义表达式、不自动建公式关联，以便在 NX/UG 中直接双击修改；仅在用户明确要求参数化关联时才建立命名表达式或公式。
- **特征树中文语义命名与读回（可选 `feature_name`）**：14 个原生几何与特征创建工具（`nx_prepare_datum_plane`、`nx_prepare_sketch`、`nx_prepare_extrude`、`nx_prepare_revolve`、`nx_prepare_sweep`、`nx_prepare_hole`、`nx_prepare_chamfer`、`nx_prepare_edge_blend`、`nx_prepare_feature_mirror`、`nx_prepare_feature_pattern`、`nx_prepare_boolean`、`nx_prepare_spatial_curve`、`nx_prepare_thread`、`nx_prepare_helical_groove`）以及 `nx_prepare_v3_composition` 中的实体建模步骤（`extrude`、`revolve`、`prism`、`boolean`；`expression` 步骤使用表达式名 `name`）均支持可选参数 `feature_name`。`feature_name` 须为 UTF-8 非空字符串（去除首尾空白并经 NFC 规范化后长度不超过 128 个字符，不含 `\`、`:`、`*` 及 ASCII `< 0x20` 控制字符），优先使用直观中文语义名（如 `顶面基准面`、`底座轮廓草图`、`主体底座拉伸`、`主安装孔`、`外缘倒斜角`、`边倒圆`）。`nx_inspect_part` 与 `nx_inspect_sketch` 会在存在非空名称时读回 `"name"` 字段。
- **通用轻验真与视口实时刷新（S01）**：核心建模与参数编辑在 `DoUpdate` 成功后统一执行轻量一致性校验并调用 `SimpleFeatureVerification.RefreshViews(part)` 实时刷新打开的 NX/UG 窗口，使每一步建模即时可见。

## 双版本已解锁能力（R01–R20，NX2506 与 UG11 齐平）

全局 Sweep/`SKIN` 拒写限制（R01）与 UG11 硬编码特征白名单/无关曲线与约束快照传染（R09）均已移除，支持在含手工特征、复杂曲面与既有扫掠特征的真实工程零件上继续增量建模。长度单位通常为毫米，角度为度，具体以字段和零件单位为准。

- **全曲面与平面查询（R17）**：`nx_query_faces` 除自然语言方向/位置选择器与 `all_planar` 外，新增精确枚举选择器 `all_cylindrical`、`all_conical` 与 `all_faces`；返回面类型（`surface_type`）、原点、法向/轴向、半径/半角、包围盒、`face_id`（`face_journal_id`）、`face_tag` 与 `body_id`，可按 `body_id` 过滤。重开或模型变更后需重新查询。
- **基准面（R10）**：`nx_prepare_datum_plane` 支持世界帧（`origin_mm`/`normal`/`x_axis`）、独立 `DatumPlane`、`DATUM_CSYS` 内部平面（平面 JID、`<csys_id>:<plane_id>` 或 `<csys_id>:<XY|YZ|XZ>`）、实体或片体平面面，以及实体线性 `Edge` 作为角度轴/双线建面输入。
- **草图创建（R11）**：`nx_prepare_sketch` 图元上限扩展至 **256**（样条支持 4–256 个点）；`face_frame` 支持面外/孔心原点自动投影；`selector_face` 支持任意零件平面且不再强制旧版贴边距离限制；允许参考线交叉。支持主平面、自由坐标系、显式平面 `support_face_id`、选择器平面与基准面 `support_datum_plane_id`，创建后自动刷新视口。
- **5 对草图编辑工具（R13）**：双版本均支持 `nx_prepare_sketch_*` 预览与 `nx_edit_sketch_*` 一步执行：
  - `corner`：圆角或倒角（由 NX 原生草图构建器校验支持的开放曲线对：`Line`、`Arc`、`Ellipse`/`EllipticalArc`、`Spline`）。
  - `offset`：1–256 条有序曲线链偏置（`retain_original=true`），新增 `copy_count`（`1..64`，默认 `1`）与 `symmetric`（默认 `false` 对称偏置）。
  - `pattern`：1–256 条源图元（`Line`/`Arc`/整圆/`Ellipse`/`EllipticalArc`/`Spline`）的线性、矩形、圆周阵列（含源实例计数 `2..256`，矩形乘积 `<=256`）与镜像（支持 `axis_curve_id` 或自定义 `axis_origin_xy` + `axis_direction_xy`）。
  - `projection`：1–256 条源曲线或实体/片体边投影至目标草图（支持关联 `associative=true` 与独立 `false`）。
  - `reference_conversion`：1–256 条曲线（`Line`/`Arc`/整圆/`Ellipse`/`EllipticalArc`/`Spline`）或尺寸约束在 `reference` 与 `active` 间转换。
- **拉伸与旋转增强（R12）**：
  - `nx_prepare_extrude`：默认使用草图全部有效非参考曲线（`Line`/`Arc`/`Ellipse`/`Spline`），新增可选 `curve_ids`（1–256 条互异局部轮廓子集）、拔模角 `draft_angle_deg`（`(-90, 90)` 度）以及偏置/薄壁 `offset_start_mm`/`offset_end_mm`（两者同设时 `|offset_end_mm - offset_start_mm| > 1e-6 mm`）。开放几何不会被静默转为实体，片体输出须显式指定 `profile_output="sheet"` 且通过 NX 原生构建器校验；`through_all` 限于实体布尔运算。
  - `nx_prepare_revolve`：默认使用整张草图有效轮廓，新增可选 `curve_ids`（1–256 条局部子集）；绕草图面内轴（`axis_point_mm`/`axis_direction`）执行有符号角度旋转（`[-360, 360]` 度，跨度 `1e-9 < |end - start| <= 360`）。支持 `solid`/`sheet`（片体仅限 `create`）与 `create`/`unite`/`subtract`。
- **通用扫掠（R08）**：`nx_prepare_sweep` 支持圆、弧、样条及多边形等截面（含居中截面）与 1–64 条有序路径曲线（含草图路径）；`mode` 默认 `create`，并支持实体布尔 `unite`/`subtract`/`intersect`（需显式 `target_body_id`；`sheet` 仅限 `create`）。`transport` 使用原生固定方向且要求 `twist_angle_deg=0`；`linear_twist` 支持 `[-3600, 3600]` 度右手线性扭转。切入 S01 轻验真与视口实时刷新。
- **孔与标准螺纹孔（R07）**：`nx_prepare_hole` 支持 `simple`、`counterbore`、`countersink` 与 `threaded`（盲孔/通孔）。已移除出口面悬挑禁令、同轴唯一圆柱与禁分裂面限制，支持 L/U 型侧耳通孔、交叉孔与带槽孔；新增可选 `tip_angle_deg`（`0` 为平底盲孔，默认标准钻尖角 `118` 度）。`threaded` 通过本机 `nx502_Threaded_Hole_Standard.xml` 解析参数，仅含符号螺纹元数据与圆弧，不生成实体牙型（UG11 通过 `UFModl.AskSymbThreadParms` 回读）。
- **实体布尔（R16）**：`nx_prepare_boolean` 支持 1 个显式目标实体与 1–32 个互异工具实体的 `unite`、`subtract`、`intersect`（须显式传 `retain_tools`）。已移除体积严格单调回滚限制；空结果仍拒绝，等体积或零净体积变更只要 `DoUpdate==0` 且体一致即通过并刷新视口。
- **实体外螺纹与螺旋齿槽（R15）**：`nx_prepare_thread`（单头 60° 外螺纹）与 `nx_prepare_helical_groove` 均支持主轴 `axis`（`X`/`Y`/`Z`）或自定义非零 3D 矢量 `axis_direction`（二者互斥，自动单位化）。`nx_prepare_helical_groove` 的 `flank_angle_deg` 放宽至 `[0, 45)` 度（`0` 为直壁矩形槽）；取消上游草图改参排斥锁。UG11 因缺少原生 `ThreadBuilder`，采用三条螺旋样条引导扫掠再减料实现。
- **独立空间曲线（R14）**：`nx_prepare_spatial_curve` 支持世界 XYZ 下的 `line`、`arc`、`circle`，新增 3D 过点插值样条 `spline`（2–256 个点，可选 `degree` `1..5`）与 3D 螺旋线 `helix`（`pitch_mm`、`turns <= 200`、可选 `handedness`）。非零 `normal` 自动单位化、非共线 `x_axis` 自动 Gram-Schmidt 正交化（`circle` 与 `helix` 的 `x_axis` 可选）。
- **倒斜角、边倒圆、特征镜像与特征阵列（R02–R05）**：均已解除旧版单边/平行边/无子特征长方体/间隙限制并切入 S01 轻验真与实时视口刷新：
  - `nx_prepare_chamfer`：任意实体 **1–32 条**互异边及连续/链式倒斜角（`equal_distance`、`two_distances`、`distance_angle`；`reference_axis` 仅作可选向后兼容字段）。
  - `nx_prepare_edge_blend`：任意实体 **1–32 条**互异边等半径边倒圆，支持相交球角、孔口圆边、L 形内角与连续倒圆。
  - `nx_prepare_feature_mirror`：支持孔、槽、凸台、旋转、倒斜角、边倒圆等任意特征及贴面/母体镜像；可用数学平面（`plane_origin_mm` + 单位 `plane_normal`，长度误差 `<=1e-9`）或 `datum_plane_id`（支持独立基准面、`DATUM_CSYS` 内部平面或平面 `face_id`）。
  - `nx_prepare_feature_pattern`：支持在母体上直接进行线性、矩形或圆周阵列（孔/槽/凸台等）；`count1`/`count2` 为 `2..32`（矩形乘积 `<=32`），方向须为单位向量（误差 `<=1e-9`），矩形两方向须正交（点积误差 `<=1e-9`），圆周满足 `|angle_deg| * (count1 - 1) < 360`。
- **通用参数编辑（R06）**：`nx_prepare_operation` 支持编辑全量草图 `Driving` 数值尺寸（`sketch_id` + `constraint_id` + `unit`）以及 **3D 特征参数或独立表达式**（`feature_id` 和/或 `expression_name`，`unit` 可选缺省沿用表达式原生单位）。仅写入纯数值常量字面量，`DoUpdate` 成功后自动刷新视口。
- **参考分析、方案对比与 V3 组合（R20）**：
  - `nx_inspect_reference` 只读获取特征、拓扑与邻接快照（支持可选 `detail` 查询 `v3-reference-detail-v2`）；`geometry_details_complete=false` 表示不含完整修剪曲面与边曲线定义。
  - `nx_analyze_v3_reference` 基于当前已接管且完全加载的干净参考零件做快照局部规划建议（`execution_approved=false`，已放宽探索性平行度匹配容差）。
  - `nx_v3_compare_design_options` 为纯本地只读方案评估（不经桥接，兼容纯数值常量驱动）。
  - `nx_prepare_v3_composition` 支持在**非空白工作件**上增量执行 `expression`、`extrude`、`revolve`、`prism`、`boolean` 步骤（上限 **512 步 / 256 KiB（262144 字节）UTF-8 载荷**），不再强改全局公差或强制 `v3_` 表达式前缀；实体步骤支持可选 `feature_name`。
- **独立 Python Journal（R22）**：`nx_run_journal` 在无冲突 `ugraf.exe`、`run_journal.exe` 或 helper 进程时，通过独立 batch 环境执行受信任 Python 脚本（仅 `language="python"`，非沙箱，具有本机用户权限，UG11 为 Python 3.4；NX Undo 无法撤销外部文件/网络副作用）。`nx_get_journal` 为纯本地只读回读（桥接离线或 NX 运行中仍可调用，`stdout`/`stderr` 各最多回传 64 KiB；观测文件 `<=256 KiB` 内联返回，否则返回磁盘路径）。`active.json` 记录 `supervisor_pid`/`child_pid`/`started_utc`，进程已死时自动清理僵尸锁；卡死时可调用 `nx_terminate_journal`（默认 `force=true`）仅终止卡死的 `run_journal.exe`/监管子进程并清理 `active.json`，**绝不触碰 `ugraf.exe` 或 MCP 服务进程**。

## 会话、一步执行、存盘与恢复（S02–S06, R18, R19, R21, R23）

- **简化接管（S06）**：`nx_takeover` 全部参数均可选——`authorize` 默认 `true`（显式 `false` 将被拒绝），`artifact_scope` 默认 `"current_work_part"`（与 `"saved_independent_copy"` 在工作件可写时同等支持完整建模写入），`expected_part_path` 默认 `""`（仅 `saved_independent_copy` 必填），省略 `expected_pid`/`expected_session_epoch` 时自动从在线 `bridge.status` 绑定；显式传入时仍严格校验以防改错窗口。详见[会话接管合同](session/session-epoch-takeover.md)。
- **一步直执行与可选分步预览（S02b）**：全部 21 个 `nx_prepare_*` 工具均支持可选 `execute`（默认 `false`）；传 `execute=true` 可一步完成 prepare → execute → 同步等待终态并返回结果。需要审阅计划预览时，先调用 `nx_prepare_*`，再调用 `nx_execute_plan`（`wait` 默认 `true` 同步等待至终态或超时；传 `false` 立即返回后用 `nx_get_operation` 查询）。需要原生详细回读时可再调用 `nx_verify_part`。
- **存盘选项（S04, R19）**：`nx_save_copy` 支持 `in_place`（默认 `false` 另存副本，需提供绝对 `.prt` `target_path`；`true` 原位保存，可省略 `target_path`）、`allow_overwrite`（默认 `false`，覆盖已有文件须显式传 `true`，且不可覆盖源零件或另一已打开零件）、`reopen`（默认 `true` 保存并重开校验，成功后轮换 `ownership_id`/`binding_epoch`；`false` 跳过重开，若原位保存且活动部件未变则保留现有凭据且 `plans_invalidated=false`）。
- **超时与 IPC 信封（R18）**：客户端默认超时 `45.0 s`（范围 `0.1..300.0 s`），桥接信封上限 `512 KiB`（`524288` 字符），主线程派发超时 `180 s`。
- **读错误不熔断、解冻与收尾（R21, S03）**：`nx_inspect_reference`、`nx_analyze_v3_reference`、`nx_query_faces` 等只读异常仅返回普通错误，**绝不触发写熔断或锁死 `nx_return`**。发生写入超时或未知状态时应停止写入并核查结果：可用 `nx_unfreeze` 清除桥接写冻结/`UNKNOWN_FROZEN` 与本地未知操作锁（不关闭 NX、不丢弃有效所有权），也可直接调用 `nx_return` 清理冻结并归还所有权，确认 `HUMAN_OWNED` 且 `safe_for_human=true`。
- **保留的三条安全底线（R23）**：NX 主 STA 线程单飞串行队列、双 SDK 隔离编译（`M2Bridge.dll` 零 NXOpen 依赖）与 UG11 独立底层适配、基础 PID/`session_epoch` 防改错窗口及单特征失败自动 `UndoToMark` 回滚。
