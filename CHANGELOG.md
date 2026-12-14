# LiteMonitor++ 变更日志 (Changelog)

本项目基于开源项目 [LiteMonitor](https://github.com/Diorser/LiteMonitor)（原作者 Diorser，MIT 协议）派生。  
本文档完整记录 LiteMonitor++ 相比上游（以 v1.3.7 基线为准）的架构重构、功能新增、底层加固与上游 Issue 修复。  
格式遵循 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.0.0/) 原则。

---

## [2.0.0] - 2026-12-14（新一代纯 GPU 架构与现代看板大版本）

### 破坏性变更 (Breaking Changes)
- **完全移除主面板旧版 GDI+ 经典监控界面**：删除 `UIRenderer`、`HorizontalRenderer`、GDI+ 装饰引擎（`src/UI/Decor/`）、GDI+ 背景捕获链（`src/System/Backdrop/`、`AppearanceRuntime`、`LiveGlassController`、`ThemeAppearanceOptions`）、旧版主题编辑器（`ThemeEditorForm`、`AppearanceFields`、`ThemeEditHistory`、`PreviewFrameSource`、`HorizontalPreviewControl`）及 `Settings.GpuThemeEffectsEnabled` 开关。
- **纯 GPU 主题准入与默认主题升级**：移除 14 套旧版经典主题，升级为 6 大独立 GPU 着色器家族与 10 套内置旗舰主题，出厂默认主题切换为 `LiquidGlass_GPU`。本地主题加载器、主题工作室、主题市场与 `LiteMonitor.Cli` 均要求主题声明 `rendering.backend = "gpu"` 并通过 Schema 校验；旧配置命中经典主题名时自动迁移至 `LiquidGlass_GPU`。
- **运行前置要求**：主面板依赖支持 DirectX 11 的 DXGI 硬件适配器；设备不支持、主题配置非法或处于 `--safe` / `--disable-gpu` 安全模式时，主面板显示固定中性 `GpuUnavailable` 占位面板与原因码，任务栏与 Web 监控继续可用。

### 新增与重大升级 (Added & Changed)
- **模块化多 Pass D3D11 + Direct2D 1.1 + DirectComposition GPU 渲染引擎**：
  - 实现按需懒分配多 Pass 渲染图（`BackgroundPrep` → `Dual Kawase` 线性模糊 → 6 大独立材质着色器 → `HDR Bloom` → `PostComposite`），支持 DirectComposition 逐像素预乘透明、持久化 Direct2D 1.1 设备上下文与动态 `StructuredBuffer<CardGpuData>` 卡片缓冲。
  - 提供 **6 大独立着色器家族与 10 套旗舰主题**：`liquid_glass`（`LiquidGlass_GPU`、`CosmicAurora_Nebula_GPU`）、`cyber_hud`（`CyberPunk_GPU`、`CyberHud_Crimson`）、`vapor_synth`（`VaporSynth_GPU`）、`nixie_brass`（`NixieTube_Brass_GPU`）、`crt_terminal`（`RetroCRT_Phosphor_GPU`、`RetroCRT_Amber`）、`frosted_minimal`（`FrostedMinimal_Dark`、`FrostedMinimal_Light`）。
  - 统一 `LiquidGlass_GPU` 为单一旗舰液态玻璃主题，支持 3D 凸面弯月面斯涅尔折射、RGB 色散、壁纸光学透镜、实时桌面穿透与亮/暗背景自适应字色对比度。
- **HDR 感知捕获与双极致能效调度**：
  - HDR 显示器启用 `IDXGIOutput5.DuplicateOutput1`（FP16 scRGB）并结合 Windows CCD `SDRWhiteLevel` 自动色调映射，修复 HDR 屏幕下玻璃过曝发灰。
  - 引入脏驱动空闲休眠、全屏游戏/视频与电池自动省电，以及全屏自动切换临时情景并在退出后无痕恢复（不污染磁盘配置）。
- **Bento 双列网格、圆环仪表与卡片内微交互**：
  - 面板宽度 `≥ 340 DIP` 自动切换双列 Bento 自由网格，支持线性进度条、`RingGauge` 300° 精密圆环仪表与 `SparklineCard` 趋势卡片。
  - 鼠标悬停指标无跳变展示 `↓MIN · ~AVG · ↑PEAK` 摘要徽章，单击任意指标在卡片内原地展开 90 秒历史波形图。
  - 声明式插件输出新增 `viz`（`auto` / `text` / `bar` / `ring` / `sparkline` / `badge`）、`value`、`ratio`、`min`、`max`、`sparkline`、`thresholds` 字段，原生支持图形化展示。
