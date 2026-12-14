# 实时背景帧合同

本文描述 LiteMonitor++ 当前生效的 GPU 实时桌面背景帧合同：底图模式选择与固定输入保障、五维代次规则、单次所有权租约模型、捕获生命周期与显示亲和性恢复责任、性能测量口径与降级链、默认关闭与首次政策确认，以及支持矩阵与已知限制。

适用对象是在本仓库上开发、评审与排障的工程师。不在本文范围：面板几何与前景文字的绘制细节、主题 JSON 的业务字段语义、插件与 Web 服务协议、硬件采集算法。

---

## 1. 术语与模块边界

### 1.1 术语表

| 术语 | 含义 |
| --- | --- |
| **帧源**（frame source） | 提供当前帧底图纹理的组件，由 `IBackgroundFrameSource` 抽象，生产实现为 `DesktopDuplicationFrameSource` |
| **宿主**（host） | 拥有帧源生命周期的一方：`GpuPresentationHostController` 与 `GpuSceneRenderer` |
| **代次**（generation） | 五维单调递增计数器 `RenderGenerations`（`Theme` / `Window` / `Size` / `Topology` / `Device`） |
| **租约**（lease） | 单次所有权凭证 `IBackgroundFrameLease`（实现为 `GpuDesktopFrameLease`，引用 `ID3D11Texture2D`） |
| **显示亲和性**（display affinity） | 窗口的 `SetWindowDisplayAffinity` 属性，决定该窗口是否出现在受支持的屏幕捕获与录屏中 |

### 1.2 单链架构与依赖方向

主面板实时桌面背景由 `src/Rendering/Capture/`（命名空间 `LiteMonitor.Rendering.Capture`）唯一实现：

| 维度 | 规格 |
| --- | --- |
| 捕获 API | DXGI Desktop Duplication |
| 帧源抽象 | `IBackgroundFrameSource` / `IBackgroundFrameLease` |
| 帧载荷 | `GpuDesktopFrameLease`（引用目标显示器全尺寸 BGRA8 `ID3D11Texture2D`） |
| 帧所有权 | **单次所有权租约**；渲染器在绘制结束的 `finally` 中释放租约，底层纹理归捕获源持有 |
| 消费者 | `src/Rendering/Presentation/GpuSceneRenderer` |

依赖方向约束：

- **合同层不得携带可变对象。** `src/Rendering/Contracts/` 中的类型不得携带 `Control`、可变指标集合、GDI 画刷或捕获资源。
- **渲染层不得依赖 UI 层。** `src/Rendering` 只消费不可变数据与 Win32 / DXGI 句柄。
- **帧源不得由 UI 直接创建。** 帧源由呈现宿主与渲染器管理，UI 只通过宿主读取诊断信息。

---

## 2. 底图来源规则

### 2.1 底图模式的取值域

底图模式由 `SceneBackgroundMode` 表达，编码在 `MaterialFrameConstants.State.X`，**不得重排**：

| 值 | 含义 |
| --- | --- |
| `Procedural = 0` | 程序化背景：着色器合成渐变、极光、网格与噪声，零桌面捕获 |
| `FixedTexture = 1` | 固定纹理：由 `FixedBackgroundInput` 承载的确定性 BGRA8 输入 |
| `LiveCapture = 2` | 实时桌面捕获：DXGI Desktop Duplication 交付的桌面纹理 |

### 2.2 底图选择条件

`GpuSceneRenderer` 在每次绘制时按自身持有的状态判定底图模式：

| 条件 | 生效底图模式 |
| --- | --- |
| 材质为 `CyberPunk` 或启用命名视觉预设（`nebulaAurora` / `nixieBrass` / `crtPhosphor`） | 恒为 `Procedural`；零桌面捕获，`TryStartLiveCapture` 返回 `capture_material_forbidden` |
| 路线为 `GpuLiveBackground`、材质为 `LiquidGlass`（默认预设）、捕获会话存在且当次取帧取得租约 | `LiveCapture` |
| 固定背景已装载且当次绘制未取得实时帧 | `FixedTexture` |
| 其余 | `Procedural` |

硬约束：

- **实时捕获优先于固定纹理。** 当次取帧成功时覆盖固定纹理；取帧失败时退回已装载的固定纹理或程序化背景，避免出现空洞。
- **固定纹理的装载是显式动作。** `IFixedBackgroundTarget.TrySetFixedBackground` 只在显式调用时上传像素，`ClearFixedBackground` 时释放对应 GPU 资源。
- **预览路径禁止捕获真实桌面。** `GpuThemePreviewControl` 恒以 `captureRequested: false` 调用渲染器，绝不构造桌面捕获会话；`IBackgroundFrameLease.IsPreview` 如实声明帧来源（`GpuDesktopFrameLease.IsPreview` 恒为 `false`）。

