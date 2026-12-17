# 渲染路线与 GPU 渲染架构

本文描述 LiteMonitor++ 当前生效的渲染架构：主面板纯 GPU 渲染路线与不可用占位的判定顺序、Direct3D 11 / Direct2D GPU 渲染栈的分层与数据流、材质参数体系、跨模块共享的渲染合同、线程与所有权规则、性能测量口径、支持矩阵，以及 DXGI 实时桌面捕获链。

适用对象是在本仓库上开发、评审与排障的工程师。不在本文范围：任务栏独立轻量绘制细节、单个传感器的采集算法、主题 JSON 的业务字段语义、插件与 Web 服务的协议细节。

---

## 1. 模块边界与依赖方向

### 1.1 渲染相关目录的职责归属

| 目录 | 职责 | 代表类型 |
| --- | --- | --- |
| `src/Rendering/Contracts/` | 渲染层的跨模块共享合同：版本号、枚举、场景快照、背景帧租约、输出描述 | `RenderContracts.cs` 中的 `RenderingContractVersion`、`SceneBackgroundMode`、`SceneSnapshot`、`IBackgroundFrameSource`、`IBackgroundFrameLease`、`FixedBackgroundInput` |
| `src/Rendering/Configuration/` | 主题渲染配置、统一 Schema 注册表、GPU 主题判定、路线判定、材质运行参数、句柄代次、启动守卫 | `ThemeRenderingConfig`、`ThemeSchemaRegistry`、`ThemeKindClassifier`、`RenderingRoutePolicy`、`MaterialRuntimeSettings`、`WindowHandleGeneration`、`GpuStartupGuard` |
| `src/Rendering/Gpu/Device/` | D3D11 设备生命周期、GPU 能力预探测、适配器选择、资源账本 | `D3D11DeviceService`、`GpuCapabilityProbe`、`GpuAdapterSelector`、`GpuResourceLedger`、`GpuDeviceLifecycle` |
| `src/Rendering/Gpu/Surface/` | 呈现表面抽象与零依赖 DirectComposition 原生 COM 桥接 | `IPresentationSurfaceTarget`、`HwndSwapChainTarget`、`CompositionSwapChainTarget`、`OffscreenSurfaceTarget`、`DirectCompositionBridge` |
| `src/Rendering/Gpu/Pipeline/` | 多 Pass 渲染图、帧常量与 `StructuredBuffer<CardGpuData>` 编排 | `GpuRenderGraph`、`RenderGraphFrameConstants`、`CardGpuData` |
| `src/Rendering/Gpu/Foreground/` | 前景绘制命令（内置标题、300° 圆环仪表、悬停摘要徽章、90 秒内联趋势图与 Sparkline）与持久化 Direct2D 1.1 双通道绘制 | `ForegroundDrawList`、`Direct2DForegroundPainter` |
| `src/Rendering/Gpu/Taskbar/` | Windows 11+ 任务栏 DirectComposition + Direct2D 1.1 透明合成渲染器（`Clean` / `GlassPill` / `MiniSparkline`） | `TaskbarDirect2DRenderer`、`TaskbarVisualStyleMode` |
| `src/Rendering/Gpu/Geometry/` | 面板几何、外阴影留白单源度量与颜色换算 | `PanelGeometry`、`PanelFrameMetrics` |
| `src/Rendering/Gpu/Effects/` | 帧调度、脏驱动空闲休眠调度器、最新帧邮箱、动效时间线 | `FrameScheduler`、`RenderDemandTracker`、`LatestFrameMailbox<T>`、`MaterialMotionTimeline` |
| `src/Rendering/Materials/` | 材质常量布局、全家族主题前景样式派生、工具栏固定背景 | `MaterialFrameConstants`、`SceneMaterialLayoutBuilder`、`ThemeForegroundStyleFactory`、`ToolbarPreviewSurface` |
| `src/Rendering/Scene/` | UI 状态到场景快照的适配（单列、Bento 双列网格、横屏、短期与插件趋势采样、悬停与 90s 展开遥测）与快照构建 | `UiSceneSnapshotAdapter`、`SceneSnapshotBuilder` |
| `src/Rendering/Capture/` | GPU 路线的 HDR 感知 DXGI 桌面捕获（`DuplicateOutput1` + CCD `SDRWhiteLevel`）与零 WDA 多显示器壁纸光学底图服务 | `DesktopDuplicationFrameSource`、`DisplayConfigHdrHelper`、`WallpaperBackdropService` |
| `src/Rendering/Presentation/` | 呈现宿主、呈现会话、主渲染器、纯离屏主题渲染器、降级与清理策略 | `GpuPresentationHostController`、`PresentationSession`、`GpuPresentationSessionOwner`、`GpuSceneRenderer`、`OffscreenThemeRenderer`、`GpuFailureFallbackScheduler` |
| `src/Rendering/Power/` | 显示节奏与采样节奏的纯策略 | `PowerPolicy`、`PowerDisplayScheduler` |
| `src/Rendering/LegacyFallbackStyleResolver.cs` | GPU 不可用占位呈现的中性配色常量（占位面板、窗口底色与 Web 快照共用） | `LegacyFallbackStyleResolver` |

### 1.2 依赖方向

