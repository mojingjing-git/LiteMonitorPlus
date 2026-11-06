# 主题工作室能力边界

本文规定主题工作室能够编辑、预览与应用哪些内容，以及哪些内容不可编辑。

工作室的组件划分与数据模型见同目录 [architecture.md](architecture.md)；GPU 材质的视觉规范见 [../gpu-themes/visual-spec.md](../gpu-themes/visual-spec.md)。

---

## 1. 三个状态的归属

| 状态 | 归属方式 |
|---|---|
| 主题类型 | 由 `ThemeKindClassifier` 唯一判定：`rendering` 块存在且 `backend == "gpu"` ⇒ GPU 主题，其余 ⇒ 经典主题。`rendering` 块存在 ⇒ `backend` 必须为 `gpu`；经典主题携带的存量 `legacy`/`legacy` 块按经典容错加载并在保存时剥离，其它非法形态拒绝打开。类型之间没有第三种，也没有转换命令。 |
| 编辑目标 | `ThemeEditTarget` 只有 `Classic` 与 `GpuMain` 两个取值，且**按文档类型在打开时锁定**：打开经典主题锁定 `Classic`，打开 GPU 主题锁定 `GpuMain`。目标下拉只呈现一项且不可交互，两条入口不互通。 |
| 作用域 | `ThemePropertyScope` 只有 `None` / `Classic` / `GpuMain` / `Shared`。 |
| 实际预览路线 | 主竖向面板：GPU 主题走 `GpuThemePreviewControl`，本机不可用时预览区显示中性占位；经典主题走 GDI+ 自绘。横向面板：GPU 主题走 `UiSceneSnapshotAdapter.BuildHorizontal`，不可用时画布显示占位；经典主题走 `HorizontalPreviewControl`。任务栏：**始终常规绘制**，不进入 GPU 管线，场景适配器没有任务栏构建器。 |

预览路线与生产路线的输入不同：工作室预览不采纳生产的「GPU 材质渲染」开关，但尊重安全模式与本机 GPU 能力判定（见 [architecture.md](architecture.md) 5.6）。生产面板的路由由 `RenderingRoutePolicy.Decide` 给出三态——经典渲染、GPU 呈现、GPU 主题不可用占位；生产绘制层读取的主题恒为当前生效主题本体，不可用时改用固定中性占位配色，不派生第二套主题对象。

---

## 2. GPU 渲染参数的能力矩阵

参数来源是主题 JSON 的 `rendering.parameters`；运行时由 `MaterialRuntimeSettings.Create` 归一化，缺键或非数值回落默认值，超出取值域夹取到边界。

### 2.1 按材质分列的参数

| 参数 | 取值域 | liquid_glass | cyber_punk |
|---|---|---|---|
| `cornerRadius` | 0-64 | 26 / 工具条 30 | 固定 0 |
| `thickness` | 0-8 | 1 / 工具条 8 | 固定 0 |
| `refraction` | 0-8 | 1.6 / 工具条 8 | 固定 0 |
| `blurRadius` | 0-32 | 8 | 固定 0 |
| `clearCenterRatio` | 0-1 | 0 | 固定 0 |
| `surfaceOpacity` | 0-1 | 0.055 | 固定 1 |
| `highlight` | 0-1 | 1 / 工具条 0.72 | 固定 1 |
| `counterHighlight` | 0-1 | 1 | 固定 1 |
| `shadow` | 0-1 | 0.34 / 工具条 0.115 | 0.34 |
| `fogStrength` | 0-1 | 0.42 / 工具条 0.16 | 固定 0 |
| `tintStrength` | 0-1 | 工具条 0.038，否则取 `surfaceOpacity` | 固定 1 |
| `shadowRadius` | 0-64 | 0 / 工具条 30 | 固定 0 |
| `primaryCut` | 0-64 | 固定 0 | 14 |
| `secondaryCut` | 0-32 | 固定 0 | 9 |
| `outlineWidth` | 0-8 | 固定 0 | 1 |
| `glow` | 0-100 | 固定 0 | 12 |
| `ambientRatio` | 0-1 | 固定 0 | 0.12 |
| `panelOpacity` | 0-1 | 固定 1 | 0.965 |
| `glassStyle` | `standard` \| `floatingToolbar` | 消费 | **强制 Standard** |

**控件暴露规则**：检查器只显示该材质实际消费的参数。校验允许但运行时不消费的交叉项不得出现在对应材质的检查器里，避免「能调但无效果」。

**文件级形态参数**：`barShape` / `barHighlight` / `barSegments` / `barSegmentGap` / `barGlow` / `barHeightScale` 属于 GPU 前景进度条的可选参数，校验接受但检查器不暴露；`layout.barStyle` 仍由外观检查器编辑。

### 2.2 GPU 动效

