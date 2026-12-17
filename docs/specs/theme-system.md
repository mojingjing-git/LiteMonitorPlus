# 主题文件格式规格

本文描述 LiteMonitor++ 主题文件的完整格式：顶层段与字段语义、取值范围与缺省行为、颜色写法与解析规则、布局与字体的缩放规则、GPU 材质扩展段、主题目录与加载优先级、导出契约以及校验规则与错误码。

适用范围：随程序发布的内置主题、用户在主题工作室中保存的主题、主题市场安装的主题，三者使用同一份文件格式与同一套加载语义。本文规定的是**文件契约**（键名、取值、解析、校验、落盘行为）；渲染器内部的绘制实现不在本文范围内。

适用对象：主题文件作者、主题工作室与主题市场插件的维护者、以及需要在脚本中生成或校验主题文件的自动化流程。

---

## 1. 总览

### 1.1 主题文件是什么

主题文件是一个 UTF-8 编码的 JSON 文档，扩展名 `.json`，描述一份 GPU 外观定义：面板几何、字体、颜色、阈值、可选背景配置，以及必填的 GPU `rendering` 渲染段。

一个主题文件只描述一份外观，不含任何机器相关的运行时数据（窗口句柄、缓存、渲染状态）。运行时产生的对象（例如已创建的字体）不写回文件。

### 1.2 主题目录与命名空间

全系统只存在**一个**主题目录：

```
<AppContext.BaseDirectory>/resources/themes
```

它同时承担三种角色：

- 发布包携带的内置主题所在目录；
- 主题工作室保存主题时写回的目录；
- 主题市场安装主题时写入的目录。

⇒ 因此**不存在独立的"用户目录"或"市场安装目录"**，三类主题共享同一个平铺命名空间，同一目录下文件名互不相同即视为不同主题。

主题目录不存在时由 `ThemeManager` 创建。目录内只有扩展名为 `.json` 且声明合法 GPU `rendering` 段的文件会被枚举为可用主题；文件名去掉 `.json` 后的部分就是主题名（例如 `LiquidGlass_GPU.json` 的主题名为 `LiquidGlass_GPU`）。临时文件采用 `.litemonitor-tmp` 后缀，天然不会被 `*.json` 匹配。

主题工作室的草稿恢复目录 `%LocalAppData%\LiteMonitor++\theme-studio\drafts` 只保存未提交的编辑草稿，**不是主题来源**，加载器不读取它。

### 1.3 主题身份

主题以**文件名**为身份标识：文件名（不含扩展名）即主题 id，用于设置项 `Settings.Skin`、主题选择列表、市场安装记录与卸载流程。

⇒ 主题文件内部的 `name` 字段只是展示用标题，不参与身份判定，也不决定加载优先级。

---

## 2. 文件格式

### 2.1 编码与 JSON 方言

| 项目 | 规则 |
| --- | --- |
| 编码 | UTF-8。加载器读取时接受带 BOM 的文件；工作室与导出器写出的文件不带 BOM。 |
| JSON 方言 | 标准 JSON。加载路径允许尾随逗号（`AllowTrailingCommas`）；**市场校验路径不允许**尾随逗号、注释，嵌套深度上限 64。 |
| 缩进 | 不影响语义。工作室写出的文件为缩进格式。 |
| 根节点 | 必须是 JSON 对象；根节点为数组或标量时加载失败。 |

### 2.2 键名匹配与未知键

- **所有已知键名大小写不敏感**：`Background`、`background`、`BACKGROUND` 等价。
- 未知键**必须被保留**并原样往返：顶层以及 `layout` / `font` / `color` / `thresholds` / `backdrop` / `rendering` 各层都支持扩展数据，未知键在读取、保存、导出后依然存在。
- 当未知键与已知属性同名（忽略大小写）时，**已知属性获胜**：扩展数据中的同名键在解析后被剔除，避免出现「同一个键有两个值」的歧义。

### 2.3 顶层结构

一个完整主题文件的顶层段如下（各段都可缺省，缺省行为见第 3 章）：

```jsonc
{
  "version": 5,
  "name": "Liquid Glass GPU",
  "layout":   { "width": 268, "rowHeight": 38, "padding": 12, "cornerRadius": 26, "groupRadius": 16, "barStyle": 1 },
  "font":     { "family": "Segoe UI Variable", "valueFamily": "Segoe UI Variable", "title": 12.0, "bold": true },
  "color":    { "background": "#0B1322", "groupBackground": "rgba(14,24,42,0.38)", "border": "#DCF2FF", "textTitle": "#FFFFFF", "valueSafe": "#5CF5CE" },
  "rendering": {
    "version": 1,
    "backend": "gpu",
    "family": "liquid_glass",
    "material": "liquid_glass",
    "parameters": {
      "backdropMode": "wallpaper",
      "headerPlacement": "inside",
      "cornerRadius": 26,
      "thickness": 4.0,
      "ior": 1.51,
      "refraction": 3.6,
      "dispersion": 0.90,
      "blurRadius": 11,
      "vibrancy": 1.48,
      "adaptiveContrast": 0.95,
      "sparklineEnabled": true,
      "sparklineStyle": "area"
    },
    "motion": { "motionEnabled": false, "targetFps": 60 }
  }
}
```