- **横条模式全面重构**：
  - 为横屏 GPU 卡片补齐四边安全内边距与双行行距，按卡片短边与面板短边比例钳制圆角与外框切角，消除边框压字与切角碰撞。
  - 透传实测标签/数值宽度至 GPU 前景绘制列表，隐藏标签项改用 `FontValue` 测量并统一 GDI-to-DirectWrite 换算与混合 DPI 归一；补齐 `GPU.VRAM` 等全部显卡指标短标签，显卡简称异步就绪后自动重排；超宽横条超过屏幕工作区时自动折行防截断。
- **Win11 硬件任务栏与现代原生设置窗体**：
  - Windows 11+ 任务栏升级为无色键真透明 DirectComposition + Direct2D 1.1 硬件合成，提供 `Clean`、`GlassPill`、`MiniSparkline` 三种风格（Win10 保留轻量兼容路径）。
  - 设置窗体与工具窗体全面支持 Win11 DWM 暗色标题栏/圆角镀铬、自由缩放、延迟加载页签与现代暗/浅双色控件，同步补齐 9 语翻译。
- **主题工作室、开放 CLI 与现代 Web 监控**：
  - `ThemeSchemaRegistry` 统一开放 60 项渲染参数，主题工作室支持 6 大家族一键切换、全套字体/配色编辑、5 种预览底图与实时 Pass/耗时遥测；`LiteMonitor.Cli` 新增 `theme-schema`、`theme-init`、`theme-validate`、`theme-inspect`、`theme-list` 与零窗口无头 GPU 离屏出图 `theme-render`。
  - 内嵌 Web 监控面板重构为零 `'unsafe-inline'` 严格 CSP 外链资产架构，同步 6 大家族配色，支持 `Grid / Deck / Compact` 三视图、60 秒 Canvas 实时波形及默认关闭、受 CSRF 与白名单保护的远程主题/情景控制。

---

## [未发布 / 当前开发中] (Unreleased)

### 🎨 GPU 主题视觉预设（2026-11-03）
- **三个命名视觉预设**：nebulaAurora（液态玻璃·深空极光）、nixieBrass（赛博·辉光管黄铜）、crtPhosphor（赛博·CRT 荧光），由主题 JSON 的 `rendering.parameters.visualPreset` 声明，贯穿校验、渲染路线、shader 与主题工作室。
- **预设专用 shader 路线**：命名预设固定走 GPU 固定输入路线（不依赖实时桌面背景），预设专属调色板取自主题配色。
- **主题工作室支持**：预设下拉按材质分列、命名预设暴露主题字体/配色联动；保存契约修复——预设联动字段（实时背景/玻璃样式）随预设编辑进入同一撤销事务并写入保存载荷，切回 default 恢复源状态；经典主题的"外框样式/进度条样式"不再在保存时丢失。

### 🪟 设置窗口编辑态与合并保存（2026-11-03）
- **统一非模态单例入口**：所有菜单/主面板/任务栏入口复用同一设置窗口，重复打开按需导航并激活。
- **编辑态跟踪**：以会话基线对比草稿差异，未保存状态实时可见、应用按钮按差异启用、关闭前提供保存/放弃/返回；保存失败保持窗口与原配置。
- **按字段合并保存**：保存候选取最新 live 配置，仅覆盖本会话真正改动过的字段，插件市场安装记录等外部变化不被旧草稿覆盖；监控项按键/字段合并，排序按相对顺序归一。
- **单位三态**：单位编辑改为「自动 / 隐藏 / 自定义」下拉，兼容既有 null/空串/自定义存储，不再要求输入空格隐藏。
- **立即操作边界**：市场安装/卸载与主题应用明确提示"立即生效，关闭设置不撤销"；情景应用前先处理未保存草稿。

### 🖥️ Host 模式能力门控（2026-11-03）
- 磁盘探测策略与 IP 流量排除在 Hardware Host 模式下禁用并明示原因；设备/传感器选择统一经网关目录，Host 不再由本地补数。
- 主进程 UI 全部改为消费采集层的不可变硬件快照：缺失传感器显示为空而非伪造 0；告警、历史、趋势与面板共享同一批次。

### 🧪 五档分档测试体系（2026-11-03）
- 统一入口 `scripts/run-tests.ps1`：五档累计/精确选档、构建身份复用、能力门禁与逐条 TRX 对账；`tests/test-tiers.json` 显式分类 + 固定基线 + `TestSuiteCatalog` 工具。
- CI 重写：ci.yml 前三档双配置、extended-tests.yml 精确档实机验证、release.yml 发布前 Tier 4/5 验证；证据统一落 `.evidence/`。

### ⚙️ 文档体系重组（2026-11-03）
- 文档重组为 `docs/architecture/`（架构说明书）+ `docs/specs/`（行为规格），移除阶段性规划、评审与验证产物；文档只描述当前状态。

