# GPU 材质主题视觉规范

本文规定 LiteMonitor++ 6 大 GPU 着色器家族的视觉方向、材质参数语义、进度条与趋势图规范，以及本机 GPU 不可用时的固定中性占位呈现。

全部开放参数的精确名称、默认值与取值域统一维护于 `ThemeSchemaRegistry`（可通过 `LiteMonitor.Cli theme-schema` 导出），运行时经 `MaterialRuntimeSettings` 归一化；材质与多 Pass 渲染图的整体契约见 [../../architecture/rendering.md](../../architecture/rendering.md)。

---

## 1. 6 大着色器家族与 10 套内置旗舰主题

所有家族统一消费主题 `color.*`、`font.*`、`layout.*` 与开放式 `rendering.parameters`，按性能与视觉需求支持惰性 Pass 裁剪：

| 家族 ID | 核心视觉语言 | 内置旗舰主题 | 典型激活 Pass |
|---|---|---|---|
| `liquid_glass` | Corner Squircle 凸面弯月面斯涅尔折射、色散、Dual Kawase 模糊、光学鲜艳度与按区域明暗自适应玻璃/字色 | `LiquidGlass_GPU`、`CosmicAurora_Nebula_GPU` | `Prep+Blur+Mat+Post`（可选 `+Bloom`） |
| `cyber_hud` | 拉丝金属装甲、双切角外框、电路脉冲、扫描线与选择性 HDR 泛光 | `CyberPunk_GPU`、`CyberHud_Crimson` | `Mat+Bloom+Post` |
| `vapor_synth` | 落日地平线、动态透视激光网格、镀铬高光与品红/青双色泛光 | `VaporSynth_GPU` | `Mat+Bloom+Post` |
| `nixie_brass` | 暖铜拉丝面板、四角铆钉、真空玻璃管高光、六角阴极网与暖琥珀钨丝泛光 | `NixieTube_Brass_GPU` | `Mat+Bloom+Post` |
| `crt_terminal` | 凹陷曲屏边框、3px 全帧水平扫描线、RGB 光栅与磷光泛光 | `RetroCRT_Phosphor_GPU`、`RetroCRT_Amber` | `Mat+Bloom+Post` |
| `frosted_minimal` | 瑞士极简哑光/微磨砂面板、细线卡片与柔和悬浮阴影（零模糊零泛光极限性能） | `FrostedMinimal_Dark`、`FrostedMinimal_Light` | `Mat+Post` |

---

## 2. 布局、进度条与实时迷你趋势图

- **内置标题栏（`headerPlacement: "inside"`）**：组标题居于卡片顶部 22 DIP 标题栏并由着色器绘制同源细分割线，避免外置标题占据卡片外纵向空间或与首行指标冲突。
- **外部柔阴影与外溢泛光（`surfaceMargin`）**：在 DirectComposition 合成表面下由窗口边缘外延留白承载，可见面板布局与贴边吸附以 `PanelFrameMetrics` 为单一真源。
- **进度条形态**：支持 `barShape`（`round` / `square` / `chamfer`）、`barStyle`（`0` 单色 / `1` 渐变 / `2` 斜纹纹理）、`barSegments`、`barSegmentGap`、`barHighlight`、`barGlow` 与 `barHeightScale`。
- **Sparkline 迷你趋势图**：开启 `sparklineEnabled` 后在标准指标行右侧绘制 `area` / `line` / `bars` 实时曲线，直接消费 `ShortTermTrendBuffer` 短期采样。
- 拖动期间保持同一材质代次，只更新裁切与位置。
- 关闭动效后，静态画面仍必须能辨认玻璃、文字与告警。

---

## 3. 液态玻璃光学与可读性