- **`src/Rendering` 不得依赖 `src/UI`。** 渲染层只消费不可变数据（`SceneSnapshot`、`RenderGenerations`、`MaterialRuntimeSettings`）与 Win32/DXGI 句柄，不得持有 `Control`、`MetricItem`、GDI 画刷或窗口对象。
- **路线判定是纯函数。** `RenderingRoutePolicy.Decide` 的输入是 `RenderingRouteRequest`（纯值），输出是 `RenderingRouteDecision`（纯值），不读系统状态、不创建 GPU 资源，可被确定性单测覆盖。
- **`src/UI` 是渲染路线的消费方与编排方。** `UIController` 组合主题配置、实时背景开关与安全模式，构造 `RenderingRouteRequest` 并驱动 `RenderingTransitionCoordinator` 完成 GPU 呈现与不可用占位之间的切换；`WindowAppearanceController` 依据 5 条 GPU 着色分支计算 DWM 圆角偏好与窗口裁剪轮廓。
- **`src/Core` 提供主题与设置。** 主题的 `rendering` 段以 `ThemeRenderingConfig` 形式挂在 `Theme.Rendering` 上，是路线判定的唯一主题侧输入。
- **合同层禁止携带可变对象。** `src/Rendering/Contracts/` 中的类型不得携带 `Control`、可变指标集合、GDI 画刷或捕获资源。

---

## 2. 渲染路线模型

### 2.1 路线语义模型

主面板（竖屏与横屏）只运行于 GPU 渲染管线。路线判定输出三种状态：**GPU 固定输入**（`GpuFixedInput`）、**GPU 实时桌面背景**（`GpuLiveBackground`）与 **GPU 不可用占位**（`GpuUnavailable = 0`，零值安全，携带原因码）。

| 路线 | 枚举值 | 后端 | 材质 | 背景来源 | 语义 |
| --- | --- | --- | --- | --- | --- |
| GPU 不可用占位 | `RenderingRoute.GpuUnavailable` (`0`) | `RenderBackendKind.None` | `MaterialKind.None`（或主题声明材质） | 无（不渲染指标与背景） | 安全模式、主题渲染配置缺失或非法、DX11 / 设备创建失败时显示固定中性占位与原因码；不渲染指标，用户主题选择保持不变 |
| GPU 固定输入路线 | `RenderingRoute.GpuFixedInput` (`1`) | `RenderBackendKind.Gpu` | `MaterialKind.LiquidGlass` 或 `MaterialKind.CyberPunk` | 程序化背景，或主题声明的固定纹理 | 面板材质由 D3D11 像素着色器合成，背景为程序化材质（渐变、极光、网格、噪声）或固定底图，零桌面捕获 |
| GPU 实时桌面背景路线 | `RenderingRoute.GpuLiveBackground` (`2`) | `RenderBackendKind.Gpu` | `MaterialKind.LiquidGlass` | DXGI Desktop Duplication 捕获的实时桌面 | 玻璃背后呈现实时模糊桌面，窗口整体从受支持的屏幕捕获中排除 |

宿主启动、出帧、场景发布与自动重试判定统一以 `RenderingRouteDecision.GpuPresentationRequested`（仅 `GpuFixedInput` 与 `GpuLiveBackground` 为真）为准。任务栏模式拥有独立的轻量 `TaskbarRenderer`，与主面板 GPU 路线解耦。

### 2.2 判定输入

`RenderingRouteRequest` 的字段及其来源：

| 字段 | 来源 | 含义 |
| --- | --- | --- |
| `Configuration` | `Theme.Rendering` | 主题的 `rendering` 段 |
| `LiveBackgroundEnabled` | `Settings.GpuLiveBackgroundEnabled` | 用户开关「实时桌面背景」 |
| `WdaCapturePolicyAccepted` | `Settings.GpuWdaCapturePolicyAccepted` | 用户是否接受窗口捕获排除的产品政策 |
| `SafeMode` | `Program.SafeMode` | 进程启动参数派生的安全模式标记 |
| `WindowIsLayered` | `MainForm.IsWindowLayered()` | 窗口是否带 `WS_EX_LAYERED`（仅用于诊断条目，不阻断路线） |

### 2.3 判定顺序表

`RenderingRoutePolicy.Decide` 按下表**自上而下**判定，命中即返回，不再评估后续条件。

| 顺序 | 条件 | 结果路线 | 有效后端 | 有效材质 | 请求捕获 | 原因码 |
| --- | --- | --- | --- | --- | --- | --- |
| 1 | 主题缺少 `rendering` 段（`Configuration == null`） | `GpuUnavailable` | `None` | `None` | 否 | `rendering_configuration_absent` |
| 2 | `rendering` 段校验失败（`Validate()` 返回错误） | `GpuUnavailable` | `None` | `None` | 否 | `rendering_configuration_invalid` |
| 3 | `SafeMode == true` | `GpuUnavailable` | `None` | 按主题材质声明 | 否 | `safe_mode` |
| 4 | 非透传家族（`cyber_hud` / `vapor_synth` / `nixie_brass` / `crt_terminal`）、命名固定视觉预设，或显式 `backdropMode` 为 `none` / `procedural`（及 `frosted_minimal` 的 `wallpaper`） | `GpuFixedInput` | `Gpu` | 对应家族兼容材质 | 否 | 无 |
| 5 | `liquid_glass` 未显式声明 `backdropMode = "live"` 且全局「实时桌面背景」开关关闭 | `GpuFixedInput`（壁纸光学透镜） | `Gpu` | `LiquidGlass` | 否 | 无 |
| 6 | 主题显式声明 `backdropMode = "live"` 或全局「实时桌面背景」开启，但 WDA 捕获政策未获用户接受 | `GpuFixedInput`（回退壁纸光学透镜） | `Gpu` | `LiquidGlass` | 否 | `wda_capture_policy_not_accepted` |
| 7 | 以上均不命中 | `GpuLiveBackground` | `Gpu` | `LiquidGlass` | 是 | 无 |

判定顺序的硬约束：

- **配置校验早于安全模式。** 缺失或非法的 `rendering` 段一律返回 `GpuUnavailable`（`rendering_configuration_absent` 或 `rendering_configuration_invalid`）。
- **顺序 6 仅影响背景来源。** WDA 政策未接受时材质仍保持 `LiquidGlass`，面板呈现壁纸光学透镜上的液态玻璃。
- **窗口分层状态仅作诊断。** `WindowIsLayered == true` 时在 `Errors` 列表外追加诊断条目 `diagnostic_window_is_layered`，不改变判定路线。