---

## 3. 代次规则

### 3.1 五维代次与校验

`RenderGenerations` 包含五个维度：`Theme`、`Window`、`Size`、`Topology`、`Device`。

- `RenderGenerations.CanAccept` 要求五项全部相等，任一项不匹配则该帧不得发布。
- `RenderGenerations.HasSameSessionIdentity` 比较 `Window` / `Size` / `Topology` / `Device`；主题修订变化允许在同会话内热更新，其余四项变化必须重建或调整尺寸。

| 代次 | 推进时机 | 失效处置 |
| --- | --- | --- |
| `Theme` | 换肤或配置热更新 | 刷新材质常量与前景画笔 |
| `Window` | `WindowHandleGeneration.Instance.Advance()`（`MainForm` 句柄创建唯一递增点） | `Acquire` 返回 `StaleGeneration`（`capture_generation_mismatch`）；`PresentationSession.RecreateWindow` 要求严格递增 |
| `Size` | 客户区尺寸变更 | 走两段式 `GpuSceneRenderer.Resize` |
| `Topology` | 显示器接线或窗口跨屏 | 重新选择覆盖目标显示器的 DXGI 输出，解除同屏失败抑制 |
| `Device` | D3D11 设备重建 | 丢弃前代设备帧并重建渲染器 |

### 3.2 跨代次判定顺序

`CapturePolicyCleanupPolicy.Judge` 的判定顺序固定为「代次先于存活性」：

1. 清理记录的代次小于当前代次 ⇒ 禁止对该 HWND 执行任何 Win32 调用（包括 `IsWindow`），直接终结（`SupersededByNewGeneration`）。
2. 清理记录的代次大于当前代次 ⇒ 同样禁止触碰（`GenerationMismatch`）。
3. 代次相等 ⇒ 才允许调用 `IsWindow` 判活：为假即 `WindowDestroyed`，为真则按退避重试。

---

## 4. 所有权与资源账本

| 对象 | 创建方 | 释放方 | 规则 |
| --- | --- | --- | --- |
| 捕获纹理 `ID3D11Texture2D` 与 SRV | `DesktopDuplicationFrameSource` | 捕获源（`Dispose` 或重建时） | 私有资源，租约不转移纹理所有权 |
| 租约 `GpuDesktopFrameLease` | 捕获源 | 渲染器（绘制 `finally` 中释放） | `Interlocked.Exchange` 保证单次释放；同一时刻至多存在一个活动租约，重入返回 `capture_lease_in_use` |
| 固定背景纹理 | `GpuSceneRenderer` | 渲染器（`ClearFixedBackground`、替换或 `Dispose` 时） | 与 `FixedBackgroundInput` 像素副本分离 |
| GPU 资源账本条目 | `GpuResourceLedger.Reserve` | `GpuResourceLease.Dispose` | 预算 1 GiB 字节 / 256 个资源，超限拒绝并计入 `RejectedReservations` |

---

## 5. 生命周期与显示亲和性

### 5.1 暂停、恢复与捕获时机

- 窗口隐藏或最小化时，`PowerPolicy.ResolveDisplay` 将显示帧率降为 0，呈现会话进入 `Suspended` 态而不销毁资源；恢复可见后从最新帧恢复，不追补历史帧。
- 捕获会话只在 `TryStartLiveCapture`（首次启动、跨屏或显式重配）时创建；每帧绘制路径只执行 `DesktopDuplicationFrameSource.Acquire` 取帧。

### 5.2 显示亲和性作用域与清理移交

`WDA_EXCLUDEFROMCAPTURE`（`0x00000011`）作用于**整个顶层窗口**：

1. `PresentationSession` 启动实时背景时记录该句柄的原始亲和性并施加排除属性，停止时恢复精确原值；原值严格绑定到读取它的句柄代次。
2. 宿主停止流程先释放对会话的引用，再执行亲和性恢复；首次失败立即内联重试一次，两次均失败则产出 `WindowCapturePolicyCleanup` 并移交 `CapturePolicyCleanupLedger`。
3. 移交后宿主不得再触碰该 HWND；账本按总计 6 次预算与 `250 / 500 / 1000 / 2000 ms` 退避重试，预算耗尽记 `gpu_capture_policy_restore_retry_exhausted`。
4. 同代次存在未完成或未解决清理责任时，宿主拒绝叠加新的捕获排除所有者；用户触发新一次取得所有权尝试时可对 `gpu_capture_policy_cleanup_unresolved` 安排一次明确恢复。

### 5.3 DPI 感知前置条件

主程序通过 `LiteMonitor.csproj` 的 `<ApplicationHighDpiMode>PerMonitorV2</ApplicationHighDpiMode>` 启用 Per-Monitor-V2 物理像素坐标感知。`app.manifest` 中的 `<dpiAware>` 段保持注释状态，避免清单将进程压回 SystemAware；客户区屏幕矩形使用物理像素并支持副屏负坐标原点。

