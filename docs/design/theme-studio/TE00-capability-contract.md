# 主题工作室能力边界

本文规定主题工作室能够编辑、预览与应用哪些内容，以及哪些内容不可编辑。

工作室的组件划分与数据模型见同目录 [architecture.md](architecture.md)；GPU 材质的视觉规范见 [../gpu-themes/visual-spec.md](../gpu-themes/visual-spec.md)。

---

## 1. 三个状态的归属

| 状态 | 归属方式 |
|---|---|
| 主题准入 | 由 `ThemeKindClassifier` 唯一判定：`rendering` 对象存在且 `backend == "gpu"` ⇒ `ThemeKind.Gpu`，其余归为 `ThemeKind.Unsupported` 并拒绝打开。 |
| 编辑目标 | `ThemeEditTarget` 仅包含 `GpuMain`。 |
| 作用域 | `ThemePropertyScope` 包含 `None` / `GpuMain` / `Shared`。 |
| 实际预览路线 | 主竖向与横向面板统一由 `ThemePreviewControl` 托管 `GpuThemePreviewControl`（竖向走 `UiSceneSnapshotAdapter.Build`，横向走 `BuildHorizontal`），本机不可用时显示中性占位；任务栏形态恒由 `TaskbarPreviewControl` + `TaskbarRenderer` 独立常规绘制，不进入 GPU 管线。 |

预览与生产面板在固定输入与桌面捕获上分离：工作室预览恒为固定输入且尊重安全模式与本机 GPU 能力预探测（见 [architecture.md](architecture.md) 5.6）；生产面板路由由 `RenderingRoutePolicy.Decide` 给出 `GpuFixedInput`、`GpuLiveBackground` 或 `GpuUnavailable` 占位，不可用时采用固定中性占位配色。

---

## 2. GPU 渲染参数的能力矩阵

参数来源是主题 JSON 的 `rendering.family`、`rendering.parameters` 与 `rendering.motion`，全部元数据、取值域、基础/高级分层与默认值统一由 `ThemeSchemaRegistry` 提供，工作室检查器与 `LiteMonitor.Cli` 共享同一单一真源。

### 2.1 按 6 大着色器家族暴露的参数

- **切换入口**：检查器顶部提供 `rendering.family` 下拉切换（`liquid_glass` / `cyber_hud` / `vapor_synth` / `nixie_brass` / `crt_terminal` / `frosted_minimal`），切换时收起下拉并按新家族动态重建可见参数。
- **按需暴露**：每个家族仅暴露运行时实际消费的光学、材质、后处理、进度条与 Sparkline 趋势图参数，并通过工具栏「高级光学」开关按 `ThemeParameterTier`（基础 / 高级）分层展示。
- **前景进度条与趋势图**：`barShape` / `barHighlight` / `barSegments` / `barSegmentGap` / `barGlow` / `barHeightScale`、`headerPlacement` 与 `sparklineEnabled` / `sparklineStyle` / `sparklineHeight` / `sparklineGlow` 均纳入开放 Schema，可在工作室高级光学层与主题 JSON 中直接编辑。

### 2.2 GPU 动效

| 参数 | 取值域 | 消费说明 |
|---|---|---|
| `motionEnabled` | 布尔 | 动效总开关；关闭后静态非透传主题在首帧收敛后自动进入 GPU 空闲休眠 |
| `targetFps` | 1-240 | 活跃动画或实时捕获时的目标帧率 |
| `stateTransitionMs` | 0-5000 | 状态切换过渡时长 |
| `scannerPeriodMs` | 0-60000 | 扫描线周期（`0` 关闭） |

### 2.3 全家族主题前景消费

所有 6 大着色器家族统一经由 `ThemeForegroundStyleFactory.Create` 消费主题 `font.*`（6 项字体族/字号/加粗映射）与 `color.*`（15 项完整调色板映射），不再存在锁定固定前景的材质分支。

### 2.4 GPU 不可用时的呈现

本机 GPU 不可用（安全模式、设备创建失败、渲染配置非法）时，主面板与工作室预览均显示固定中性占位（配色常量取自 `LegacyFallbackStyleResolver`），给出原因码；检查器编辑、保存、另存为与 JSON 导出仍照常工作。

---

## 3. 视图表与预览路线