### 2.4 实时桌面背景与状态呈现

显式声明 `backdropMode = "live"` 的主题（如内置统一液态玻璃 `LiquidGlass_GPU`）在用户切换时按需触发一次性 WDA 捕获确认，接受后直接走 `GpuLiveBackground` 实时穿透底层窗口并按底层亮度自适应切换明暗玻璃与字色；其余 `liquid_glass` 主题默认走零捕获壁纸光学透镜，开启全局「实时桌面背景」（`Settings.GpuLiveBackgroundEnabled`）后统一升级为 `GpuLiveBackground`。

预探测判定本机 GPU 不可用时，设置页与托盘菜单中的主题条目追加「本机不可用」后缀（`Menu.RouteSuffixGpuUnavailable`）。设置页的路线状态行如实呈现当前状态与原因码，区分「不可用」（`GpuThemeUnavailable`，文案键 `Menu.RouteStatus.GpuUnavailable`）与「重试中」（`GpuThemeRetrying`，文案键 `Menu.RouteStatus.Retrying`）。

### 2.5 GPU 主题准入判定

`ThemeKindClassifier` 提供唯一的 GPU 主题判定入口：JSON 包含 `rendering` 对象且 `backend == "gpu"`（trim 后大小写不敏感）才识别为合法 GPU 主题（`ThemeKind.Gpu`），其余归为 `ThemeKind.Unsupported`。JSON 原文分类与反序列化后分类保持严格一致。

`ThemeManager.Inspect` / `LoadWithResult`、`ThemeDocumentSession`、`ThemeMarketValidator` 与 `LiteMonitor.Cli` 共用严格 GPU 准入规则：缺失 `rendering` 段或 `backend != "gpu"` 的文件一律拒绝，不静默改写或降级加载。

### 2.6 GPU 能力预探测

`GpuCapabilityProbe` 在启动期对本机 GPU 渲染能力做轻量预探测（DXGI 枚举非软件适配器 + 一次 `D3D11DeviceService.TryCreate` 设备创建冒烟），结论进程级缓存：

- **前置门**：安全模式之下不探测（直接判不可用）；GPU 启动守卫处于保守状态时不探测（返回 `Unknown`，沿用守卫事实，不绕过崩溃循环防护）。
- **结论分级**：`Available`（存在非软件适配器且设备创建成功）、`Unavailable`（设备创建失败，整机级结论）与 `Unknown`（未探测或被前置门跳过）。呈现/捕获失败属显示器/会话级，不在探测范围内。
- **缓存规则**：仅缓存确定性结论（`Unknown` 不缓存，条件变化后可重试）；负缓存由用户显式重试或宿主成功启动后清除，进程重启自然失效。
- **用途边界**：探测结果只供主题列表「本机不可用」标注与占位预判，路由决策仍以宿主启动事实为准。

### 2.7 GPU 不可用占位

当主面板无法进入 GPU 呈现时，进入固定占位呈现，由 `UIController.DrawGpuUnavailablePlaceholder` 承担：

- **形态**：中性底色全量占位（配色取 `LegacyFallbackStyleResolver` 的中性常量，无主题色相），居中显示标题、原因码行与操作指引（检查 DirectX 11 环境、退出安全模式或使用任务栏/Web 监控）；低矮横屏窗口下自动收敛行距防止文字截断。占位期间不绘制指标、不发布 GPU 场景；窗口底色同步为占位底色，Web 主题色快照发布同一套中性配色。
- **启动瞬态**：正常启动且尚未进入不可用态或重试态时，`IsGpuPlaceholderActive` 为假，窗口仅清屏至主题背景色，避免闪现错误占位文案。
- **重试**：瞬态失败按既有延迟重试与恢复预算重试；占位画面本身不区分阶段，「正在重试」与「不可使用（预算耗尽）」由状态行分别以 `GpuThemeRetrying` / `GpuThemeUnavailable` 呈现。显式重试同时清除预探测负缓存。
- **运行中故障**：GPU 呈现运行中失败时落同一占位终点；受控 HWND 重建判据、资源账本移交与停宿主流程确保离开 flip model 后窗口恢复正常绘制，避免残留冻结帧。

### 2.8 安全模式参数的作用

进程启动参数 `--safe`、`--safe-mode`、`--disable-gpu` 三个写法等价，共同把 `Program.SafeMode` 置为真。

- 安全模式在路线判定层把主面板强制导向 `GpuUnavailable` 占位，原因码 `safe_mode`；工作室预览与能力预探测同样尊重安全模式。
- 安全模式**不修改任何用户设置**，也不写入配置文件；下一次不带该参数启动时照常进入 GPU 路线。
- 安全模式不影响独立绘制的任务栏模式与 Web 监控面板。

---

## 3. GPU 渲染栈

### 3.1 设备与适配器选择

- 设备由 `D3D11DeviceService.TryCreate` 创建，特性级别按 `11_1 → 11_0 → 10_1 → 10_0` 依次尝试，创建标志为 `BgraSupport`。设备创建失败的原因码为 `gpu_device_initialization_failed`。
- **适配器必须跟随窗口所在显示器选择**，由 `GpuAdapterSelector.SelectAdapterForMonitor` 完成：枚举 `IDXGIFactory1` 的适配器，跳过软件适配器（`AdapterFlags.Software`），取第一个其输出挂在目标显示器上的适配器；DXGI 的枚举顺序即性能序，独立显卡优先。
- 指定适配器创建设备时 `DriverType` 必须是 `Unknown`——驱动类型与显式适配器互斥，否则 `D3D11CreateDevice` 失败。
- 选适配器的动因：使用默认适配器时，混合显卡机器上通常拿到独立显卡，而窗口所在显示器可能并未接在该适配器上。此时交换链无法呈现到该屏，桌面复制也抓不到该屏，表现为"切到玻璃没反应，把窗口拖到另一块显示器才正常"。
- 找不到覆盖目标显示器的适配器时，调用方回退到默认适配器并给出原因码。
- 设备与适配器的选择结果（名称、特性级别、Vendor/Device ID、LUID）记录在 `GpuDeviceInfo` 中，并作为诊断数据对外暴露。