主面板仅支持 GPU 主题，所有主题均须声明 `rendering.backend = "gpu"` 且通过 `ThemeSchemaRegistry` / `ThemeRenderingConfig.Validate()` 校验（准入规则见 4.6）。内置主题目录随包提供 10 套覆盖 6 大着色器家族的旗舰主题，默认出厂主题为 `LiquidGlass_GPU`（支持实时底层窗口穿透与明暗自适应）。

### 2.4 开放 Schema 注册表与 AI 主题 CLI

`ThemeSchemaRegistry` 是所有 GPU 着色器家族、开放参数元数据、取值区间与默认模板的单一真源，由运行时渲染器、主题工作室与 `LiteMonitor.Cli` 共同消费：

- **6 大着色器家族（`rendering.family`）**：`liquid_glass`（液态玻璃）、`cyber_hud`（赛博装甲 HUD）、`vapor_synth`（蒸汽波合成器）、`nixie_brass`（辉光管黄铜仪表）、`crt_terminal`（复古 CRT 磷光终端）、`frosted_minimal`（极致性能极简雾面）。
- **4 种背景源模式（`rendering.parameters.backdropMode`）**：`none`（纯不透明/极致性能，零背景 Pass）、`procedural`（程序化极光/渐变）、`wallpaper`（多显示器壁纸光学透镜，零 WDA 桌面捕获）、`live`（实时桌面穿透，需接受 WDA 捕获策略，拒绝时优雅回退至 `wallpaper`）。
- **CLI 命令集（`LiteMonitor.Cli`）**：
  - `theme-schema [--family=<id>]`：导出完整机器可读 JSON Schema（家族列表、参数类型/区间/分层与枚举）。
  - `theme-init --family=<id> --out=<file> [--name=<title>] [--backdrop=<mode>]`：按指定家族生成零废弃字段的标准主题脚手架。
  - `theme-validate --path=<file> [--route=gpu] [--material=auto|<id>]`：执行与客户端及市场一致的严格校验。
  - `theme-inspect --path=<file>`：返回主题所属家族、背景模式、激活 Pass 链路与性能档位摘要。
  - `theme-list [--dir=<themesDir>]`：枚举目录内所有主题及其有效性与家族归属。
  - `theme-render --path=<file> --out=<png> [--mode=vertical|horizontal] [--backdrop=vibrant|light|dark|wallpaper|procedural|transparent] [--dpi=96|120|144]`：经无头 GPU 宿主 `ThemeRenderHost` 执行真实 D3D11/D2D 离屏渲染并输出 PNG 与 Pass/耗时/资源遥测 JSON。

---

## 3. 顶层段 schema

### 3.1 `name`

| 类型 | 缺省 | 语义 |
| --- | --- | --- |
| string | `"Default"` | 展示用标题。主题选择列表与导出元数据使用它。 |

`name` 与文件名互不约束：文件名决定身份，`name` 只影响显示。缺省即 `"Default"`，不会被自动改写为文件名。

### 3.2 `version`

| 类型 | 缺省 | 语义 |
| --- | --- | --- |
| number（整数） | `3` | 主题格式的作者声明版本。 |

`version` 目前只被记录并透出到诊断信息与外观快照中，**加载器不对它取值做校验，也不做版本迁移**（见第 10 章）。

### 3.3 `layout`

控制面板几何与装饰。缺失时整段使用缺省值。

| 字段 | 类型 | 缺省 | 取值范围 | 语义 |
| --- | --- | --- | --- | --- |
| `width` | number | `240` | 正数 | 面板逻辑宽度。**运行时由设置项 `PanelWidth` 覆盖**，文件里的取值不生效。 |
| `layoutScale` | number | `1.0` | 正数 | 运行期记录的布局缩放系数，由 `Theme.Scale` 写入，文件里的取值不生效。 |
| `rowHeight` | number | `40` | 正数 | 单行高度（逻辑像素）。 |
| `padding` | number | `12` | 正数 | 面板内边距。 |
| `cornerRadius` | number | `12` | ≥ 0 | 主面板圆角半径。 |
| `groupRadius` | number | `10` | ≥ 0 | 分组卡片圆角半径。 |
| `groupPadding` | number | `8` | ≥ 0 | 分组内部内边距。 |
| `groupSpacing` | number | `30` | ≥ 0 | 分组之间的间距。 |
| `groupBottom` | number | `0` | ≥ 0 | 分组区域底部留白。 |
| `itemGap` | number | `6` | ≥ 0 | 同组内条目之间的间距。 |
| `groupTitleOffset` | number | `6` | ≥ 0 | 分组标题与组内容之间的偏移。 |
| `frameStyle` | number | `0` | `0`/`1`/`2`/`3` | 外框样式：`0` 无外框、`1` 切角、`2` 圆角描边、`3` 静态全息边框。未知值按 `0` 处理。 |
| `frameWidth` | number | `0` | `0`–`8` | 外框线宽（逻辑单位）。 |
| `frameLength` | number | `0` | `0`–`64` | 切角长度，仅 `frameStyle = 1` 有意义。 |
| `scanline` | number | `0` | `0`–`100` | 扫描线强度。 |
| `glow` | number | `0` | `0`–`100` | 辉光强度。 |
| `grid` | number | `0` | `0`–`100` | 网格强度。 |
| `barStyle` | number | `0` | `0`/`1`/`2` | 条形图样式：`0` 单色、`1` 渐变、`2` 纹理。未知值按 `0` 处理。 |

`frameStyle`/`frameWidth`/`frameLength`/`scanline`/`glow`/`grid`/`barStyle` 的缺省值均为 `0`，写出时**不落键**（缺键与 `0` 等价）。