### 🎨 主题工作室（Theme Studio）全新重做
- **现代化视觉与原生交互**：采用苹果风格三栏工作区，保留 Windows 原生窗口操作（最小化、最大化、关闭）。
- **双管线可视化调参**：同时支持经典 GDI+ 属性检查器与 DirectX 11 / Direct2D GPU 液态玻璃材质参数调优。
- **同源真实渲染预览**：集成竖向悬浮窗、横向布局与任务栏模式的同源实时预览，编辑所见即所得。
- **安全事务与导出服务**：支持补丁式保存、事务历史回滚、恢复草稿与一键打包导出，符合主题市场投稿规范。

### ⚙️ 架构解耦与可靠性治理
- **Plan A：硬件采样子进程隔离（`LiteMonitor.HardwareHost`）**：
  - 新增独立采集进程与数据契约库 `LiteMonitor.Contracts`。
  - 将底层 `LibreHardwareMonitorLib`、PawnIO、NVML 驱动及高危硬件传感器采样完全移至子进程，主程序通过本地命名管道（Named Pipe）消费不可变快照。
  - **故障完全隔离**：底层驱动死锁、蓝屏边缘或 Native 崩溃时，主程序 UI、任务栏与托盘依然保持响应，支持一键热重载与有界重试。
- **Plan B：应用分层架构解耦**：
  - 解除 UI 层对硬件传感器、全局 `Settings` 单例的可变强耦合，引入数据投影模型与模块隔离门禁。

### 🖥️ UI 视觉与交互优化（2026-10-28）
- **新出厂默认主题 RefinedDark**：精致暗色风格（渐变卡片底、细描边、垂直渐变进度条），替代 DarkFlat_Classic 成为出厂默认与插件市场卸载回退。
- **新增 CyberHud_Neon 主题**：赛博 HUD 风格（切角外框、扫描线、网格、霓虹辉光）。
- **LiquidGlass_GPU 材质参数打磨**：折射 1.8 / 模糊 14 / 表面不透明度 0.085 / 阴影 0.42，打包基线测试同步更新。
- **卡片渲染增强**：分组卡片底改为垂直微渐变 + 顶部 1px 内侧高光（`UIRenderer.DrawGroupFill`），GPU 回退外观同源受益。
- **渲染路线交互优化**：GPU 材质渲染出厂默认开启；原独立「渲染路线」设置页撤销，GPU 开关并入主面板页、路线状态行随主题设置展示、诊断卡迁至「系统与硬件」页；GPU 启动手动重试按钮重放到主面板页。

### 🧰 系统优化与工程卫生（2026-10-27 / 10-28）
- **系统优化批次**：规则化报警（`Core/Alerts`）、情景模式（`Core/Scenarios`）、趋势统计（`Core/Trends`）、诊断中心（`src/Diagnostics`）、整机功耗、插件安全体系（SSRF 地址策略、市场投稿校验），并新增 `LiteMonitor.Cli` 命令行工程。
- **防御编码修复**：设置原子写入补 fsync、持久化失败记日志、主题名消毒接入全部文件服务入口、任务栏恢复吞异常加日志与重试、`Settings` 单例加载加锁。
- **工程卫生**：清理孤儿资源与过期脚本、`.gitignore` 修正（`/NuGet/`、`/.agents/`）、移除幽灵排除条目。

### 🩺 修复
- `LiteMonitor.Cli`（THEME_MARKET_CLI 共享编译）构建失败：`ThemeMarketValidator` 以条件编译隔离主程序专用 API。

---

## [1.0.0] - 2026-10-26 (Fork 重大里程碑交付)

### 🚀 核心新增特性 (Added)

#### 1. 品牌解耦与更新基础设施
- **去中心化与品牌独立**：程序集、命名空间与自制专属应用图标全面重命名为 LiteMonitor++，完全解绑上游私有服务器。
- **安全更新系统**：独立自动更新器 `LiteMonitor.Updater`，支持国内镜像与 GitHub 双源；引入下载产物 SHA-256 完整性哈希校验，杜绝中间人攻击。

#### 2. 多独立显卡监控（Multi-GPU Telemetry）
- **真·多显卡支持**：支持同时监控多张独立 GPU（NVIDIA / AMD / Intel），各项指标（核心负载、显存占用、温度、频率、功耗、风扇）分卡独立罗列。
- **设备身份与持久化**：引入跨会话稳定的设备指纹，拔插显卡或系统更新后不丢失监控项配置与自定义排序。

#### 3. GPU 液态玻璃渲染管线（Direct3D 11 & Direct2D）
- **真实折射材质**：通过 `Vortice.Windows` 引入 Direct3D 11 与 Direct2D 硬件加速层，渲染高光、景深与边缘折射的高级玻璃质感。
- **实时桌面背景穿透**：基于 Windows Desktop Duplication 与 `WDA_EXCLUDEFROMCAPTURE` API 实现无递归伪影的实时桌面模糊背景（`GpuLiveBackground`）。
- **平滑自适应回退**：内置三级渲染管线动态自检（GDI+ 兼容路线、GPU 固定材质、GPU 实时桌面背景），显卡不支持或进入安全模式时无感回退。