---

## 6. 性能测量口径

`GpuSceneRendererDiagnostics` 按容量 2048 的滚动窗口（`RollingTimingWindow`）分段记录 `P50 / P95 / P99 / Max`：

| 指标 | 含义 | 口径 |
| --- | --- | --- |
| `PresentIntervals` | 相邻两次成功呈现之间的间隔 | 墙钟 |
| `RenderDurations` | 从渲染开始到 `Present` 返回 | 墙钟 |
| `GpuPassDurations` | 像素着色通道的 GPU 侧耗时 | D3D11 timestamp query |
| `CompositorFrameAges` | 合成器扫描输出到应用呈现调用的时延 | `IDXGISwapChain.GetFrameStatistics` |
| `CaptureFrameAges` | 捕获源交付桌面帧的帧龄 | `CaptureDiagnostic.LastFrameAgeMilliseconds` |
| `PresentAttemptCount` / `PresentedFrameCount` | 呈现尝试数与成功呈现数 | 区分从未呈现与呈现停滞 |

测量约束：墙钟时间与 CPU 时间分开计量；证据截图读回属于冷路径，不计入帧时间统计；时间指标与 `GpuResourceSnapshot` 一并采集。

---

## 7. 降级链与默认策略

### 7.1 捕获降级链

路线降级链为 `GpuLiveBackground → GpuFixedInput → GpuUnavailable`。捕获层失败只影响背景来源（回退至程序化或固定纹理并撤回 WDA 排除），不触发整机级 GPU 占位。

`DesktopCaptureResult` 语义：

- **等待超时与仅光标更新不记为故障。** 无新帧或仅光标变化（`LastPresentTime == 0 && AccumulatedFrames == 0`，原因码 `capture_cursor_only`）时保留最后一帧有效帧与帧龄，返回 `LastFrameRetained`。
- **访问丢失恢复带节流。** 进入 `AccessLost` 后以 250 ms 间隔延后恢复，期间返回 `capture_recovery_deferred`。
- **同屏失败抑制。** 渲染器记住失败显示器句柄，同屏不重复重建捕获对象；窗口跨屏、显示设置变更或用户显式重配时放行再试。

### 7.2 默认关闭与首次确认

- `Settings.GpuLiveBackgroundEnabled` 与 `Settings.GpuWdaCapturePolicyAccepted` 默认均为 `false`。
- 首次勾选「实时桌面背景」时弹出确认对话框，明示 `WDA_EXCLUDEFROMCAPTURE` 会排除整个顶层窗口；取消则恢复未勾选且不写盘，同意后记录确认状态不再重复弹窗。
- 工作室固定预览与市场快照不启动捕获服务，也不触发该确认。

---

## 8. 路线裁决与支持矩阵

### 8.1 不采用 DWM 系统材质

DWM 系统材质（Mica / Acrylic）既不提供逐帧可采样底图，也不支持窗口级自排除，因此主面板实时背景完全采用 DXGI Desktop Duplication。`WindowAppearanceController` 与 `MainFormWinHelper` 中的 `DwmSetWindowAttribute` 只用于圆角偏好与边框色，不涉及背景材质。

### 8.2 模糊半径合同

模糊在材质像素着色器内执行，读取 `MaterialRuntimeSettings.BlurRadius` 并按 `styleScale`（`DeviceDpi / 96 × 用户缩放`）缩放一次，由单趟像素着色器的多次采样近似完成。

### 8.3 支持矩阵与已知限制

| 项目 | 要求 | 不满足时 |
| --- | --- | --- |
| 捕获后端 | DXGI Desktop Duplication | 停留在 `GpuFixedInput`，呈现固定或程序化背景 |
| 输出归属 | 窗口所在显示器位于渲染适配器的输出列表 | 原因码 `capture_output_not_on_render_adapter`，呈现固定或程序化背景 |
| 像素格式与色彩 | `B8G8R8A8_UNorm`（`SDR-sRGB`） | HDR 显示按 SDR 输出；不支持格式报 `capture_format_unsupported` |
| 帧时间戳 | 捕获输出与渲染适配器一致 | `CaptureCapabilities.SupportsTimestamp` 为 `false`，`Limitation` 明示边界 |
| 自身排除 | 系统支持 `WDA_EXCLUDEFROMCAPTURE` | 排除失败走失败路径并给出原因码 |
| 多屏 / 混合 DPI | 支持含负坐标原点的副屏 | — |

已知限制：全程 SDR BGRA8 未实现 HDR；跨适配器显示器无法捕获实时桌面；玻璃折射与模糊为单趟着色器近似；WDA 排除作用于整个顶层窗口。