### 3.4 `font`

| 字段 | 类型 | 缺省 | 语义 |
| --- | --- | --- | --- |
| `family` | string | `"Microsoft YaHei UI"` | 标题与文本的字体族。 |
| `valueFamily` | string | `"Consolas"` | 数值列的等宽字体族；为空时回落到 `family`。 |
| `title` | number | `11.5` | 标题字号。 |
| `group` | number | `10.5` | 分组标题字号。 |
| `item` | number | `10.0` | 条目标题字号。 |
| `value` | number | `10.5` | 数值字号。 |
| `bold` | bool | `true` | 四类字体的统一加粗开关。 |

字号是逻辑单位（与 96 DPI 对应的点值）。字体创建失败时，四类字体统一回落到系统标题字体。

> `font.scale` **不是**本格式的字段：文件里出现该键时按未知扩展键保留，不参与任何字号计算（见第 10 章）。

### 3.5 `thresholds`

各指标的状态阈值，结构为 `warn` / `crit` 两个数字。缺失时使用缺省值。

| 子段 | `warn` 缺省 | `crit` 缺省 | 单位 |
| --- | --- | --- | --- |
| `load` | `65` | `85` | % |
| `temp` | `50` | `70` | ℃ |
| `vram` | `65` | `85` | % |
| `mem` | `65` | `85` | % |
| `netKBps` | `2097152` | `8388608` | KB/s |

该段被加载器读取并参与状态着色。主题工作室只提供颜色编辑，不持久化对该段的修改：构建保存/导出载荷时，未提交的 `thresholds` 覆盖会被清除并恢复为源文档值，源文件里已有的 `thresholds` 段按原样保留。

### 3.6 `color`

颜色字段。必需字段缺省为内置深色主题的取值；可选字段缺失即为"未声明"（写出时不落键）。

| 字段 | 类型 | 缺省 | 语义 |
| --- | --- | --- | --- |
| `background` | color | `#202225` | 窗口背景。 |
| `textTitle` | color | `#FFFFFF` | 标题文字。 |
| `textGroup` | color | `#B0B0B0` | 分组标题文字。 |
| `textPrimary` | color | `#EAEAEA` | 正文与条目标题。 |
| `textSecondary` | color | 未声明 | 次要文字。 |
| `valueSafe` | color | `#66FF99` | 正常状态数值。 |
| `valueWarn` | color | `#FFD666` | 警告状态数值。 |
| `valueCrit` | color | `#FF6666` | 严重状态数值。 |
| `barBackground` | color | `#1C1C1C` | 条形图轨道。 |
| `barLow` | color | `#00C853` | 条形图低段。 |
| `barMid` | color | `#FFAB00` | 条形图中段。 |
| `barHigh` | color | `#D50000` | 条形图高段。 |
| `groupBackground` | color | `#2B2D31` | 分组卡片背景。 |
| `border` | color | 未声明 | 描边颜色。 |
| `shadow` | color | 未声明 | 阴影颜色。 |

颜色的书写格式与解析规则见第 5 章。

### 3.7 `backdrop`

背景层配置。**整段缺失**表示使用内置背景绘制路径（不绘制额外背景层）；整段存在时按下表渲染。

| 字段 | 类型 | 缺省 | 取值范围 | 语义 |
| --- | --- | --- | --- | --- |
| `mode` | string | `"solid"` | `solid` / `gradient` / `glass` | 背景模式；`glass` 表示请求玻璃背景效果。 |
| `opacity` | number | `0.75` | `0`–`1` | 背景不透明度。 |
| `blur` | number | `12` | `0`–`32` | 背景模糊半径。 |
| `tint` | color | `background` 的取值 | 任意颜色 | 背景着色。 |
| `gradientStart` | color | `background` 的取值 | 任意颜色 | 渐变起点色。 |
| `gradientEnd` | color | `groupBackground` 的取值 | 任意颜色 | 渐变终点色。 |
| `gradientAngle` | number | `90` | 角度（度） | 渐变方向。 |
| `noise` | number | `0` | `0`–`100` | 噪点强度。 |
| `edgeGlow` | number | `0` | `0`–`100` | 边缘辉光强度。 |
| `fps` | number | `2` | `1`–`6` | 背景动画帧率。 |

`tint`、`gradientStart`、`gradientEnd` 缺省时**跟随其它字段**：`tint` 与 `gradientStart` 取 `color.background`，`gradientEnd` 取 `color.groupBackground`。

所有越界数值在运行时被夹取到区间边界；该归一化只作用于运行期副本，**不回写主题文件**。

---

## 4. `rendering`：GPU 渲染必填段

`rendering` 段声明 GPU 渲染后端与材质，是所有主题文件的必填段。缺失 `rendering` 段或 `backend != "gpu"` 的文件将被加载器、主题工作室与主题市场校验器拒绝（准入规则见 4.6）。

### 4.1 结构与字段

| 字段 | 类型 | 缺省 | 取值 | 语义 |
| --- | --- | --- | --- | --- |
| `version` | number | `1` | 必须为 `1` | 渲染配置版本。 |
| `backend` | string | `"gpu"` | 必须为 `"gpu"` | 渲染后端，只接受 `"gpu"`。 |
| `material` | string | `"liquid_glass"` | `liquid_glass` / `cyber_punk` | GPU 材质类型。 |
| `parameters` | object | 空对象 | 键值见 4.3 | 材质参数。 |
| `motion` | object | 见 4.5 | 键值见 4.5 | 动效参数。 |