#### 4. 高 DPI 架构（Per-Monitor-V2）
- 全链路升级为 **Per-Monitor-V2** 物理像素感知。
- 解耦字体测量与 `Graphics` 瞬态上下文，修复跨不同 DPI 屏幕拖拽时界面整体发虚、字体测量异常与 GDI 对象泄露。

#### 5. 任务栏模式与桌面交互
- **任务栏原生嵌入**：支持将监控看板嵌入 Windows 任务栏通知区，自动适配任务栏高度与系统暗色/亮色风格。
- **生命周期韧性监控**：通过 Win32 Hook 监听 Shell 状态，在 Windows 资源管理器（Explorer）崩溃重启后自动重连并恢复附着。
- **桌面贴边与交互防呆**：靠边自动贴边隐藏、多屏幕边缘精确判断、鼠标穿透模式、防止拖拽移出可视区域。

#### 6. 插件与主题生态
- **声明式无代码插件**：提供安全沙箱化的 JSON 插件机制，原生支持天气预报、加密货币、实时汇率、代理延迟测试等扩展。
- **市场安全事务（WAL）**：插件与主题下载引入写前日志与严格路径隔离，杜绝路径遍历（Path Traversal）安全漏洞。

#### 7. Web 看板与网络诊断
- **Web 实时监控大屏**：内置轻量 Web 服务器，局域网手机/浏览器可直接访问监控看板。
- **网络测速与历史统计**：内置网络测速模块，每日上传/下载流量历史趋势图表。

---

### 🛡️ 上游 Bug 与性能缺陷彻底修复 (Fixed)

本项目系统化验证并修复了原上游 38 项处于 Open 状态的痛点 Bug：

| 模块 | Issue / 编号 | 核心修复措施与成效 |
|---|---|---|
| **性能** | [#416](https://github.com/Diorser/LiteMonitor/issues/416) | 重构采样时钟，消除后台无休止自旋导致的 Windows `System` 进程 CPU 占用高问题 |
| **性能** | [#437](https://github.com/Diorser/LiteMonitor/issues/437) / [#88](https://github.com/Diorser/LiteMonitor/issues/88) | 优化设置面板树形构建与控件初始化逻辑，消除界面切换严重卡顿 |
| **性能** | [#78](https://github.com/Diorser/LiteMonitor/issues/78) / [#35](https://github.com/Diorser/LiteMonitor/issues/35) | 修复主题渲染时的字体重复分配与句柄未回收，消除常驻内存渐进式泄漏 |
| **磁盘** | [#466](https://github.com/Diorser/LiteMonitor/issues/466) / [#601](https://github.com/Diorser/LiteMonitor/issues/601) | 新增 `DiskProbePolicy` 白名单与止血模式，消除磁盘 SMART 探测引发的界面卡死及与 HWiNFO 互斥死锁 |
| **磁盘** | [#582](https://github.com/Diorser/LiteMonitor/issues/582) | 增加空值安全护栏，彻底根治驱动获取不到 SMART 属性时的空引用异常（NullReferenceException）崩溃 |
| **网络** | [#96](https://github.com/Diorser/LiteMonitor/issues/96) | 重构网络样本时效机制（`NetworkSampleFreshness`），解决网络监测运行一段时间后数据冻结、拔卡/换卡出现负流量的问题 |
| **显卡** | [#603](https://github.com/Diorser/LiteMonitor/issues/603) / [#434](https://github.com/Diorser/LiteMonitor/issues/434) | 修复多 GPU 初始化竞争导致的显卡使用率恒为 0% 问题 |
| **显卡** | [#596](https://github.com/Diorser/LiteMonitor/issues/596) / [#521](https://github.com/Diorser/LiteMonitor/issues/521) | 适配 Intel Core Ultra（Meteor Lake / Arrow Lake）系列核显传感器映射与动态时钟读取 |
| **显卡** | [#499](https://github.com/Diorser/LiteMonitor/issues/499) | 修复独显空闲但程序仍显示旧显存读数的问题，建立显存释放状态同步机制 |
| **Web** | [#580](https://github.com/Diorser/LiteMonitor/issues/580) / F01 | 重构 WebSocket 升级握手协议，严格遵循 RFC 6455 规范，修复 Nginx/Caddy 等反向代理穿透失败 |
| **窗口** | F04 / F05 | 修复全屏游戏退出、DPI 动态调整后主悬浮窗 Z 序混乱与任务栏丢失问题 |
| **窗口** | `autohide-loss` | 修复副屏靠边自动隐藏后，鼠标无法再次唤醒呼出的窗口位置计算缺陷 |