### 3.2 呈现表面、DirectComposition 与交换链

`GpuSceneRenderer` 通过 `IPresentationSurfaceTarget` 统一抽象三种呈现表面：

| 表面目标 | 实现类型 | 缓冲与透明模式 | 适用场景 |
| --- | --- | --- | --- |
| DirectComposition 合成表面 | `CompositionSwapChainTarget` | `CreateSwapChainForComposition`、`B8G8R8A8_UNorm`、`FlipSequential`、`AlphaMode.Premultiplied` | 生产主窗体带 `WS_EX_NOREDIRECTIONBITMAP` 时启用真 8-bit 逐像素透明边缘、外部柔阴影与外溢霓虹辉光，经 `DirectCompositionBridge` 挂载至 HWND |
| HWND 交换链表面 | `HwndSwapChainTarget` | `CreateSwapChainForHwnd`、`B8G8R8A8_UNorm`、`FlipSequential`、`AlphaMode.Ignore` | 主题工作室嵌入式预览控件及 DirectComposition 不可用时的窗口呈现回退 |
| 离屏纹理表面 | `OffscreenSurfaceTarget` | `B8G8R8A8_UNorm` 纯离屏纹理 | `OffscreenThemeRenderer`（导出效果图、设置页卡片快照与 `LiteMonitor.Cli theme-render` 无头渲染） |

- 尺寸变更执行两段式顺序：先完成表面缩放，再释放与重建尺寸相关的渲染图纹理与前景位图目标，保持 Direct2D 1.1 设备与画刷池跨尺寸与换肤持久化复用。
- 当主题配置了外部留白（`surfaceMargin`）且运行于 DirectComposition 表面时，`PanelFrameMetrics` 统一维护可见面板尺寸与含阴影留白的窗口表面尺寸，布局、自动隐藏、贴边钳制与位置保存均以可见面板为基准。

### 3.3 多 Pass 模块化 GPU 渲染图与按需休眠

`GpuRenderGraph` 按主题声明的着色器家族（`ShaderFamily`）与运行参数动态调度以下 Pass，并惰性分配中间纹理：

```
场景快照 SceneSnapshot + CardGpuData StructuredBuffer
   ├─ [Pass 1: Prep]   BackgroundPrepPS（背景裁切、旋转校正、+64px 超采样边距与 Linear 解码，仅需要背景时执行）
   ├─ [Pass 2: Blur]   KawaseDownPS / KawaseUpPS（线性空间 Dual Kawase 模糊金字塔，仅 blurRadius > 0.5 时执行）
   ├─ [Pass 3: Mat]    6 大独立家族材质像素着色器（支持可选 MRT 自发光输出）
   │                    · MaterialLiquidGlassPS（Corner Squircle SDF、无折角光学高度场、3D 凸面弯月面斯涅尔折射、色散、染色滤光、嵌套胶囊景深、鲜艳度与自适应对比）
   │                    · MaterialCyberHudPS（拉丝金属装甲、电路脉冲、双切角与扫描线）
   │                    · MaterialVaporSynthPS（落日地平线、透视激光网格与镀铬高光）
   │                    · MaterialNixieBrassPS（拉丝黄铜面板、角部铆钉、按像素定宽的玻璃管细反光与暖钨丝辉光）
   │                    · MaterialCrtTerminalPS（凹陷曲屏边框与荧光腔体）
   │                    · MaterialFrostedMinimalPS（极简哑光/微磨砂面板与细线卡片）
   ├─ [Pass 4: Bloom]  Dual Kawase HDR 泛光金字塔（合并材质自发光与 Direct2D 前景自发光，仅 bloomIntensity > 0.01 时执行）
   └─ [Pass 5: Post]   PostCompositePS（前景合成、HDR 泛光叠加、CRT 全帧扫描线/光栅、辉光管六角阴极网、ToneMap 与全局透明度）
```

- 预编译着色器随程序分发于 `resources/shaders/`（11 支 `.cso` 及对应 `.hlsl`/`.hlsli` 源码），编译门禁采用 `fxc.exe /O3 /WX`。
- **极限性能惰性裁剪**：不透传背景、无模糊、无泛光的极简主题（如 `frosted_minimal` 配合 `backdropMode = "none"`）仅执行 `Mat+Post` 两趟着色并跳过背景、模糊与泛光纹理分配；静态非透传主题在首帧完成、数据与悬停高光收敛后经 `RenderDemandTracker` 进入空闲休眠（`IsIdleSleeping`），跳过 GPU 提交并在数据更新、窗体移动（180ms 拖拽高刷窗口）或指针悬停时即时唤醒。
- **壁纸光学透镜（`backdropMode = "wallpaper"`）**：`WallpaperBackdropService` 在后台线程通过 `IDesktopWallpaper` COM 获取多显示器真实壁纸并上传为静态纹理；拖动窗口时由常量缓冲实时偏移屏幕坐标 UV，零桌面捕获、零 `SetWindowDisplayAffinity` 排除。

### 3.4 前景纹理与持久化 Direct2D 1.1