- **玻璃布局（`glassLayout`）**：`panel` 为整块玻璃面板承载嵌套卡片；`floating` 时外层面板不绘制，每组卡片以 `cardRadius` 为圆角各自成为一块完整光学的玻璃透镜（折射、色散、外缘高光、斜面明暗与独立投影），卡片间隙只保留投影并透出真实背景，避免玻璃叠玻璃。
- **光学高度场**：轮廓覆盖、外缘描边与外阴影使用 Corner Squircle 精确 SDF；折射、斜面明暗与焦散带使用独立的光学高度场，其圆角半径不小于斜面宽度（`thickness × 5.2`，上限为玻璃体短边一半的 0.44 倍），厚玻璃在任意圆角下都不出现 45° 折角缝。
- **边缘透镜**：外缘斜面区域几乎不模糊（模糊权重降至内部的 10%），透镜压缩、弯折与色散清晰可辨；背景准备纹理在表面外延 64px，折射偏移夹紧在外延范围内，强透镜不会拉伸边缘像素。
- **厚度表现**：斜面迎光侧提亮、背光侧下沉，外缘亮线内侧另有一道折射次亮线，强度随 `thickness` 与 `highlight` / `counterHighlight` 变化；玻璃体左上方叠加一层低强度宽幅反光，焦散带强度随厚度缩放。
- **染色**：`tintStrength` 以 `color.background` 的色相作为乘性滤光作用于透射背景，保留背景明暗结构；同时按 `surfaceOpacity` 与较低的染色权重向底色混合。
- **嵌套卡片**（`panel`）：卡片迎光内缘微亮、背光内缘微暗，并在卡片下沿外侧投下贴合的接触阴影，形成玻璃胶囊的层次。
- **自适应对比（`adaptiveContrast`）**：材质 Pass 与 Post Pass 共用同一个日光切换函数 `GlassDaylightAmount`，按背景粗模糊亮度判定。
  - 越过切换点：玻璃转为日光水晶态，前景中性色翻转为深墨、语义色转为深宝石色。
  - 未越过切换点：浅色前景文字（由 `GlassParams.z` 判定）区域施加软拐点亮度上限，内容区最强，悬浮布局的外缘斜面保留更多亮度以维持透镜可读。
- **文字可读性**：Post Pass 在字形下方以 8 点环形采样施加柔和暗化光晕，越过日光切换点后消失；`textVibrancy` 使中性色文字与轨道按玻璃下方颜色加亮混色。主题把 `color.shadow` 设为全透明即可关闭 Direct2D 硬投影，只保留柔和光晕。

---

## 4. Cyberpunk

### 4.1 视觉意图

深色工业仪表面板，主框体、连接件、分组槽与数据区形成明确结构。冷青主灯承担信息层级，琥珀用于焦点与警告，红色仅用于危险。霓虹是局部材质层，正文使用干净前景。

### 4.2 色板

| Token | 值 | 用途 |
|---|---|---|
| `cyber.base` | `#0A1017` | 工业底板 |
| `cyber.panel` | `#121B24` | 次级槽体 |
| `cyber.line` | `#345064` | 非发光结构线 |
| `cyber.cyan` | `#48E6F2` | 冷色主灯、正常状态 |
| `cyber.amber` | `#FFB84D` | 焦点、警告 |
| `cyber.red` | `#FF4967` | 危险 |
| `cyber.text` | `#E8F7FA` | 主文字 |
| `cyber.textMuted` | `#91A7B2` | 单位、辅助文字 |

### 4.3 几何与材质参数

| 参数 | 默认值 | 取值域 | 含义 |
|---|---|---|---|
| `primaryCut` | 14 | 0 – 64 | 主框切角（logical px） |
| `secondaryCut` | 9 | 0 – 32 | 次级切角 |
| `outlineWidth` | 1 | 0 – 8 | 结构线宽度 |
| `glow` | 12 | 0 – 100 | 近光晕半径 |
| `ambientRatio` | 0.12 | 0 – 1 | 环境反射强度上限 |
| `panelOpacity` | 0.965 | 0 – 1 | 底板不透明度 |
| `shadow` | 0.34 | 0 – 1 | 轮廓阴影强度 |

材质为 `cyber_punk` 时，玻璃族的参数（`cornerRadius`、`thickness`、`refraction`、`blurRadius`、`clearCenterRatio`、`fogStrength`、`tintStrength`、`shadowRadius`）固定为 0，不随主题配置变化。