`backend`、`material`、`glassStyle` 的比较忽略大小写与首尾空白。

### 4.2 致命校验规则

下列规则不满足时，`rendering` 段被判定为无效（校验错误列表非空），主题加载器与市场校验器拒绝该文件；若在运行期遇到非法渲染配置，路线判定将其导向 `GpuUnavailable` 占位（原因码 `rendering_configuration_invalid`）：

| 规则 | 错误文案 |
| --- | --- |
| `version` 必须为 `1` | `rendering.version must be 1.` |
| `backend` 必须为 `gpu` | `rendering.backend must be gpu.` |
| `material` ∈ {`liquid_glass`,`cyber_punk`} | `rendering.material must be liquid_glass or cyber_punk.` |
| `material = liquid_glass` ⇒ `parameters.liveBackground` 必须是**已存在的布尔值** | `liquid_glass requires parameters.liveBackground.` |
| `material = cyber_punk` ⇒ `parameters.liveBackground` 不得为 `true` | `cyber_punk must not request desktop capture.` |
| `parameters.visualPreset` 存在时必须是字符串 | `rendering.parameters.visualPreset must be a string.` |
| `visualPreset` ∈ {`default`,`nebulaAurora`,`nixieBrass`,`crtPhosphor`} | `rendering.parameters.visualPreset is not supported.` |
| `visualPreset = default` ⇒ 材质必须为受支持的 GPU 材质 | `rendering.parameters.visualPreset=default requires a supported GPU material.` |
| `visualPreset = nebulaAurora` ⇒ 材质必须为 `liquid_glass`；其余命名预设 ⇒ 材质必须为 `cyber_punk` | `rendering.parameters.visualPreset=<value> requires <material>.` |
| `visualPreset = nebulaAurora` ⇒ `liveBackground = false` | `rendering.parameters.visualPreset=nebulaaurora requires liveBackground=false.` |
| `visualPreset = nebulaAurora` ⇒ `glassStyle` 不得为 `floatingtoolbar` | `rendering.parameters.visualPreset=nebulaaurora does not support floatingToolbar.` |

⇒ `liveBackground` 取 `false` 同样满足 `liquid_glass` 的要求：该规则约束的是"必须显式声明是否为布尔"，不是"必须为真"。

数值参数与动效参数的越界规则见 4.3 与 4.5。

### 4.3 `family`、`parameters` 与开放光学配置

`rendering.family` 声明主题所属着色器家族（`liquid_glass` / `cyber_hud` / `vapor_synth` / `nixie_brass` / `crt_terminal` / `frosted_minimal`）；未显式写出时按 `rendering.material` 与 `visualPreset` 兼容推导。全部 60 项开放参数的精确名称、类型、默认值、基础/高级分层与取值域以 `ThemeSchemaRegistry` 为唯一真源（可通过 `LiteMonitor.Cli theme-schema` 实时导出）。

常用核心参数分组如下：

| 分组 | 代表参数 | 语义说明 |
| --- | --- | --- |
| 背景与布局 | `backdropMode`、`headerPlacement`、`surfaceMargin`、`cornerRadius`、`cardRadius`、`squircleExponent`、`glassStyle`、`glassLayout` | 控制背景源（`none`/`procedural`/`wallpaper`/`live`）、组标题位置（`inside`/`outside`）、液态玻璃整板/悬浮布局、DirectComposition 外阴影留白及几何圆角 |
| 玻璃光学 | `thickness`、`ior`、`refraction`、`dispersion`、`blurRadius`、`fogStrength`、`clearCenterRatio`、`vibrancy`、`surfaceOpacity`、`tintStrength`、`adaptiveContrast`、`causticStrength`、`textVibrancy` | 驱动 3D 凸面弯月面斯涅尔折射、RGB 色散、Dual Kawase 模糊金字塔、亮暗壁纸自适应对比保护与中性色文字随背景染色 |
| 光照与泛光 | `highlight`、`counterHighlight`、`pointerLight`、`shadow`、`shadowRadius`、`glow`、`bloomIntensity`、`bloomThreshold`、`bloomRadius`、`ambientRatio`、`panelOpacity` | 驱动双瓣高光、指针高光、外投影与线性空间 HDR Dual Kawase 泛光 |
| 家族专属 | `metalBrush`、`circuitIntensity`、`gridIntensity`、`gridSpeed`、`tubeSpecular`、`cathodeMesh`、`scanlineIntensity`、`phosphorMask`、`crtCurvature`、`vignetteStrength`、`flickerStrength` | 分别作用于 `cyber_hud`、`vapor_synth`、`nixie_brass` 与 `crt_terminal` 独立着色器 |
| 前景与趋势 | `barShape`、`barHighlight`、`barSegments`、`barSegmentGap`、`barGlow`、`barHeightScale`、`sparklineEnabled`、`sparklineStyle`、`sparklineHeight`、`sparklineGlow` | 驱动 Direct2D 1.1 进度条形态、自发光与 `area`/`line`/`bars` 实时迷你趋势图 |

所有 6 大着色器家族统一消费主题的 `font.*` 与全套 `color.*` 调色板；`rendering.parameters.visualPreset` 仅作为兼容扩展字段保留。

### 4.4 `glassStyle` 语义

`glassStyle` 适用于 `liquid_glass`，取 `standard` 或 `floatingtoolbar`（大小写不敏感）：

