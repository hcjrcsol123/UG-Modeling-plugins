---
name: nx-modeling
description: Connect to local Siemens NX (verified baselines NX2506 Full 2506.0.0.0 / UG11 UG11Direct 11.0.0.33; relaxed compatibility mode for NX 11-2612+) via UG-Modeling-plugins V2 (2.0.0, 48 tools), inspect the work part or imported STEP, and build or edit models with flexible manual engineering habits, default plain numeric constant dimensions, semantic Chinese feature-tree naming, real-time viewport refresh, one-step execution, and safe session return.
---

# NX 建模与会话交还（UG-Modeling-plugins V2 / 2.0.0）

本技能适用于 **UG-Modeling-plugins V2（Runtime `2.0.0` / Plugin `2.0.0`，共 48 个 MCP 工具）**。实机验证基线为 **NX2506 (`Full`, `2506.0.0.0`)** 与 **UG11 (`UG11Direct`, `11.0.0.33`)**；通过宽松兼容模式支持 **NX 11 至 NX 2612+**（`major >= 11` 且 `ugraf.exe`/`NXOpen.dll` 主版本一致；默认 `NX 11–2412`→`UG11`、`NX 2506+`→`NX2506`；非基线版本未在本机逐一实机验证，遇 API 或 C++ `libufun` 结构体变化需按目标 SDK 重编）。

## 选择安装与准备连接

1. 向用户确认本次使用的 NX 安装（`NX 11`–`NX 2612+`）、日常建模启动入口，以及是否允许启动 NX。共存环境下按用户选择锁定目标。首装时可用包内 `find-nx-installations.ps1`（自动接受 `major >= 11` 且主版本一致的安装及同主版本月度更新）与 `find-nx-launch-entries.ps1` 核对安装根、NXOpen 版本和日常启动快捷方式（保留原始参数与工作目录）；`install.ps1` 默认 `-BridgeFamily Auto`（也可按需指定 `UG11`/`NX2506`，UG11 / NX 11 不可强制使用 `NX2506` 桥接）。非基线版本处于兼容模式时向用户如实说明未逐一实机验证。切换版本或安装根时，先 `nx_return` 归还并由用户保存、正常退出当前会话。
2. 调用 `nx_ensure_ready` 准备连接（默认仅本机 IPC，绝不暴露到公网）。返回 `READY` 后，用 `nx_bridge_status` / `nx_bridge_ping` 与 `nx_get_capabilities` 确认实际版本、适配器状态、操作范围与单位。工具可见不代表当前零件或当前许可一定可执行，具体结果以桥接返回为准。
3. V2 运行底座默认操作超时 `45s`（上限 `300s`），IPC 信封上限 `512KiB`，桥接派发上限 `180s`；并保持 **R23 三条安全底线**：NX 主 STA 线程单飞队列串行派发、双 SDK 独立编译与 UG11 底层适配（UG11 独立 Journal 保持 Python 3.4 批处理，不强塞 `ugraf.exe` 主线程）、PID/`session_epoch` 窗口校验与单特征失败自动 `UndoToMark` 回滚。

## 接管工作件与确认设计意图

1. 由用户在选定 NX/UG11 窗口打开工作件；若使用 STEP，导入后设为当前工作件，建议将需写入的 STEP 派生件另存为独立 `.prt` 以保留源件。先确认当前工作件、单位、编辑范围与设计意图，多个候选或会改变结果的选择先向用户确认。对象标识取自当前查询，重开或修订变化后重新查询。
2. **简化接管（S06）**：`nx_takeover` 在 V2 中默认 `authorize=true`、`artifact_scope="current_work_part"`，且在省略 `expected_pid` / `expected_session_epoch` / `expected_part_path` 时可自动绑定当前活跃会话；需要严格防改错窗口时，仍可显式传入 `expected_pid`、`expected_session_epoch`、`expected_part_path` 进行强校验。若操作专用独立副本，可传 `artifact_scope="saved_independent_copy"`。接管后 `current_work_part` 同样支持检查、编辑与 `nx_save_copy`（按所传选项保存）。
3. 读取现状可使用 `nx_get_session`、`nx_inspect_part`、`nx_inspect_sketch`、`nx_inspect_reference`、`nx_query_faces`。写入前确认会话处于 `AI_OWNED`、`model_write_enabled=true`、`writes_halted=false`。

## 核心工程建模风格（必须遵守）