| 视图 | 渲染管线 | 预览与导出覆盖 |
|---|---|---|
| 主竖向面板 | `GpuPresentationHostController` + `GpuSceneRenderer` + `UiSceneSnapshotAdapter.Build` | `GpuThemePreviewControl`（支持 5 种背景预设与实时 GPU 遥测） |
| 横向面板 | `GpuPresentationHostController` + `GpuSceneRenderer` + `UiSceneSnapshotAdapter.BuildHorizontal` | `GpuThemePreviewControl`（横向模式） |
| 任务栏 | `TaskbarRenderer`（独立轻量常规绘制） | `TaskbarPreviewControl`；颜色由设置驱动 |
| 效果图导出与市场卡片快照 | `OffscreenThemeRenderer`（纯离屏 D3D11/D2D 1.1） | 零隐藏窗体，支持竖向/横向与多 DPI |

---

## 4. 保存与应用

| 项 | 现状 |
|---|---|
| 撤销 / 重做 | 会话是事务化的：同一路径在 800 ms 合并窗口内的连续编辑并入一个事务，上限 100 个事务或 8 MiB 快照总量，支持重做 |
| 原子写入 | 全部写盘共用 `ThemeFileService` 的 SafeWrite 核心：同目录 `.litemonitor-tmp` 临时文件 → 落盘刷新 → `File.Replace`（目标不存在则移动）→ 失败删除临时文件；绝不先删目标 |
| 故障注入 | `TempFileWriter` / `TargetReplacer` 为 internal 委托，配 `ResetTestHooks` |
| 外部修改冲突 | 会话记录源文件 SHA-256，保存前比对磁盘摘要 ⇒ 标记 `ExternalConflict` 并给出覆盖 / 另存副本 / 取消三路选择；恢复副本必须先另存为新主题 |
| 另存为 | 同名主题已存在时失败，不覆盖既有文件；新路径写入成功后才切换文档身份 |
| 默认值物化 | 保存与导出都在源 JSON 上打路径补丁：未触碰的字段（含未知扩展键）原样保留，模型缺省值不物化进文件；`thresholds` 的覆盖不落盘 |
| 保存后应用 | 工作室经 `IThemeApplyGateway`（实现是 `AppActionsThemeApplyGateway`）按「文件预检 → Settings 持久化 → 运行时应用」三阶段编排，不反射主窗体私有状态；保存失败不进入应用 |
| 同名重载 | `UIController.ApplyTheme` → `ThemeManager.Load` → 缩放 → 主题变更通知 → 任务栏样式重载 → 新建 `UILayout` → 释放旧字体；运行态只持有主题本体这一份外观，GPU 主题不可用时由绘制层改用固定中性占位配色 |

---

## 5. GPU 启动保护归属

`GpuStartupGuard` 的 `Shared` 是进程级单例，状态目录 `%LocalAppData%\LiteMonitor++\gpu-startup`，按安装目录的 SHA-256 命名标记文件。

- pending 标记在**首次**尝试开始时写入，最后一个尝试终结且集合清空时删除。
- 启动时发现 pending 即进入保守模式，此后**拒绝一切新尝试**。
- `AbandonAttemptPreservingPending` 只注销尝试、**故意保留 pending**，使下一次进程启动进入保守模式。
- 生产宿主 `GpuPresentationHostController` 使用 `Shared`；编辑器预览使用独立的 `GpuThemePreviewControl.PreviewGuard`（状态目录 `%LocalAppData%\LiteMonitor++\gpu-startup-preview`）；导出链与市场卡片快照各用一次性临时目录守卫，用完即删。
- 由此得到的约束：**预览不写生产的 pending，也不消费或清除生产崩溃标记** ⇒ 预览异常只会让预览自身进入保守模式，不连坐主窗体的下一次启动；反之主窗体进入保守模式也不拒绝预览。
- 保守状态同时约束能力预探测：`GpuCapabilityProbe` 在守卫处于保守态时**不探测**，返回 `Unknown`，把 GPU 能力判定交还宿主启动事实。

---

## 6. 缩放约束

.NET 8 WinForms 在 PerMonitorV2 下，`AutoScaleMode.Dpi` 配合 `AutoScaleDimensions=(96,96)` **不会**重缩放代码里显式设置的 `ClientSize`。窗口缩放必须采用在句柄创建后读取 `DeviceDpi`、经唯一换算入口折算全部几何的方式（`AutoScaleMode.None`）。

窗口自摄用运行期 `DrawToBitmap`，不用屏幕拷贝——混合 DPI 多显示器下 `CopyFromScreen` 的坐标会错位，且会摄入窗口外的桌面内容。