- `standard`：标准玻璃卡片面板。
- `floatingtoolbar`：悬浮胶囊工具条玻璃，圆角夹紧至 `min(宽, 高) / 2` 并省略卡片内部分割线。

`glassLayout` 适用于 `liquid_glass` 的 `standard` 形态，取 `panel`（缺省）或 `floating`：

- `panel`：整块玻璃面板承载全部分组卡片，卡片为面板内的嵌套胶囊。
- `floating`：外层面板透明，每组卡片是一块独立悬浮的玻璃，圆角取 `cardRadius`，`color.groupBackground` 作为卡片玻璃的薄染层；卡片间隙只绘制投影，分组标题位置自动收口为 `inside` 以避免标题裸浮于透明区。

`textVibrancy`（0–1，缺省 0）仅作用于 `liquid_glass`：中性色前景（文字、轨道）与玻璃下方颜色做加亮混色，语义色与翻转后的深色墨迹不受影响。

### 4.5 `motion`：动效参数

| 参数 | 类型 | 取值域 | liquid_glass 缺省 | cyber_punk 缺省 |
| --- | --- | --- | --- | --- |
| `motionEnabled` | bool | 必须为布尔 | `true` | `true` |
| `targetFps` | number（整数） | `1`–`240` | `30` | `30` |
| `stateTransitionMs` | number | `0`–`5000` | `180` | `140` |
| `scannerPeriodMs` | number | `0`–`60000` | `0` | `2800` |

`motion` 段缺失即全部采用缺省值。非法取值分别报 `rendering.motion.X must be an integer in [min, max].` 与 `rendering.motion.motionEnabled must be a boolean.`。

### 4.6 GPU 主题判定与严格准入

主题判定入口为 `ThemeKindClassifier`，对 JSON 原文（`FromJsonNode`）与反序列化后的主题对象（`FromTheme`）给出一致结论：

| 条件 | 类型 |
| --- | --- |
| `rendering` 块存在且 `backend == "gpu"`（trim 后大小写不敏感） | `ThemeKind.Gpu` |
| 没有 `rendering` 块、`rendering: null`、或 `backend != "gpu"` | `ThemeKind.Unsupported` |

`ThemeManager.Inspect` / `LoadWithResult`、`ThemeDocumentSession`（打开、按字节打开与恢复草稿）、`ThemeMarketValidator` 与 `LiteMonitor.Cli` 均执行严格 GPU 准入：

- 合法 GPU 主题（`ThemeKind.Gpu` 且 `ThemeRenderingConfig.Validate()` 零错误）正常放行；
- 缺少 `rendering` 块、`backend != "gpu"` 或校验失败的文件直接拒绝，磁盘原始字节保持不变；
- 解析与校验忽略 `rendering.fallback` 与 `rendering.fallbackStyle`，将其作为未知扩展键在往返中保留，且 `Validate()` 仅输出致命错误列表。

### 4.7 运行时归一化与非法值回退

材质参数在进入渲染前会被再归一化一次（与 4.2 的致命校验是两级不同口径）：

| 情况 | 运行时行为 |
| --- | --- |
| 参数缺失 | 采用材质缺省值。 |
| 参数不是数值或不是有限数 | 采用材质缺省值。 |
| 数值超出取值域 | 夹取到区间边界。 |
| `glassStyle` 未知 | 回落到 `standard`。 |
| `glassLayout` 缺失或 `glassStyle = floatingtoolbar` | 按 `panel` 处理。 |

⇒ 通过致命校验的 `rendering` 段，其材质参数最终一定落在取值域内。

### 4.8 渲染路线裁决

实际路线由 `RenderingRoutePolicy.Decide` 裁决，结果为 **GPU 固定输入**（`GpuFixedInput`）、**GPU 实时桌面背景**（`GpuLiveBackground`）或 **GPU 不可用占位**（`GpuUnavailable`，携带原因码）：

| 条件 | 结果路线 | 原因码 |
| --- | --- | --- |
| `rendering` 段缺失 | `GpuUnavailable`（占位） | `rendering_configuration_absent` |
| `rendering` 校验失败 | `GpuUnavailable`（占位） | `rendering_configuration_invalid` |
| 安全模式 | `GpuUnavailable`（占位） | `safe_mode` |
| `material = cyber_punk` 或命名视觉预设 | `GpuFixedInput` | 无 |
| `material = liquid_glass`，用户未开启实时背景 | `GpuFixedInput` | 无 |
| 开启实时背景但未接受屏幕捕获策略 | `GpuFixedInput` | `wda_capture_policy_not_accepted` |
| 开启实时背景且策略已接受 | `GpuLiveBackground` | 无 |

- GPU 不可用时主面板显示固定中性占位与原因码，用户的主题选择不被改写；占位视觉与重试语义见 `docs/architecture/rendering.md` §2.7。
- 「实时桌面背景」只在已进入 GPU 路线后参与判定，决定背景来源。

---

## 5. 颜色格式与解析

### 5.1 支持的写法

| 写法 | 形式 | 说明 |
| --- | --- | --- |
| 十六进制短式 | `#RRGGBB` | 6 位，alpha 隐含为 `FF`。 |
| 十六进制长式 | `#AARRGGBB` | 8 位，**alpha 在最前两位**。 |
| 函数式 | `rgba(r, g, b, a)` | `r`/`g`/`b` 为 `0`–`255` 整数，`a` 为 `0`–`1` 实数。 |
| 命名色 | 颜色名 | 使用系统已知的命名色（含 `transparent`）。 |