- **灵活遵循工程师手工建模风格并简化步骤**：按清晰、可追溯的工艺顺序组织特征树（如基准 → 主体成形 → 孔/槽/扫掠 → 阵列或镜像 → 倒斜角/边倒圆），平衡可读性与步骤简洁度，方便后续局部修改；允许在含手工历史特征的零件上直接增量建模。
- **按几何性质自由选用原生特征与高级方法**：需要后续调整的平面轮廓优先用原生草图（同一轮廓尽量闭合在同一草图内，做好定位与约束）；实体/曲面/空间曲线/扫掠/孔/螺纹/螺旋槽/阵列/镜像/倒角/圆角/布尔运算/V3 组合与授权范围内的 `nx_run_journal` 均可直接使用。
- **默认“设为常量”纯数值常量尺寸**：除非用户明确要求参数化公式关联，否则所有草图驱动尺寸与 3D 特征参数（拉伸范围、基准面偏置、孔径/孔深、倒斜角、边倒圆、阵列间距/角度、通用改参等）一律保持为**纯数值常量**（NX 原生系统表达式 `p#=<num>`）；不调用 `Expressions.Rename` 改成自定义名，不创建不必要的命名表达式（如 `CreateWithUnits("W=...")`）或公式右值关联，方便工程师在 NX/UG11 中直接双击尺寸修改。
- **特征树中文语义命名**：创建基准面、草图、空间曲线与建模特征时，优先传入可选 `feature_name` 参数（UTF-8、≤128 字符，不含 `\`、`:`、`*` 及控制字符；或在授权的 `nx_run_journal` 中调用 `SetName`）赋予直观中文名（如 `顶面基准面`、`底座轮廓草图`、`主体底座拉伸`、`主安装孔`、`外缘倒斜角`、`边倒圆`）。内部绑定仍使用当前查询返回的 `journal_id` 等对象标识。
- **视口实时联动**：V2 每次特征创建或参数修改 `DoUpdate` 成功后自动调用 `part.Views.Refresh()`（`RefreshViews`），确保打开的 NX/UG11 窗口实时呈现每一步建模结果。
- **STEP 重建与可编辑性验证**：按实际导入几何和用户意图分解主体与二次特征，标明实测/确认值与估算项；若要求验证可编辑性且已授权，可在独立副本中修改一项代表性尺寸或特征参数，检查草图与下游特征再生、保存并重开读回，正式交付件保持约定名义尺寸。

## V2 已全面开放的建模能力（R01–R20）

双版本（NX2506 `Full` + UG11 `UG11Direct`）均已开放以下能力（均使用轻量一致验真 + `UndoToMark` + `RefreshViews`）：

- **查询与草图基准**：
  - `nx_query_faces`（R17）：支持方向平面选择器及 `all_planar`、`all_cylindrical`、`all_conical`、`all_faces`，覆盖实体与片体。
  - `nx_prepare_datum_plane`（R10）：支持 `DATUM_CSYS` 内部平面、实体线性棱边与片体平面。
  - `nx_prepare_sketch`（R11）：单草图支持最多 `256` 个图元，`face_frame` 投影、放宽 `selector_face` 限制、允许参考线交叉。
- **孔、布尔、螺纹/螺旋槽、空间曲线**：
  - `nx_prepare_hole`（R07）：支持普通孔/沉头孔/埋头孔/螺纹孔、平底盲孔（`tip_angle_deg=0`）、出口悬挑与交叉/分裂孔。
  - `nx_prepare_boolean`（R16）：`unite`/`subtract`/`intersect`，不再因体积变化方向回滚。
  - `nx_prepare_thread` & `nx_prepare_helical_groove`（R15）：支持 `flank_angle_deg=0` 直壁槽、自定义 `axis_direction`，双版本齐平，无额外规格排斥。
  - `nx_prepare_spatial_curve`（R14）：支持 `line`/`arc`/`circle`（自动单位化/正交化方向向量），以及 3D `spline`（`points_mm`、`degree`）与 3D `helix`（`pitch_mm`、`turns`、`handedness`）。
- **倒角、倒圆、镜像、阵列**：
  - `nx_prepare_chamfer` & `nx_prepare_edge_blend`（R02/R03）：支持 `1..32` 条边与连续倒斜角/边倒圆（含球角、孔口及复杂实体）。
  - `nx_prepare_feature_mirror` & `nx_prepare_feature_pattern`（R04/R05）：支持直接以孔/槽/凸台/贴面特征为母体进行镜像或阵列，无旧版间隙限制。
- **通用改参、扫掠、拉伸/旋转、草图编辑、V3 组合**：
  - `nx_prepare_operation`（R06）：支持全部草图 `Driving` 尺寸以及通过 `feature_id` / `expression_name` 的通用 3D 特征/表达式改参（默认保持纯数值常量）。
  - `nx_prepare_sweep`（R08）：支持圆/弧/样条截面、居中截面、草图路径（`path_curve_ids`）与布尔 `mode`（`create`/`unite`/`subtract`/`intersect`）。
  - `nx_prepare_extrude` & `nx_prepare_revolve`（R12）：拉伸支持拔模角 `draft_angle_deg`、薄壁/轮廓偏置 `offset_start_mm`/`offset_end_mm`（同时设置时需 `|offset_end_mm - offset_start_mm| > 1e-6 mm`）及局部闭合环 `curve_ids`；旋转支持局部闭合环 `curve_ids`。
  - **5 对草图编辑工具**（R13，`nx_prepare_sketch_*` + `nx_edit_sketch_*`）：`corner`、`offset`（支持 `copy_count`、`symmetric`）、`pattern`（支持线性/圆形/镜像与 `axis_origin_xy`/`axis_direction_xy`）、`projection`、`reference_conversion`。
  - **V3 增量组合**（R20，`nx_prepare_v3_composition`、`nx_analyze_v3_reference`、`nx_v3_compare_design_options`）：支持在非空白已有零件上直接增量组合，上限 `512` 步 / `256KB`，无强制命名前缀限制。

## 执行方式、保存与安全归还

### 一步直执行与两步预览（S02b）

- **推荐一步直执行**：所有 `nx_prepare_*` 工具均支持 `execute=true`（默认 `false`），在当前有效 `AI_OWNED` 绑定下一次调用完成准备与执行，省去多轮往返。
- **需要预览时走两步**：先调用 `nx_prepare_*(..., execute=false)` 获取 `plan_id`，核对计划后调用 `nx_execute_plan(wait=true)`（`wait` 默认 `true`，会直接等到终态返回；传 `wait=false` 可异步发起并用 `nx_get_operation` 按原 `operation_id` 查询状态）。
- 准备、执行、核验、保存各自使用独立 `operation_id`。需要独立读回证据时，执行后调用 `nx_verify_part` 与 `nx_inspect_part` / `nx_inspect_sketch` 核对特征树、实体、尺寸、包围盒与体积。

### 存盘选项（S04）

`nx_save_copy` 支持以下可选控制：
- `reopen`（默认 `true`）：设为 `false` 可仅保存文件而不触发重开刷新；设为 `true` 时会重开并更新回执中的新绑定/修订，请用返回的新绑定继续后续操作或归还。
- `allow_overwrite`（默认 `false`）：设为 `true` 时允许覆盖已存在目标路径（覆盖失败时具备原子备份恢复）。
- `in_place`（默认 `false`）：设为 `true` 时在授权范围内对当前工作件原位保存。

### 结束归还（必须）

全部建模与核验完成后，使用当前最新有效 `ownership_id` 与 `binding_epoch` 调用 `nx_return`，确认返回 `ownership_state=HUMAN_OWNED` 与 `safe_for_human=true` 后再交还用户。若从未接管，明确告知所有权始终在用户手中。

## 故障恢复与异常处理（S03）

- **读错误不再连坐锁死**：只读查询报错不会冻结写入，也**永不锁死 `nx_return`**；任何情况下均可用当前有效绑定归还所有权。
- **写入状态未知或停写**：若遇到 `UNKNOWN`、`UNKNOWN_FROZEN` 或 `writes_halted=true`，先停止新写入并保留现场与原 `operation_id`，用 `nx_get_operation` 与 `nx_bridge_status` 核实内存/磁盘实际状态。在人工或状态核对确认安全后，可调用 **`nx_unfreeze`** 受控解除冻结继续工作或执行 `nx_return` 归还。禁止盲目重放或换号绕过。
- **Journal 僵尸锁与卡死清理**：失效的 `active.json` PID 锁会自动清理；若独立 Journal 子进程（`run_journal.exe` / supervisor）卡死，调用 **`nx_terminate_journal`**（默认 `force=true`）清理，该工具**不会触碰或结束 `ugraf.exe` 主进程**。
- **启动/许可异常**：`STARTING` 时请用户处理许可对话框或等待启动完成；`NEEDS_MANUAL_ACTION` / `FAILED` 时核对启动快捷方式、私有会话目录的 `startup.last_error.txt`、桥接状态与本机日志（勿公开令牌或私有模型信息）。