- `Direct2DForegroundPainter` 在渲染器会话内持久化持有单一 `ID2D1Device` 与 `ID2D1DeviceContext`，尺寸或主题变更时原地替换 `ID2D1Bitmap1` 目标或更新画刷，避免重复建厂。
- 所有 6 大着色器家族统一消费主题 `font.*`、`color.*`、进度条形态（`barShape` / `barSegments` / `barSegmentGap` / `barHighlight` / `barGlow` / `barHeightScale`）、内置卡片标题（`headerPlacement = "inside"`）、实时迷你趋势图（`sparklineEnabled` / `sparklineStyle = area | line | bars`）、Bento 双列自由网格（面板宽度 `>= 340 DIP` 自动开启）、300° 精密圆环仪表（`RingTrack` / `RingFill`）、零跳变悬停摘要徽章（`CardHoverOverlay`）以及点击展开的 90 秒内联趋势图（`InlineTrendChart`）。
- 启用 `bloomIntensity > 0.01` 时，前景绘制器按需同步渲染自发光通道（`_foregroundEmissiveTexture`），供 `Bloom` 金字塔驱动发光进度条、圆环弧段、趋势曲线与告警指标的自然外溢辉光。
- 任务栏在 Windows 11 及以上系统启用 `TaskbarDirect2DRenderer`（`WS_EX_NOREDIRECTIONBITMAP` + DirectComposition + Direct2D 1.1 + DirectWrite，`syncInterval: 0` 非阻塞提交），原生支持 `Clean`、`GlassPill` 与 `MiniSparkline` 三种视觉风格；旧版 Windows 或设备不可用时回退 GDI 渲染器。

### 3.5 背景源

背景有三种模式，编码在 `SceneBackgroundMode`：

| 模式 | 枚举值 | 纹理来源 | 使用场景 |
| --- | --- | --- | --- |
| 程序化 | `Procedural` = 0 | 着色器内解析计算：垂直渐变 + 极光带 + 网格线 + 哈希噪声 | `GpuFixedInput` 路线的默认背景 |
| 固定纹理 | `FixedTexture` = 1 | 由 `IFixedBackgroundTarget.TrySetFixedBackground` 显式上传的 `FixedBackgroundInput` | 主题工作室预览、编辑器固定样本、工具栏式玻璃的固定底图 |
| 实时捕获 | `LiveCapture` = 2 | `DesktopDuplicationFrameSource` 提供的 `ID3D11Texture2D` | `GpuLiveBackground` 路线 |

- `FixedBackgroundInput` 是不可变的 BGRA8 SDR 输入，持有私有像素副本；`TryCreate` 校验尺寸（1..16384）、行距（≥ 宽度 × 4）、DPI（> 0）、不透明区域边界（必须被图像包含）与 `contentVersion`（非空），失败时返回稳定错误码 `fixed_background_invalid_dimensions` / `fixed_background_invalid_stride` / `fixed_background_invalid_dpi` / `fixed_background_invalid_bounds` / `fixed_background_missing_version`。
- 固定纹理的上传**只能由显式调用触发**，替换、`ClearFixedBackground` 与 `Dispose` 必须释放对应 GPU 资源。
- 实时捕获纹理来自 DXGI Desktop Duplication，目标显示器全尺寸 BGRA8 UNorm，应用只采样窗口所需区域。

### 3.6 资源账本

`GpuResourceLedger` 是 GPU 资源的唯一登记处：

- 生产宿主的预算是 **1 GiB 字节 / 256 个资源**；超限时 `TryReserve` 拒绝并给出 `gpu_resource_byte_budget_exceeded` 或 `gpu_resource_count_budget_exceeded`。
- 每笔资源以 `GpuResourceLease` 持有，`GpuOwnedResource<T>` 把 COM 资源的释放与租约的归还绑定为一次原子动作。
- 资源种类 `GpuResourceKind` 覆盖 `Device`、`SwapChain`、`Texture`、`RenderTarget`、`Shader`、`Buffer`、`Query`、`GlyphCache`、`Capture`、`Host`。
- `GpuResourceSnapshot` 暴露活动/峰值资源数、活动/峰值字节数、按种类的字节分布、累计预留/释放/拒绝次数，供诊断与资源压力排查使用。

---

## 4. 着色器家族与开放参数体系

### 4.1 6 大着色器家族

| 家族 ID（`rendering.family`） | 兼容材质（`rendering.material`） | 默认背景模式 | 核心着色管线与定位 |
| --- | --- | --- | --- |
| `liquid_glass` | `liquid_glass` | `wallpaper` | Corner Squircle 凸面弯月面斯涅尔折射、色散、Dual Kawase 模糊、鲜艳度与自适应亮度保护 |
| `cyber_hud` | `cyber_punk` | `none` | 拉丝金属装甲、双切角轮廓、电路脉冲、扫描线与选择性 HDR 泛光 |
| `vapor_synth` | `cyber_punk` | `none` | 落日地平线、透视激光网格、镀铬高光与双色 HDR 泛光 |
| `nixie_brass` | `cyber_punk` | `none` | 拉丝黄铜面板、角部铆钉、玻璃管反光、六角阴极网与暖钨丝泛光 |
| `crt_terminal` | `cyber_punk` | `none` | 凹陷曲屏边框、3px 全帧扫描线、RGB 光栅与磷光泛光 |
| `frosted_minimal` | `liquid_glass` | `none` | 极简哑光/微磨砂平面与柔和外阴影；无模糊无泛光时仅走 `Mat+Post` 两趟着色实现极限性能 |

### 4.2 开放参数分层与取值范围

全部 62 项参数的准确名称、类型、默认值、基础/高级分层与取值域统一维护于 `ThemeSchemaRegistry`，可通过 `LiteMonitor.Cli theme-schema` 实时导出机器可读 JSON。参数覆盖六类维度：