解析前的空白会被去除。空字符串与纯空白按"全透明"处理（合法结果，用于可选颜色槽）。

### 5.2 解析规则

- 以 `#` 开头：长度必须为 6 或 8，否则报错「十六进制颜色长度必须是 6 或 8 位…」；含非十六进制字符则报错。
- 以 `rgba(` 开头：必须恰好 4 段。`r`/`g`/`b` 必须是 `0`–`255` 的整数，`a` 必须是 `0`–`1` 的实数；非数字、`NaN`、无穷或越界都报错。alpha 字节由 `a × 255` 四舍五入（远离零方向）后夹取到 `0`–`255` 得到。
- 其余：按命名色查找，系统已知色名直接采用；未知名称报错「未知命名色：…」。

数值一律按不变文化（InvariantCulture）解析，不受运行环境区域设置影响。

### 5.3 非法颜色的行为

- 运行时解析单个颜色失败时，结果为**全透明**（不抛异常），保证界面不会因为一处颜色写错而中断。
- 需要报告颜色问题的入口是校验接口：它对已知颜色字段逐个检查，返回"字段路径: 诊断"形式的列表。

### 5.4 颜色校验覆盖范围

校验只覆盖**已声明了颜色值的已知字段**：

- `color` 段：`background`、`textTitle`、`textGroup`、`textPrimary`、`textSecondary`、`valueSafe`、`valueWarn`、`valueCrit`、`barBackground`、`barLow`、`barMid`、`barHigh`、`groupBackground`、`border`、`shadow`。
- `backdrop` 段：`tint`、`gradientStart`、`gradientEnd`。

字段缺失不算错误；未知扩展字段不按颜色解析。

---

## 6. 缩放规则

### 6.1 缩放的两个系数

| 系数 | 来源 | 含义 |
| --- | --- | --- |
| `dpiScale` | 窗口 `Graphics.DpiX / 96` | 系统 DPI 比例。 |
| `userScale` | 设置项 `UIScale` | 用户选择的界面缩放倍率。 |

### 6.2 布局缩放

布局几何按 `dpiScale × userScale` 缩放，参与缩放的字段：

`width`、`rowHeight`、`padding`、`cornerRadius`、`groupRadius`、`groupPadding`、`groupSpacing`、`groupBottom`、`groupTitleOffset`、`itemGap`。

缩放守卫：系数 ≤ 0 或与 1 的差小于 `0.01` 时不缩放。

**不参与布局缩放**的字段：`frameWidth`、`frameLength`、`scanline`、`glow`、`grid`、`barStyle`、`frameStyle`。它们的物理尺寸由外观选项按统一系数单独换算（见 6.4），避免同一尺寸被缩放两次。

### 6.3 字体缩放

字号只按 `userScale` 缩放，**不乘 DPI 比例**。

⇒ 因此**字体与布局是各自独立缩放的**：布局尺寸随 DPI 变化，字号只随用户倍率变化。

字体缩放时先释放已创建的字体对象再重建，避免句柄泄漏。

### 6.4 装饰尺寸的物理像素换算

`frameWidth` 与 `frameLength` 是逻辑尺寸，换算规则为：

1. 先按取值域夹取：`frameWidth` → `0`–`8`，`frameLength` → `0`–`64`，`scanline`/`glow`/`grid` → `0`–`100`；未知 `frameStyle` 归为 `0`，未知 `barStyle` 归为 `0`。
2. 再乘 `dpiScale × userScale` 得到物理像素。
3. 最后按客户区尺寸二次夹紧：`frameWidthPx` 不超过客户区宽度的一半，`frameLengthPx` 不超过客户区高度的一半。

⇒ 装饰尺寸在任何缩放倍率下都不会超出窗口客户区。

### 6.5 调用约定

主题加载完成后必须调用一次 `Theme.Scale(dpiScale, userScale)`：它把 `layout.layoutScale` 置为 `dpiScale × userScale`、对布局几何缩放、并按 `userScale` 重建四类字体。

在竖排布局下，主题中的 `layout.width` 不参与窗体宽度计算：窗体宽度由设置项 `PanelWidth` 与同一缩放系数决定。

---

## 7. 加载、优先级与同名处理

### 7.1 加载流程

1. 校验主题名（见 7.5）；非法名直接走失败回退。
2. 读取主题目录下的 `<名称>.json` 字节，计算 SHA-256 作为来源标识。
3. 反序列化（已知键大小写不敏感，允许尾随逗号），随后剔除与已知属性同名的扩展键。
4. 创建字体（失败时回落到系统标题字体）。
5. 主题生效，随后按第 6 章执行缩放。

### 7.2 失败回退与配置迁移

任何一步失败（文件不存在、JSON 非法、缺少合法 GPU `rendering` 段、主题名非法、读取异常）时：

- `ThemeManager.LoadWithResult` 回退加载默认内置 GPU 主题 `LiquidGlass_GPU`（`ThemeManager.DefaultSkin`）；若默认主题亦缺失，再回退为内置 GPU 缺省对象；
- `SettingsHelper.Load()` 启动时检查 `Settings.Skin`，若对应主题不存在或未通过 GPU 主题准入校验，则自动迁移为 `LiquidGlass_GPU`；
- 加载结果（请求名、来源路径、来源摘要、是否成功、是否使用缺省、错误信息）保存在最近一次加载结果中，供诊断中心与状态行读取。