| 参数 | 取值域 | liquid_glass 默认 | cyber_punk 默认 | 消费 |
|---|---|---|---|---|
| `motionEnabled` | 布尔 | true | true | 两者 |
| `targetFps` | 1-240 | 30 | 30 | 两者 |
| `stateTransitionMs` | 0-5000 | 180 | 140 | 两者 |
| `scannerPeriodMs` | 0-60000 | 0 | 2800 | 两者 |

### 2.3 主题前景消费（命名预设与工具条样式）

`glassStyle` 为 `floatingToolbar`，或主题声明了命名视觉预设（`nebulaAurora` / `nixieBrass` / `crtPhosphor`）时，前景由 `ThemeForegroundStyleFactory.Create` 从主题 `font.*` 与 `color.*` 派生；其余样式使用固定前景。

**字体（6 项映射）**：`Font.Family` → UI 字体族与说明文字字体族；`Font.ValueFamily` → 数值字体族与展示字号字体族；`Font.Value` → 展示字号与正文字号；`Font.Group` → 标题字号；`Font.Item` → 说明字号；`Font.Bold` → 粗体开关。

**颜色（12 项角色映射）**：`TextPrimary` → 前景主色；`TextSecondary`（为空时回退 `TextGroup`）→ 次要色；`ValueSafe` → 正常值色；`ValueWarn` → 警告色；`ValueCrit` → 危险值色；`BarLow` → 强调色与安全进度色；`BarMid` → 警告进度色；`BarHigh` → 危险进度色；`Border` → 描边色；`Shadow` → 阴影色；`BarBackground` → 轨道色；`TextGroup` → 分组标题色。

**限制**：`standard` 样式与 `cyber_punk` 使用固定前景，不消费主题的字体与颜色字段。检查器在这两种情况下不得显示主题字体与颜色控件。

### 2.4 GPU 主题不可用时的呈现

GPU 主题在本机不可用（安全模式、特效开关关闭、设备创建失败、渲染配置非法）时，面板与预览都显示**固定中性占位**，不呈现主题的任何配色，也不派生第二套经典外观：

- 占位配色是常量：`#1E2228` / `#282D35` / `#3C444F` / `#F2F4F7` / `#B4BBC4` / `#8FB4D9`（背景 / 面板 / 描边 / 正文 / 次要文字 / 强调）。正文对比度不低于 4.5、次要文字不低于 3.0，由测试锁定。
- 占位必须给出原因码。工作室预览区与生产面板都遵循同一口径；「正在重试」是设置的渲染路线状态行给出的独立状态（`Menu.RouteStatus.Retrying`），不是占位画面的文案。
- **渲染不可用不影响编辑可用性**：检查器编辑、保存、另存为与 JSON 导出在该状态下照常工作。

### 2.5 经典主题字段

经典渲染读取既有 `Theme` 属性（配色、字体、布局、阈值、背景）。现有的外观编辑面板是**硬编码行**的实现，不是元数据驱动的字段目录；`AppearanceFields.cs` 中的 `AppearanceColorText`（解析与 alpha 冻结语义）、`AppearanceThemeConfig`（`CloneConfig` / `RestoreConfig` / `CloneRendering`）、键名常量与缺省恢复模式可作为字段目录的实现参考。

---

## 3. 视图表与预览路线

| 视图 | 经典路线 | GPU 路线 | 预览覆盖 |
|---|---|---|---|
| 主竖向面板 | `UILayout` + `UIRenderer.Render` | `GpuPresentationHostController` + `GpuSceneRenderer` | 两者均有预览；GPU 不可用时预览区显示中性占位 |
| 横向面板 | `HorizontalRenderer.Render` | GPU 场景路线：`HorizontalLayout` + `UiSceneSnapshotAdapter.BuildHorizontal` | 有预览（`HorizontalPreviewControl` 或 GPU 横向场景）；不可用时同样占位 |
| 任务栏 | `TaskbarRenderer` | 同左（始终常规绘制） | 有预览（`TaskbarPreviewControl`）；颜色由设置驱动 |

经典预览使用固定模拟输入（CPU 23% / 65°、GPU 90% / 65° / 41%、内存 68%、磁盘、网络），背景是固定样例图，**不抓屏**——预览相关源码不含任何抓屏调用。两个预览控件均无命中测试：点选定位若要实现，应复用 `UILayout` 的布局结果或场景节点标识，不建第二套坐标系统。

GPU 预览在材质不变时走配置热更新并复用既有设备与 SwapChain；材质变化或主题非法才重建会话。

---

## 4. 保存与应用

| 项 | 现状 |
|---|---|
| 撤销 / 重做 | 会话是事务化的：同一路径在 800 ms 合并窗口内的连续编辑并入一个事务，上限 100 个事务或 8 MiB 快照总量，支持重做。（不在菜单入口上的 `ThemeEditorForm` 另有一套 32 个配置快照、无重做的历史。） |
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