- **几何与布局**：`headerPlacement`（`inside` / `outside`）、`surfaceMargin`（外阴影留白 DIP）、`cornerRadius`、`cardRadius`、`squircleExponent`、`outlineWidth`、`primaryCut`、`secondaryCut`、`glassStyle`、`glassLayout`。
- **玻璃光学**：`backdropMode`（`none` / `procedural` / `wallpaper` / `live`）、`thickness`、`ior`、`refraction`、`dispersion`、`blurRadius`、`fogStrength`、`clearCenterRatio`、`vibrancy`、`surfaceOpacity`、`tintStrength`、`adaptiveContrast`、`causticStrength`、`textVibrancy`。
- **光照与后处理**：`highlight`、`counterHighlight`、`pointerLight`、`shadow`、`shadowRadius`、`glow`、`bloomIntensity`、`bloomThreshold`、`bloomRadius`、`ambientRatio`、`panelOpacity`。
- **家族专属效果**：`metalBrush`、`circuitIntensity`、`gridIntensity`、`gridSpeed`、`tubeSpecular`、`cathodeMesh`、`scanlineIntensity`、`phosphorMask`、`crtCurvature`、`vignetteStrength`、`flickerStrength`。
- **前景进度条与趋势图**：`barShape`、`barHighlight`、`barSegments`、`barSegmentGap`、`barGlow`、`barHeightScale`、`sparklineEnabled`、`sparklineStyle`（`area` / `line` / `bars`）、`sparklineHeight`、`sparklineGlow`。
- **动效控制（`rendering.motion`）**：`motionEnabled`、`targetFps`（1–240）、`stateTransitionMs`（0–5000）、`scannerPeriodMs`（0–60000）。

### 4.3 `glassStyle`、`glassLayout` 与 `backdropMode` 语义

- `glassStyle` 适用于 `liquid_glass`：`standard` 为标准面板玻璃；`floatingToolbar` 为悬浮胶囊工具条，按工具条尺寸夹紧胶囊圆角并免除分组标题栏分割线。
- `glassLayout` 适用于 `liquid_glass` 的 `standard` 形态：`panel` 由整块玻璃面板承载嵌套卡片；`floating` 使外层面板透明，每组卡片各自成为独立的玻璃透镜（独立折射、外缘高光与投影），卡片间隙只保留投影，透出真实背景。
- `backdropMode` 解耦背景来源与着色器家族：`none` 跳过背景准备与模糊；`procedural` 生成着色器内动态极光/渐变；`wallpaper` 通过 `WallpaperBackdropService` 静态采样多显示器真实壁纸并零 WDA 偏移 UV；`live` 在用户开启并接受 WDA 策略后启用 DXGI Desktop Duplication，否则回落至 `wallpaper`。

### 4.4 校验与运行时归一化

- **主题级校验（`ThemeRenderingConfig.Validate`）**：依据 `ThemeSchemaRegistry` 校验 `version == 1`、`backend == "gpu"`、`family`、`material` 及全部参数取值域与枚举；非法主题判为 `GpuUnavailable`（`rendering_configuration_invalid`）。
- **运行时读取层（`MaterialRuntimeSettings.Create`）**：缺失项回落家族默认值，超界值夹取到合法区间，同时保留未识别扩展键原样往返。

---

## 5. 共享合同

### 5.1 合同版本与核心对象

`RenderingContractVersion` 固定 `Core = 1`、`Capture = 1`，schema 标识为 `litemonitor.gpu-render/1`。

| 对象 | 语义 |
| --- | --- |
| `RenderGenerations` | 五个代次：`Theme`、`Window`、`Size`、`Topology`、`Device`，五项全部相等才接受一帧 |
| `SceneSnapshot` | 只读布局、指标与短期趋势快照，含分组、指标、通知、DPI 与逻辑尺寸 |
| `CardGpuData` | 传入 HLSL `StructuredBuffer<CardGpuData>` 的 32 字节卡片几何与告警载荷，无卡片数硬上限 |
| `RenderGraphFrameConstants` | 与 `resources/shaders/CommonScene.hlsli` 逐向量对齐的渲染图帧常量缓冲；`GlassParams` 携带玻璃布局（x）、文字鲜活度（y）与 `1 + 主前景文字线性亮度`（z，0 表示未知），供液态玻璃材质与 Post Pass 使用 |
| `PanelFrameMetrics` | 可见主面板与含外部阴影留白表面之间的单一几何换算源 |
| `IBackgroundFrameLease` / `FixedBackgroundInput` | 实时捕获帧租约与不可变壁纸/样例底图输入（含多显示器虚拟桌面坐标 `AbsoluteScreenBounds`） |

### 5.2 `SceneBackgroundMode`

| 取值 | 语义 |
| --- | --- |
| `Procedural` = 0 | 背景由着色器程序化生成 |
| `FixedTexture` = 1 | 背景为静态上传的多显示器壁纸或工作台样例底图 |
| `LiveCapture` = 2 | 背景为实时桌面捕获帧 |

### 5.3 HDR 感知桌面捕获、线性空间渲染与 SDR BGRA8 输出语义

- 渲染图内部材质、模糊与 HDR 泛光 Pass 统一在 `R16G16B16A16_Float` 线性空间执行，消除暗边鬼影与色带；最终由 `PostCompositePS` 完成色调映射、Linear → sRGB 编码、全局透明度调制并输出至 `B8G8R8A8_UNorm`（DirectComposition 预乘透明或工作室合成画布）。
- `DesktopDuplicationFrameSource` 在开启 HDR 的显示器上优先通过 `IDXGIOutput5.DuplicateOutput1` 请求 `R16G16B16A16_Float` 捕获帧，并由 `DisplayConfigHdrHelper` 查询 Windows CCD `DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL` 换算每块屏幕的 SDR 白电平参考倍率；`BackgroundPrepPS` 在进入模糊与折射管线前执行 scRGB 归一化与 Reinhard 柔和色调映射，避免 HDR 桌面上玻璃发灰或过曝。
- 交换链输出本身保持 `B8G8R8A8_UNorm`（SDR-sRGB），兼容 DirectComposition 预乘透明与常规显示器。

### 5.5 代次语义

`RenderGenerations` 的五项代次分别覆盖主题修订、窗口句柄、尺寸、显示拓扑与设备：