`IsGpuTheme(name)` 读取文件中的 `rendering` 段并验证 `ThemeKind.Gpu` 与 `Validate()`，不触发完整加载，也不改变当前主题。

启动期的 GPU 能力预探测判定本机不可用时，设置页与托盘菜单的主题条目追加「本机不可用」后缀（`Menu.RouteSuffixGpuUnavailable`）；选择后仍落盘生效，主面板显示不可用占位。

### 7.3 优先级

由于三类主题共享同一个目录（1.2），**不存在目录级优先级**；生效规则是文件级唯一的：目录下每个文件名对应一份主题，磁盘上存在的那份即生效。

实际的优先级体现在三处：

| 场景 | 规则 |
| --- | --- |
| 程序升级 | 更新器**不得覆盖**主题目录下的任何文件 ⇒ 用户改过的主题、市场安装的主题优先于发布包携带的内置版本。 |
| 主题工作室保存 | 直接写回主题目录下的同名文件，覆盖该主题。 |
| 主题市场安装 | 目标文件已存在且不是本市场安装的（内置主题、手动放入的文件、其它来源的残留）时**拒绝安装**，提示先移除该文件；目标是本市场安装的、且安装后未被改动时允许更新覆盖；安装后被用户改动过则拒绝覆盖，需先卸载。 |

⇒ 同名主题不会"后加载者胜出"，而是**由写入规则决定谁有资格占用这个文件名**。

### 7.4 市场安装的事务与校验

市场安装的主题必须满足：

- 下载路径在允许的前缀白名单内；
- 载荷 SHA-256 与市场索引声明一致；
- 通过市场主题校验（第 9 章）；
- 安装采用事务方式落盘：暂存 → 原子替换 → 写安装记录 → 清理暂存；中断的安装在下次启动时会被恢复处理。

卸载一个当前正在使用的主题时，必须先切换到其它主题。

### 7.5 主题名合法性

主题名（文件名去扩展名）必须满足：

- 非空，且不含首尾空白；
- 不以 `.` 结尾；
- 不含文件系统非法字符，也不含路径分隔符；
- 不是 `.` 或 `..`；
- 不是 Windows 保留名（`CON`、`PRN`、`AUX`、`NUL`、`COM1`–`COM9`、`LPT1`–`LPT9`）。

违反任一条时，主题名非法，对应操作以参数错误终止。

---

## 8. 导出契约

### 8.1 JSON 导出的语义等价

导出 JSON 时：

- 导出载荷与工作室会话当前修订**同源**：会话载荷由源文件字节与未提交的路径补丁构建，导出结果与该载荷逐字节一致。
- 未知扩展键被保留；模型缺省值**不会被物化**（源文件里没有的块不会被写出）。
- 导出不改变会话状态，也不写入源主题文件。
- 导出的文件是符合本规格的主题文件：把它以合法文件名放入主题目录后，加载器与工作室都能读取，且与导出时的会话语义等价（同一套反序列化口径、同样的未知键保留与缺省不物化规则）。
- 导出前只做结构校验与 `rendering` 段校验；校验问题以诊断形式随导出结果返回，不改变导出本身是否成功。

导出结果包含：成功标志、错误信息、写入路径、写入文件字节的 SHA-256 与字节数、诊断列表。SHA-256 与字节数都基于**实际写入磁盘的字节**计算。

### 8.2 原子写要求

主题文件的所有写入（工作室保存、导出、市场安装提交）必须走同一个原子写核心：

1. 在目标同目录写临时文件，并用 `WriteThrough` 选项 + 落盘刷新确保数据真正写盘；
2. 目标不存在 ⇒ 原子移动就位；目标存在 ⇒ 使用同卷原子替换（保留 ACL）；替换能力不可用时退回到带覆盖的移动；
3. **任何情况下都不得先删除目标文件**；
4. 失败时删除临时文件并原样抛出异常。

⇒ 写入失败时目标文件内容保持不变，调用方不会收到"保存成功"的结论。

另存为新主题走同目录暂存文件 + 不覆盖落位：目标文件已存在时该操作失败，不产生覆盖。

临时文件使用 `.litemonitor-tmp` 后缀，不会被当作主题枚举；目录中残留超过 10 分钟的临时文件会被清理。

### 8.3 效果图与投稿资料

出图路线枚举 `ThemeExportImageRoute` 包含 `Gpu`（主面板竖向/横向 GPU 渲染器真实产出）与 `Taskbar`（独立轻量任务栏渲染器产出）。

- **主面板形态（竖向 240×420 / 横向 400×120）**：仅支持通过校验的 GPU 主题，由 `GpuSceneRenderer` 固定输入渲染后回读帧缓冲。GPU 不可用、主题校验失败或产物校验失败时删除半成品并返回失败，不产图。
- **任务栏形态（400×32）**：由 `TaskbarRenderer` 常规绘制产出，路线标记为 `Taskbar`，配色取主题 `color.*` 或设置配色；请求 `Gpu` 偏好导出任务栏形态时报错失败。
- **投稿资料**：包含 `theme.json`、`submission.json`、`README.txt`、`preview.png`（竖向 GPU 效果图）。`submission.json` 的 `route` 字段固定为 `"gpu"`，`previewRoute` 为 `"gpu"`，`previewIsFallback` 恒为 `false`。
- 颜色校验不通过、`rendering` 校验不通过或 GPU 效果图未产出时，直接阻断投稿资料生成并返回失败原因。