### 4.4 布局

- 面板至少含 CPU、GPU、双列 NET/DISK、进度条，以及正常与警告状态。
- 单卡与多卡共享同一视觉规则，多卡不得把文字压缩到不可读。
- 窄面板删减低优先级单位与装饰，不用统一缩放塞入。
- 关闭动效后仍保留完整框体、分级与状态区分。

### 4.5 动效

| 参数 | 默认值 | 取值域 | 含义 |
|---|---|---|---|
| `motionEnabled` | `true` | — | 材质动效总开关 |
| `targetFps` | 30 | 1 – 240 | 目标帧率 |
| `stateTransitionMs` | 140 | 0 – 5000 | 数值变化的亮度反馈时长 |
| `scannerPeriodMs` | 2800 | 0 – 60000 | 扫光周期 |

- 扫光只沿局部进度条或状态槽运动，禁止全屏扫光。
- 数值变化使用一次亮度反馈，文字位置不变。
- 告警使用有限频率脉冲，静帧仍可辨识。
- 不使用持续文本抖动、随机故障剪切或无意义闪烁。

---

## 5. 共用排版

| 角色 | 首选字体 | 回退 | 许可/备注 |
|---|---|---|---|
| UI 正文 | Segoe UI Variable | Segoe UI | Windows 随附；缺字体时回退 |
| 数值等宽 | Cascadia Mono | Consolas | 回退 Consolas |

字号阶梯（100% DPI logical px）：

| 级别 | 字号 | 用途 |
|---|---|---|
| Display | 34 | GPU/CPU 主数值 |
| Title | 18 | 分组标题 |
| Body | 14 | 标签 |
| Caption | 11 | 单位、状态 |

100%/150%/175%/200% DPI 使用同一逻辑阶梯，只在提交到物理像素时统一映射一次。

---

## 6. GPU 不可用占位

`MaterialKind.None` 用于占位态：所有材质参数固定为中性值，动效关闭，目标帧率固定 30。

GPU 渲染在本机不可用（安全模式、设备创建失败、渲染配置非法）时，主面板与工作室预览区呈现同一套固定中性占位，配色取常量 `LegacyFallbackStyleResolver`，不消费主题的 `color.*`：

| 角色 | 值 |
|---|---|
| 占位底色 | `#1E2228` |
| 面板底 | `#282D35` |
| 描边 | `#3C444F` |
| 正文 | `#F2F4F7` |
| 次要文字 | `#B4BBC4` |
| 强调（标题） | `#8FB4D9` |

- 正文对底色的对比度不低于 4.5，次要文字不低于 3.0，由测试锁定。
- 版面为居中三行：标题「该主题需要 GPU 渲染」、原因行「本机不可用 [原因码]」、指引行（检查 DirectX 11 环境、退出安全模式或使用任务栏/Web 监控；工作室预览区给出对应的「编辑与导出仍可继续」指引）；低矮横屏窗口下自动收敛行距防止截断。
- 占位期间不绘制指标、不绘制分组、不发布 GPU 场景；生产窗口底色与 Web 主题色快照采用同一套中性配色。
- 「正在重试」与「本机不可用」的区分落在设置的路线状态行上（`Menu.RouteStatus.Retrying` / `Menu.RouteStatus.GpuUnavailable`）；面板占位在重试窗口内保持同一文案与底色，原因码随事实变化。

---

## 7. 固定场景

用于材质回归对比的固定输入包含：

- 深色渐变、浅色渐变、彩色块、细字与棋盘格五类背景区域。
- CPU 62%、GPU 78%、NET 24.8 MB/s、DISK 41%。
- 正常、警告、危险三种值，以及缺失传感器状态。
- 单卡与多卡两种场景。
- 1280x800、720x800、1280x420 三种窗口形态。
- 时间与随机种子固定，重复渲染的哈希必须可比较。

机器可读的令牌定义见同目录 [tokens.json](tokens.json)。