- `CanAccept` 要求五项全部相等。任一项不匹配，该帧不得发布。
- `HasSameSessionIdentity` 只比较 `Window` / `Size` / `Topology` / `Device`——**主题修订可以在同一呈现会话内变化**，而窗口、尺寸、拓扑或设备变化必须走重建或 Resize，不得只改配置。

---

## 6. 线程与所有权规则

### 6.1 UI 线程独占

- **GPU 呈现的整个生命周期由 UI 线程独占。** `GpuPresentationHostController` 在构造时记录当前托管线程 ID，所有改变状态的公开入口都先做属主线程校验，不匹配即抛异常。`D3D11DeviceService` 同样记录属主线程，并在每次渲染前做属主探测。
- **不存在后台渲染线程。** 帧泵由 WinForms 计时器驱动，间隔随当前有效目标帧率自适应计算（`Math.Clamp(333 / fps, 8, 45)` ms，覆盖 8–45 ms），绘制、场景构建、常量上传与提交都在 UI 线程完成。
- `FrameScheduler` 以目标帧率决定是否取帧，命中后**以当前时刻为基准重排下一帧的到期点**，不做累积式对齐——UI 计时器的节拍粗且依平台而异，累积对齐会让隔帧错过一个计时周期。
- `PowerPolicy.ResolveDisplay` 可以在窗口隐藏时暂停呈现（帧率 0），或在低功耗模式下压低帧率（Eco 10 帧、Auto 且使用电池 15 帧，取 `min(目标帧率, 上限)`）。暂停态不把 0 传给 `FrameScheduler`。

### 6.2 帧与场景的所有权

- **场景与背景各保留一个最新待处理项。** `LatestFrameMailbox<T>` 容量为 1，新项覆盖旧项并统计丢弃数；队列有界，绝不允许堆积。
- **帧租约是单次所有权。** `IBackgroundFrameLease.Dispose` 由 `Interlocked.Exchange` 保护，只能释放一次。渲染器取得租约后，在 `finally` 中释放；source 在所有权转移后不得再释放该帧。
- **捕获帧与预览帧不得混用所有权。** 预览路径不得创建桌面捕获会话。
- **GPU 热路径不得同步回读位图。** 证据截图是显式的冷路径：读回经由独立的 staging 纹理完成。

### 6.3 捕获排除的所有权与清理

窗口捕获排除由 `PresentationSession` 通过 `IPresentationWindowAdapter` 操作 `SetWindowDisplayAffinity`：

- 会话启动实时桌面背景时施加 `WDA_EXCLUDEFROMCAPTURE`（`0x00000011`），并记录原始亲和性；停止时恢复原始值。
- **停止流程先释放宿主对会话的引用**，再执行恢复：会话引用不再持有是义务而不是可选项。
- 恢复第一次失败时立即再试一次；两次都失败时，清理责任被**移交**为一条 `WindowCapturePolicyCleanup` 记录，由清理账本按退避表重试。
- 清理重试预算为 **6 次**，退避间隔依次为 **250 / 500 / 1000 / 2000 ms**；预算耗尽的原因码为 `gpu_capture_policy_restore_retry_exhausted`。
- **跨代次判定必须先于窗口存活性判定。** 清理记录的代次早于当前代次时，禁止对该 HWND 执行任何 Win32 调用（包括 `IsWindow`），直接终结；代次大于当前代次同样禁止触碰。`IsWindow` 只回答"这个数值当前是否是一个窗口"，无法区分"旧句柄已销毁"与"句柄数值被复用"。
- 同一代次仍有未完成的清理时，宿主不得叠加新的捕获排除所有者。

### 6.4 句柄代次

- `WindowHandleGeneration.Instance` 是**进程内唯一**的句柄代次真相源，`Advance()` 是唯一递增点。
- 生产路径不得另行构造 `WindowHandleGeneration` 实例——两份实例会让 GPU 清理链与实时捕获链读到不同的代次，跨代次丢弃判据恰好会在它要防的场景里失效。

### 6.5 单一捕获所有者

**同一时刻只允许存在一个捕获所有者。** 桌面捕获由 `GpuPresentationHostController` 独占；在上一代次仍有未完成的 WDA 捕获策略清理责任时，清理账本拒绝叠加新的捕获排除所有者。

---

## 7. 性能预算与测量口径

### 7.1 帧率构成

呈现帧率由三段串接决定：

| 环节 | 决定因素 |
| --- | --- |
| 目标帧率 | `rendering.motion.targetFps`（1..240，默认 30），再由 `PowerPolicy` 按功耗模式与电池状态压低 |
| 提交节拍 | WinForms 计时器间隔随目标帧率自适应（8–45 ms），`FrameScheduler` 按目标周期取帧 |
| 显示节拍 | `Present(1)` 等待合成器同步 ⇒ 实际显示帧率不超过 `min(目标帧率, 显示器刷新率)` |

### 7.2 需要测量的耗时段

GPU 路线的耗时必须分段归因，不能只报一个总帧时间。`GpuSceneRendererDiagnostics` 提供的分段与统计口径：

| 指标 | 含义 | 口径 |
| --- | --- | --- |
| `PresentIntervals` | 相邻两次成功呈现之间的间隔 | 墙钟；决定有效帧率 |
| `RenderDurations` | 从渲染开始到 `Present` 返回 | 墙钟；含场景构建、常量上传、绘制调用与同步呈现等待 |
| `GpuPassDurations` | 像素着色通道的 GPU 侧耗时 | D3D11 timestamp query；设备不支持时 `GpuTimestampStatus` 说明原因 |
| `CompositorFrameAges` | 合成器扫描输出到应用呈现调用的时延 | 由 `IDXGISwapChain.GetFrameStatistics` 的 `SyncQPCTime` 推导 |
| `CaptureFrameAges` | 捕获源交付的桌面帧的帧龄 | 来自 `CaptureDiagnostic.LastFrameAgeMilliseconds` |
| `LastPresentCount` / `LastSyncRefreshCount` | DXGI 帧统计 | 区分"从未尝试呈现"与"呈现了但被别的层盖住" |
| `PresentAttemptCount` / `PresentedFrameCount` | 呈现尝试数与成功呈现数 | 两者不等即为呈现停滞 |