---

## 9. 校验规则与错误码

主题的结构与市场合规校验集中在 `ThemeMarketValidator`；命令行工具 `theme-validate` 与市场安装共用同一套规则与错误码。

### 9.1 校验顺序与规则

| 序号 | 检查 | 失败错误码 |
| --- | --- | --- |
| 1 | 文件大小 ≥ 1 字节 | `theme_empty` |
| 2 | 文件大小 ≤ 262144 字节（256 KiB） | `theme_too_large` |
| 3 | 声明大小（若提供）等于实际字节数 | `theme_size_mismatch` |
| 4 | 严格 UTF-8 解码成功（接受前导 BOM） | `theme_utf8_invalid` |
| 5 | JSON 解析成功（无注释、无尾随逗号、深度 ≤ 64） | `theme_json_invalid` |
| 6 | 根节点为对象 | `theme_root_not_object` |
| 7 | 属性名与字符串值都不含 `http://` / `https://` | `theme_remote_reference` |
| 8 | 已知颜色字段全部可解析 | `theme_color_invalid` |
| 9 | 索引声明的路线为 `gpu`（`legacy` / `fallback` 等均非法） | `theme_route_invalid` |
| 10 | 索引声明的材质为 `liquid_glass` 或 `cyber_punk` | `theme_material_invalid` |
| 11 | `rendering` 段存在且为对象 | `theme_rendering_required` / `theme_rendering_invalid` |
| 12 | `rendering.backend` 存在且为字符串 `"gpu"` | `theme_rendering_backend_missing` / `theme_route_mismatch` |
| 13 | `rendering.backend` 与索引路线一致 | `theme_route_mismatch` |
| 14 | `rendering.material` 与索引材质一致 | `theme_material_mismatch` |
| 15 | `rendering` 段通过渲染配置校验 | `theme_rendering_invalid` |
| 16 | 文件可读 | `theme_read_failed` |

全部通过时错误码为 `ok`。

颜色检查（`theme_color_invalid`）只在主程序侧参与，命令行与市场校验器共用的共享编译配置不执行该检查，其余规则一致。

### 9.2 错误码表

| 错误码 | 含义 |
| --- | --- |
| `ok` | 校验通过。 |
| `theme_empty` | 文件为空。 |
| `theme_too_large` | 超过 256 KiB 上限。 |
| `theme_size_mismatch` | 索引声明大小与实际字节数不符。 |
| `theme_utf8_invalid` | 不是合法 UTF-8。 |
| `theme_json_invalid` | JSON 语法非法。 |
| `theme_root_not_object` | 根节点不是对象。 |
| `theme_remote_reference` | 含远程引用。 |
| `theme_color_invalid` | 颜色取值非法。 |
| `theme_route_invalid` | 索引路线非法（仅支持 `gpu`）。 |
| `theme_material_invalid` | 索引材质非法（仅支持 `liquid_glass` / `cyber_punk`）。 |
| `theme_rendering_required` | 主题缺少 `rendering` 对象。 |
| `theme_rendering_invalid` | `rendering` 段非法或未通过渲染配置校验。 |
| `theme_rendering_backend_missing` | 缺少 `rendering.backend`。 |
| `theme_route_mismatch` | 主题声明路线与索引不一致。 |
| `theme_material_mismatch` | 主题声明材质与索引不一致。 |
| `theme_read_failed` | 文件读取失败。 |

### 9.3 命令行校验工具

命令行只提供一条命令：

```
theme-validate --path=<file> [--route=gpu] [--material=liquid_glass|cyber_punk] [--declared-size=<bytes>]
```

- `--path` 必填；`--route` 默认 `gpu`；`--material` 默认 `liquid_glass`；`--declared-size` 可选。
- 标准输出恰好一个 JSON 对象，字段为：`ok`、`command`、`path`、`route`、`material`、`error_code`、`message`。
- 标准错误输出一行人类可读摘要。

| 退出码 | 含义 |
| --- | --- |
| `0` | 校验通过。 |
| `1` | 校验失败。 |
| `2` | 环境不具备（文件不存在或不可读）。 |
| `64` | 参数错误。 |
| `70` | 未处理异常。 |

---

## 10. 已知限制

以下是当前客观存在的限制：

1. **顶层 `version` 尚未形成校验与迁移合同。** 该字段被记录并透出到诊断信息，但不参与任何校验，也没有按版本迁移的机制；不同主题文件里的取值可以不同，加载器一律按同一套字段语义解释。
2. **`font.scale` 不参与字号计算。** 字号只由 `font` 段内的四个字号字段与用户缩放倍率决定；文件中出现 `font.scale` 时按未知扩展键保留。
3. **`layout.width` 与 `layout.layoutScale` 不生效。** 面板宽度由设置项 `PanelWidth` 决定，布局缩放系数由运行时写入。
4. **主题目录唯一且位于程序目录。** 内置主题、用户主题与市场主题平铺在同一目录；自动更新不刷新该目录下的文件，需要新版内置资源时须全新安装。
5. **运行时颜色解析失败回退为透明。** 运行时路径不因单个颜色非法而中断；需要诊断颜色问题时必须使用校验接口。
6. **数值参数存在两级口径。** 渲染配置校验对越界值报错并使 GPU 主题落不可用占位，而运行时归一化对越界值执行夹取；两者对同一字段的处理结果不同。主题作者应保证数值始终落在取值域内。