补充测量要求：

- **统计窗口有界。** 每一路耗时都写入容量 2048 的滚动窗口，输出 `P50 / P95 / P99 / Max` 与样本数（`RollingTimingWindow` / `TimingPercentiles`）。诊断只报平均值或末值不得作为性能结论。
- **CPU 时间与墙钟时间不得混用。** 描述延迟用墙钟口径；推算 CPU 占用必须用 CPU 时间口径。`RenderDurations` 与 `PresentIntervals` 是墙钟量，不能直接换算成 CPU 占用率。
- **资源压力与时间指标同等重要。** 帧率达标但资源账本持续逼近预算，属于不可接受的结果；`GpuResourceSnapshot` 必须与时间指标一并采集。
- **证据采集是冷路径。** 场景截图会触发 GPU 读回，其耗时不得计入帧时间统计。

---

## 8. 支持矩阵

| 项目 | 要求 | 不满足时 |
| --- | --- | --- |
| 操作系统 | Windows 10 / 11 | 不支持 |
| 运行时 | .NET 8 桌面运行时（发布包为框架依赖） | 无法启动 |
| 显卡 | 提供 DXGI 硬件适配器且支持 DirectX 11 | 主面板显示不可用占位（原因码与指引见 §2.7），任务栏与 Web 监控保持可用 |
| 主题 | 主题 JSON 的 `rendering.backend = "gpu"` 且 `rendering` 段校验通过 | 加载器与校验器拒绝非 GPU 主题；声明非法时显示不可用占位，原因码 `rendering_configuration_invalid` |
| 实时桌面背景 | 设置 → 主面板 →「实时桌面背景」且 WDA 捕获政策获用户接受 | 停留在 `GpuFixedInput`，原因码 `wda_capture_policy_not_accepted` |
| 捕获后端 | DXGI Desktop Duplication | 停留在 `GpuFixedInput`，呈现固定或程序化背景 |
| 多屏 / 混合 DPI | 支持，窗口可拖到副屏（含负坐标原点） | — |
| 色彩 | SDR BGRA8（`SDR-sRGB`） | HDR 显示按 SDR 输出 |

---

## 9. 实时桌面捕获链

主面板实时桌面背景由 `src/Rendering/Capture/`（命名空间 `LiteMonitor.Rendering.Capture`）唯一实现：

| 维度 | 规格 |
| --- | --- |
| 捕获 API | DXGI Desktop Duplication |
| 帧源抽象 | `IBackgroundFrameSource` / `IBackgroundFrameLease` |
| 帧载荷 | `GpuDesktopFrameLease`（持有 `ID3D11Texture2D`） |
| 帧所有权 | **单次所有权租约**；渲染器在绘制结束的 `finally` 中释放 |
| 目标帧率 | 跟随 GPU 路线的呈现节奏 |
| 捕获分辨率与格式 | 目标显示器全尺寸；HDR 显示器优先 `R16G16B16A16_Float`（`DuplicateOutput1` + CCD `SDRWhiteLevel`），SDR 显示器为 `B8G8R8A8_UNorm` |
| 自身排除 | 窗口级**持续**排除（`WDA_EXCLUDEFROMCAPTURE`），由 `PresentationSession` 持有，停止时恢复 |
| 排除失败处理 | 两次内联恢复失败后移交清理账本（6 次预算 + 250 / 500 / 1000 / 2000 ms 退避） |
| 降级模型 | `GpuLiveBackground` → `GpuFixedInput`（保留可读材质），宿主级故障落 `GpuUnavailable` 占位 |
| 消费者 | `src/Rendering/Presentation/GpuSceneRenderer` |

取帧结果枚举 `DesktopCaptureResult`：`FrameAvailable`、`LastFrameRetained`、`NoFrameYet`、`AccessLost`、`Failed`、`StaleGeneration`、`Disposed`。无新帧或仅光标更新时**保留最后一帧有效帧并记录其年龄**，等待超时不记为故障。

---

## 10. 已知限制

- **输出表面保持 SDR BGRA8。** 实时桌面捕获已原生支持 HDR 显示器 `R16G16B16A16_Float`（scRGB）归一化与色调映射，但最终呈现交换链统一采用 `B8G8R8A8_UNorm` 以保证 DirectComposition 预乘透明兼容。
- **跨适配器时间戳未验证。** DXGI Desktop Duplication 的帧时间戳仅在输出与渲染适配器一致时可靠；`CaptureCapabilities` 以 `Limitation` 字段明示该边界。
- **跨适配器显示器无法捕获实时桌面。** 窗口所在显示器不在渲染适配器的输出列表时，捕获必然失败，原因码 `capture_output_not_on_render_adapter`；此时渲染以固定或程序化背景继续，不出现空洞。
- **捕获失败后不重复重试同一块屏幕。** 渲染器记住失败时的显示器句柄，同屏不再重建捕获对象；换屏或显示设置变更后允许再试一次。这避免了每帧重建捕获对象把设备拖入 `DEVICE_REMOVED`。
- **WDA 排除作用于整个顶层窗口。** 开启实时桌面背景后，受支持的截图与录屏工具看不到该窗口区域；该行为由设置项与首次开启时的产品政策确认显式承接。
- **非透传家族不支持实时桌面捕获。** `cyber_hud` / `vapor_synth` / `nixie_brass` / `crt_terminal` 的背景由着色器或静态输入驱动，声明实时桌面背景会被校验拦截。
- **尺寸变更期间的帧可能短暂沿用旧尺寸。** 交换链改尺寸成功后才重建尺寸相关资源，改尺寸失败时渲染器保持按旧尺寸继续绘制。
