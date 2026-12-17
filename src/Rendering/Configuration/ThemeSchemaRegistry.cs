using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LiteMonitor.Rendering.Configuration;

/// <summary>
/// GPU 主题渲染家族（每个家族绑定独立的模块化像素着色器，并共享开放参数体系）。
/// 数值与 HLSL 着色器族 ID 严格一致。
/// </summary>
public enum ShaderFamily
{
    LiquidGlass = 0,
    CyberHud = 1,
    VaporSynth = 2,
    NixieBrass = 3,
    CrtTerminal = 4,
    FrostedMinimal = 5
}

/// <summary>
/// GPU 场景背景源模式。
/// </summary>
public enum BackdropSourceMode
{
    None = 0,
    Procedural = 1,
    Wallpaper = 2,
    Live = 3
}

public enum ThemeParameterValueKind
{
    Number = 0,
    Integer = 1,
    Boolean = 2,
    Enum = 3
}

public enum ThemeParameterTier
{
    Basic = 0,
    Advanced = 1
}

public enum ThemeParameterSection
{
    Parameters = 0,
    Motion = 1
}

public sealed record ShaderFamilySpec(
    ShaderFamily Family,
    string Id,
    string LegacyMaterial,
    string? LegacyVisualPreset,
    BackdropSourceMode DefaultBackdropMode,
    bool DefaultUsesBlur,
    bool DefaultUsesBloom,
    bool DefaultHasContinuousMotion,
    string LabelZh,
    string LabelEn,
    string Description);

public sealed record ThemeParameterSpec(
    string Key,
    ThemeParameterSection Section,
    ThemeParameterValueKind ValueKind,
    string Category,
    ThemeParameterTier Tier,
    double? Min,
    double? Max,
    IReadOnlyList<string>? EnumValues,
    object DefaultValue,
    IReadOnlyDictionary<ShaderFamily, object>? FamilyDefaults,
    IReadOnlyList<ShaderFamily>? ApplicableFamilies,
    string LabelZh,
    string LabelEn,
    string Description)
{
    public bool AppliesTo(ShaderFamily family) =>
        ApplicableFamilies is null ||
        ApplicableFamilies.Count == 0 ||
        ApplicableFamilies.Contains(family);

    public object GetDefaultFor(ShaderFamily family) =>
        FamilyDefaults is not null && FamilyDefaults.TryGetValue(family, out object? value)
            ? value
            : DefaultValue;
}

/// <summary>
/// 全仓统一的 GPU 主题参数与着色器家族元数据注册表（零 UI 依赖，与 LiteMonitor.Cli 源码共享）。
/// 同时作为校验器、运行时解析、主题工作台与 CLI Schema 导出的单一真源。
/// </summary>
public static class ThemeSchemaRegistry
{
    public const int SchemaVersion = 2;
    public const string SchemaId = "litemonitor.gpu-theme-schema/2";
    public const int MinSupportedThemeVersion = 1;
    public const int MaxSupportedThemeVersion = 5;
    public const int CurrentThemeVersion = 5;

    public static bool IsSupportedThemeVersion(int version) =>
        version is >= MinSupportedThemeVersion and <= MaxSupportedThemeVersion;

    public static readonly IReadOnlyList<ShaderFamilySpec> Families =
    [
        new(
            ShaderFamily.LiquidGlass,
            "liquid_glass",
            ThemeRenderingConfig.LiquidGlassMaterial,
            null,
            BackdropSourceMode.Wallpaper,
            DefaultUsesBlur: true,
            DefaultUsesBloom: false,
            DefaultHasContinuousMotion: false,
            "液态玻璃",
            "Liquid Glass",
            "Apple iOS 26 / macOS 26 级光学液态玻璃：四角梯度归一化 Squircle 几何、3D 凸面弯月面 Snell 折射、色散、Dual Kawase 模糊、光学鲜活度、双叶高光与背景亮度自适应。"),
        new(
            ShaderFamily.CyberHud,
            "cyber_hud",
            ThemeRenderingConfig.CyberPunkMaterial,
            null,
            BackdropSourceMode.None,
            DefaultUsesBlur: false,
            DefaultUsesBloom: true,
            DefaultHasContinuousMotion: true,
            "赛博机甲 HUD",
            "Cyber HUD",
            "精密倒角机甲护板：各向异性拉丝金属微质感、战术角标、告警驱动能量脉冲、选择性 HDR 霓虹辉光。"),
        new(
            ShaderFamily.VaporSynth,
            "vapor_synth",
            ThemeRenderingConfig.CyberPunkMaterial,
            null,
            BackdropSourceMode.None,
            DefaultUsesBlur: false,
            DefaultUsesBloom: true,
            DefaultHasContinuousMotion: true,
            "蒸汽波合成器",
            "Vaporwave Synth",
            "80 年代落日地平线渐变、透视激光网格、镀铬高光倒角与双色 HDR 辉光。"),
        new(
            ShaderFamily.NixieBrass,
            "nixie_brass",
            ThemeRenderingConfig.CyberPunkMaterial,
            ThemeRenderingConfig.NixieBrassVisualPreset,
            BackdropSourceMode.None,
            DefaultUsesBlur: false,
            DefaultUsesBloom: true,
            DefaultHasContinuousMotion: false,
            "黄铜辉光管",
            "Nixie Brass",
            "精密拉丝黄铜机壳、四角铆钉、弧面玻璃管镜面反射高光、炽热灯丝辉光与六角阳极网后处理。"),
        new(
            ShaderFamily.CrtTerminal,
            "crt_terminal",
            ThemeRenderingConfig.CyberPunkMaterial,
            ThemeRenderingConfig.CrtPhosphorVisualPreset,
            BackdropSourceMode.None,
            DefaultUsesBlur: false,
            DefaultUsesBloom: true,
            DefaultHasContinuousMotion: false,
            "复古 CRT 荧光屏",
            "CRT Terminal",
            "深色弧面 CRT 外壳与全帧后处理：扫描线、RGB 孔栅微结构、荧光粉漫射辉光与屏幕玻璃反光直接融合前景文字。"),
        new(
            ShaderFamily.FrostedMinimal,
            "frosted_minimal",
            ThemeRenderingConfig.LiquidGlassMaterial,
            null,
            BackdropSourceMode.None,
            DefaultUsesBlur: false,
            DefaultUsesBloom: false,
            DefaultHasContinuousMotion: false,
            "极致性能极简",
            "Frosted Minimal",
            "极低开销瑞士极简卡片：1px 精致高光描边、Premultiplied 柔阴影、可选轻量磨砂，脏驱动静止 GPU 占用趋近 0%。")
    ];

    private static readonly ShaderFamily[] GlassFamilies =
        [ShaderFamily.LiquidGlass, ShaderFamily.FrostedMinimal];

    private static readonly ShaderFamily[] ChamferFamilies =
        [ShaderFamily.CyberHud, ShaderFamily.VaporSynth, ShaderFamily.NixieBrass];

    private static readonly ShaderFamily[] BloomFamilies =
        [ShaderFamily.CyberHud, ShaderFamily.VaporSynth, ShaderFamily.NixieBrass, ShaderFamily.CrtTerminal, ShaderFamily.LiquidGlass, ShaderFamily.FrostedMinimal];

    public static readonly IReadOnlyList<ThemeParameterSpec> Parameters =
    [
        // === Backdrop & Surface ===
        new(
            "backdropMode",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "backdrop",
            ThemeParameterTier.Basic,
            null,
            null,
            ["none", "procedural", "wallpaper", "live"],
            "wallpaper",
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = "wallpaper",
                [ShaderFamily.CyberHud] = "none",
                [ShaderFamily.VaporSynth] = "none",
                [ShaderFamily.NixieBrass] = "none",
                [ShaderFamily.CrtTerminal] = "none",
                [ShaderFamily.FrostedMinimal] = "none"
            },
            null,
            "背景来源",
            "Backdrop Mode",
            "背景获取方式：wallpaper（零 WDA 多屏壁纸光学透镜）、live（实时 DXGI 桌面穿透）、procedural（程序化极光流体）、none（纯表面无背景 Pass）。"),
        new(
            "liveBackground",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Boolean,
            "backdrop",
            ThemeParameterTier.Advanced,
            null,
            null,
            null,
            false,
            null,
            null,
            "兼容实时桌面捕获开关",
            "Legacy Live Background",
            "向后兼容开关；未显式提供 backdropMode 时生效。"),
        new(
            "glassStyle",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "surface",
            ThemeParameterTier.Basic,
            null,
            null,
            [ThemeRenderingConfig.StandardGlassStyle, ThemeRenderingConfig.FloatingToolbarGlassStyle],
            ThemeRenderingConfig.StandardGlassStyle,
            null,
            [ShaderFamily.LiquidGlass],
            "玻璃形态",
            "Glass Form",
            "standard（标准主面板）或 floatingToolbar（胶囊工具栏）。"),
        new(
            "glassLayout",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "surface",
            ThemeParameterTier.Basic,
            null,
            null,
            ["panel", "floating"],
            "panel",
            null,
            [ShaderFamily.LiquidGlass],
            "玻璃布局",
            "Glass Layout",
            "panel（整块玻璃面板承载全部分组卡片）或 floating（外层面板透明，每组卡片各自是一块独立悬浮的液态玻璃，卡片间隙露出真实背景）。"),
        new(
            "textVibrancy",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.0,
            null,
            [ShaderFamily.LiquidGlass],
            "文字鲜活度",
            "Text Vibrancy",
            "中性色前景文字与轨道按玻璃下方背景色做加亮混色（plus-lighter）的强度，使文字随背景染色；0 为纯色文字。"),
        new(
            "surfaceMargin",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Advanced,
            0,
            32,
            null,
            14.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 16.0,
                [ShaderFamily.CyberHud] = 10.0,
                [ShaderFamily.VaporSynth] = 12.0,
                [ShaderFamily.NixieBrass] = 8.0,
                [ShaderFamily.CrtTerminal] = 10.0,
                [ShaderFamily.FrostedMinimal] = 14.0
            },
            null,
            "外阴影/辉光边距",
            "Surface Bleed Margin",
            "DirectComposition 透明窗体围绕可见面板预留的外阴影/外辉光物理留白（DIPs）。"),
        new(
            "cornerRadius",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Basic,
            0,
            64,
            null,
            24.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 26.0,
                [ShaderFamily.CyberHud] = 0.0,
                [ShaderFamily.VaporSynth] = 10.0,
                [ShaderFamily.NixieBrass] = 6.0,
                [ShaderFamily.CrtTerminal] = 14.0,
                [ShaderFamily.FrostedMinimal] = 18.0
            },
            null,
            "面板圆角半径",
            "Corner Radius",
            "外框圆角半径（DIPs，不再截断至 14px）。"),
        new(
            "cardRadius",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Basic,
            0,
            32,
            null,
            14.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 16.0,
                [ShaderFamily.CyberHud] = 6.0,
                [ShaderFamily.VaporSynth] = 10.0,
                [ShaderFamily.NixieBrass] = 8.0,
                [ShaderFamily.CrtTerminal] = 6.0,
                [ShaderFamily.FrostedMinimal] = 12.0
            },
            null,
            "卡片圆角半径",
            "Card Radius",
            "内部监控分组卡片的圆角半径（DIPs）。"),
        new(
            "squircleExponent",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Advanced,
            2.0,
            6.0,
            null,
            4.6,
            null,
            GlassFamilies,
            "超椭圆曲率指数",
            "Squircle Exponent",
            "四角连续超椭圆指数：2.0 为标准圆角，4.6–5.0 贴近 Apple 连续曲率 Squircle。"),
        new(
            "primaryCut",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Basic,
            0,
            64,
            null,
            14.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.CyberHud] = 14.0,
                [ShaderFamily.VaporSynth] = 10.0,
                [ShaderFamily.NixieBrass] = 8.0
            },
            ChamferFamilies,
            "主切角长度",
            "Primary Chamfer Cut",
            "主外框 45 度切角边长（DIPs）。"),
        new(
            "secondaryCut",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Advanced,
            0,
            32,
            null,
            8.0,
            null,
            ChamferFamilies,
            "次切角长度",
            "Secondary Chamfer Cut",
            "内部卡片切角边长（DIPs）。"),
        new(
            "outlineWidth",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Basic,
            0,
            8,
            null,
            1.2,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 1.0,
                [ShaderFamily.CyberHud] = 1.4,
                [ShaderFamily.VaporSynth] = 1.4,
                [ShaderFamily.NixieBrass] = 1.6,
                [ShaderFamily.CrtTerminal] = 2.0,
                [ShaderFamily.FrostedMinimal] = 1.0
            },
            null,
            "描边宽度",
            "Outline Width",
            "外框与卡片高光/装甲描边像素宽度（DIPs）。"),
        new(
            "panelOpacity",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.94,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.22,
                [ShaderFamily.CyberHud] = 0.94,
                [ShaderFamily.VaporSynth] = 0.94,
                [ShaderFamily.NixieBrass] = 0.97,
                [ShaderFamily.CrtTerminal] = 0.98,
                [ShaderFamily.FrostedMinimal] = 0.92
            },
            null,
            "面板不透明度",
            "Panel Opacity",
            "背景底板或卡片材质的不透明度（0–1）。"),

        // === Liquid Glass & Frost Optics ===
        new(
            "thickness",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Basic,
            0,
            16,
            null,
            3.2,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 3.2,
                [ShaderFamily.FrostedMinimal] = 0.0
            },
            GlassFamilies,
            "玻璃厚度 / 弯月面宽",
            "Glass Thickness",
            "边缘 3D 凸面弯月面折射带厚度系数（DIPs 比例）。"),
        new(
            "ior",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            1.0,
            2.2,
            null,
            1.48,
            null,
            [ShaderFamily.LiquidGlass],
            "折射率 (IOR)",
            "Index of Refraction",
            "物理斯涅尔定律折射率（皇冠玻璃 ~1.48–1.52）。"),
        new(
            "refraction",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Basic,
            0,
            10,
            null,
            2.8,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 2.8,
                [ShaderFamily.FrostedMinimal] = 0.0
            },
            GlassFamilies,
            "折射强度",
            "Refraction Strength",
            "玻璃边缘透镜弯曲与光程深度强度。"),
        new(
            "dispersion",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            0,
            2.5,
            null,
            0.55,
            null,
            [ShaderFamily.LiquidGlass],
            "色散强度",
            "Chromatic Dispersion",
            "玻璃弯曲边缘的 R/G/B 波长色散分离强度，中心区保持零色边。"),
        new(
            "blurRadius",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Basic,
            0,
            32,
            null,
            12.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 12.0,
                [ShaderFamily.FrostedMinimal] = 0.0
            },
            GlassFamilies,
            "Dual Kawase 模糊半径",
            "Blur Radius",
            "背景模糊半径（DIPs）；≤0.5 时完全跳过模糊金字塔以节省 GPU。"),
        new(
            "fogStrength",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.38,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.38,
                [ShaderFamily.FrostedMinimal] = 0.0
            },
            GlassFamilies,
            "磨砂雾度",
            "Frost Strength",
            "清晰折射背景与奶油磨砂模糊层之间的混合权重。"),
        new(
            "clearCenterRatio",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.22,
            null,
            [ShaderFamily.LiquidGlass],
            "中心清透比例",
            "Clear Center Ratio",
            "玻璃内芯保持清透透镜感与磨砂漫射之间的比例。"),
        new(
            "vibrancy",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            0.5,
            2.0,
            null,
            1.30,
            null,
            GlassFamilies,
            "光学鲜活度",
            "Optical Vibrancy",
            "模拟 Apple UIVibrancyEffect 的透光背景线性饱和度增益。"),
        new(
            "surfaceOpacity",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.14,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.14,
                [ShaderFamily.FrostedMinimal] = 0.90
            },
            GlassFamilies,
            "表层着色透明度",
            "Surface Tint Opacity",
            "玻璃表层染色覆膜的不透明度。"),
        new(
            "tintStrength",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.16,
            null,
            GlassFamilies,
            "染色强度",
            "Tint Strength",
            "表层玻璃色相染色权重。"),
        new(
            "adaptiveContrast",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "optics",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.65,
            null,
            GlassFamilies,
            "背景亮度自适应护底",
            "Adaptive Contrast Scrim",
            "根据 1/8 级模糊背景亮度动态增强文本后方对比度护底，确保亮/暗壁纸均清晰可读。"),

        // === Lighting & Shadows ===
        new(
            "highlight",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "lighting",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.82,
            null,
            null,
            "主高光强度",
            "Primary Highlight",
            "左上 135° 主镜面高光边与 Fresnel 反射强度。"),
        new(
            "counterHighlight",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "lighting",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.55,
            null,
            null,
            "反向高光强度",
            "Counter Highlight",
            "右下角折射回弹反向高光强度。"),
        new(
            "causticStrength",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "lighting",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.42,
            null,
            [ShaderFamily.LiquidGlass],
            "内焦散边缘强度",
            "Inner Caustic Strength",
            "光线穿过玻璃边缘弯月面产生的细微内焦散亮带。"),
        new(
            "pointerLight",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "lighting",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.45,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.55,
                [ShaderFamily.CyberHud] = 0.35,
                [ShaderFamily.VaporSynth] = 0.35,
                [ShaderFamily.NixieBrass] = 0.25,
                [ShaderFamily.CrtTerminal] = 0.15,
                [ShaderFamily.FrostedMinimal] = 0.25
            },
            null,
            "光标微光追踪",
            "Pointer Specular Light",
            "鼠标悬停面板时边缘高光随光标轻柔偏移的响应强度（移出后自动衰减归零）。"),
        new(
            "shadow",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "lighting",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.42,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.38,
                [ShaderFamily.FrostedMinimal] = 0.36
            },
            null,
            "外部柔阴影强度",
            "Drop Shadow Strength",
            "DirectComposition 预乘 Alpha 外部悬浮柔阴影不透明度。"),
        new(
            "shadowRadius",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "lighting",
            ThemeParameterTier.Basic,
            0,
            40,
            null,
            16.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 18.0,
                [ShaderFamily.CyberHud] = 10.0,
                [ShaderFamily.VaporSynth] = 12.0,
                [ShaderFamily.NixieBrass] = 10.0,
                [ShaderFamily.CrtTerminal] = 12.0,
                [ShaderFamily.FrostedMinimal] = 14.0
            },
            null,
            "外阴影扩散半径",
            "Drop Shadow Radius",
            "外部柔阴影高斯扩散半径（DIPs）。"),

        // === Emissive Bloom & Family-Specific Effects ===
        new(
            "glow",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bloom",
            ThemeParameterTier.Basic,
            0,
            100,
            null,
            18.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.0,
                [ShaderFamily.CyberHud] = 24.0,
                [ShaderFamily.VaporSynth] = 32.0,
                [ShaderFamily.NixieBrass] = 28.0,
                [ShaderFamily.CrtTerminal] = 26.0,
                [ShaderFamily.FrostedMinimal] = 0.0
            },
            null,
            "霓虹/辉光强度",
            "Glow Intensity",
            "材质发光边缘与能量辉光强度（0–100）。"),
        new(
            "bloomIntensity",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bloom",
            ThemeParameterTier.Basic,
            0,
            2.0,
            null,
            0.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 0.0,
                [ShaderFamily.CyberHud] = 0.65,
                [ShaderFamily.VaporSynth] = 0.85,
                [ShaderFamily.NixieBrass] = 0.78,
                [ShaderFamily.CrtTerminal] = 0.72,
                [ShaderFamily.FrostedMinimal] = 0.0
            },
            BloomFamilies,
            "HDR Bloom 强度",
            "HDR Bloom Intensity",
            "Dual Kawase 自发光泛光叠加强度；≤0.01 时完全跳过 Bloom 金字塔节省 GPU。"),
        new(
            "bloomThreshold",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bloom",
            ThemeParameterTier.Advanced,
            0.1,
            1.5,
            null,
            0.45,
            null,
            BloomFamilies,
            "Bloom 亮度阈值",
            "Bloom Threshold",
            "进入 Bloom 金字塔的最小自发光亮度阈值。"),
        new(
            "bloomRadius",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bloom",
            ThemeParameterTier.Advanced,
            0,
            24,
            null,
            10.0,
            null,
            BloomFamilies,
            "Bloom 扩散半径",
            "Bloom Radius",
            "HDR 自发光泛光扩散步长（DIPs）。"),
        new(
            "ambientRatio",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "surface",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.14,
            null,
            null,
            "环境背光比例",
            "Ambient Ratio",
            "底板内部柔和环境发光比例。"),
        new(
            "metalBrush",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.42,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.CyberHud] = 0.38,
                [ShaderFamily.NixieBrass] = 0.65
            },
            [ShaderFamily.CyberHud, ShaderFamily.NixieBrass],
            "金属拉丝纹理",
            "Brushed Metal Grain",
            "各向异性金属拉丝表面微质感强度。"),
        new(
            "circuitIntensity",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.45,
            null,
            [ShaderFamily.CyberHud],
            "电路脉冲强度",
            "Circuit Pulse Intensity",
            "赛博护板边缘与扫描能量回路强度。"),
        new(
            "gridIntensity",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.55,
            null,
            [ShaderFamily.VaporSynth],
            "透视网格强度",
            "Synth Grid Intensity",
            "蒸汽波地平线透视激光网格亮度。"),
        new(
            "gridSpeed",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            3.0,
            null,
            0.65,
            null,
            [ShaderFamily.VaporSynth],
            "网格推进速度",
            "Synth Grid Speed",
            "蒸汽波透视网格沿地平线推进的速度。"),
        new(
            "tubeSpecular",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.62,
            null,
            [ShaderFamily.NixieBrass],
            "玻璃管反光强度",
            "Tube Glass Specular",
            "辉光管柱面玻璃罩高光反射强度。"),
        new(
            "cathodeMesh",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.35,
            null,
            [ShaderFamily.NixieBrass],
            "六角阳极网密度",
            "Cathode Hex Mesh",
            "辉光管前层细微六角金属阳极丝网叠加强度。"),
        new(
            "scanlineIntensity",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Basic,
            0,
            1,
            null,
            0.48,
            null,
            [ShaderFamily.CrtTerminal],
            "CRT 扫描线强度",
            "CRT Scanline Intensity",
            "后处理阶段叠加在全帧（含前景文字）上的电子束水平扫描线强度。"),
        new(
            "phosphorMask",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.32,
            null,
            [ShaderFamily.CrtTerminal],
            "荧光粉孔栅强度",
            "Phosphor Aperture Grille",
            "微米级 RGB 荫罩/孔栅色彩调制强度。"),
        new(
            "crtCurvature",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            0.25,
            null,
            0.055,
            null,
            [ShaderFamily.CrtTerminal],
            "CRT 球面曲率",
            "CRT Screen Curvature",
            "荧光屏微凸桶形畸变与弧面反光曲率。"),
        new(
            "vignetteStrength",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.42,
            null,
            [ShaderFamily.CrtTerminal, ShaderFamily.NixieBrass, ShaderFamily.VaporSynth],
            "四角暗角强度",
            "Vignette Strength",
            "屏幕或仪表盘边缘微暗角氛围。"),
        new(
            "flickerStrength",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "post",
            ThemeParameterTier.Advanced,
            0,
            0.3,
            null,
            0.03,
            null,
            [ShaderFamily.CrtTerminal, ShaderFamily.NixieBrass],
            "灯丝/磷光微颤",
            "Subtle Flicker",
            "极轻度模拟磷光刷新或灯丝微颤幅度（0 为完全静态零开销）。"),

        // === Bars & Sparklines ===
        new(
            "barShape",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "bars",
            ThemeParameterTier.Basic,
            null,
            null,
            ["round", "square", "chamfer"],
            "round",
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = "round",
                [ShaderFamily.CyberHud] = "chamfer",
                [ShaderFamily.VaporSynth] = "square",
                [ShaderFamily.NixieBrass] = "round",
                [ShaderFamily.CrtTerminal] = "square",
                [ShaderFamily.FrostedMinimal] = "round"
            },
            null,
            "进度条端点形状",
            "Bar Shape",
            "进度条几何：round（圆角胶囊）、square（直角）、chamfer（斜切机甲）。"),
        new(
            "barHighlight",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bars",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.25,
            null,
            null,
            "进度条顶部高光",
            "Bar Highlight",
            "进度条上沿玻璃/金属反光条强度。"),
        new(
            "barSegments",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Integer,
            "bars",
            ThemeParameterTier.Basic,
            0,
            64,
            null,
            0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.CyberHud] = 16,
                [ShaderFamily.CrtTerminal] = 18
            },
            null,
            "进度条分段格数",
            "Bar Segments",
            "0 为连续进度条，>0 为离散 LED/刻度分段格数。"),
        new(
            "barSegmentGap",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bars",
            ThemeParameterTier.Advanced,
            0,
            4,
            null,
            1.5,
            null,
            null,
            "进度条格间距",
            "Bar Segment Gap",
            "分段进度条每格之间的缝隙宽度（DIPs）。"),
        new(
            "barGlow",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bars",
            ThemeParameterTier.Basic,
            0,
            100,
            null,
            0.0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.CyberHud] = 36.0,
                [ShaderFamily.VaporSynth] = 45.0,
                [ShaderFamily.NixieBrass] = 42.0,
                [ShaderFamily.CrtTerminal] = 40.0
            },
            null,
            "进度条发光强度",
            "Bar Glow",
            "进度条填充写入 Emissive 自发光通道的强度（0–100）。"),
        new(
            "barHeightScale",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "bars",
            ThemeParameterTier.Advanced,
            0.75,
            1.35,
            null,
            1.0,
            null,
            null,
            "进度条高度缩放",
            "Bar Height Scale",
            "进度条厚度相对默认行高的缩放比例（0.75–1.35）。"),
        new(
            "sparklineEnabled",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Boolean,
            "sparkline",
            ThemeParameterTier.Basic,
            null,
            null,
            null,
            false,
            null,
            null,
            "启用迷你趋势图",
            "Enable Sparklines",
            "在支持历史采样的指标行上叠加实时短时趋势曲线（复用 ShortTermTrendBuffer）。"),
        new(
            "sparklineStyle",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "sparkline",
            ThemeParameterTier.Basic,
            null,
            null,
            ["area", "line", "bars"],
            "area",
            null,
            null,
            "趋势图样式",
            "Sparkline Style",
            "area（曲线 + 渐变填充）、line（纯净折线）或 bars（柱状频谱）。"),
        new(
            "sparklineHeight",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "sparkline",
            ThemeParameterTier.Advanced,
            8,
            28,
            null,
            14.0,
            null,
            null,
            "趋势图高度",
            "Sparkline Height",
            "迷你趋势图在指标行内的绘制高度（DIPs）。"),
        new(
            "sparklineGlow",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Number,
            "sparkline",
            ThemeParameterTier.Advanced,
            0,
            1,
            null,
            0.35,
            null,
            null,
            "趋势图发光强度",
            "Sparkline Glow",
            "趋势图主曲线送入 Emissive 发光通道的强度。"),
        new(
            "headerPlacement",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "surface",
            ThemeParameterTier.Basic,
            null,
            null,
            ["outside", "inside"],
            "outside",
            null,
            null,
            "分组标题位置",
            "Header Placement",
            "outside（卡片上方外置标题，自动预留高度无重叠）或 inside（卡片顶部内置标题栏与分割线）。"),

        // === Legacy Visual Preset (Read-Compatible) ===
        new(
            "visualPreset",
            ThemeParameterSection.Parameters,
            ThemeParameterValueKind.Enum,
            "surface",
            ThemeParameterTier.Advanced,
            null,
            null,
            ["default", "nebulaaurora", "nixiebrass", "crtphosphor"],
            "default",
            null,
            null,
            "兼容旧视觉预设",
            "Legacy Visual Preset",
            "向后兼容字段，用于将旧版命名预设自动映射到对应着色器家族。"),

        // === Motion ===
        new(
            "motionEnabled",
            ThemeParameterSection.Motion,
            ThemeParameterValueKind.Boolean,
            "motion",
            ThemeParameterTier.Basic,
            null,
            null,
            null,
            true,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.FrostedMinimal] = false
            },
            null,
            "启用动态效果",
            "Motion Enabled",
            "关闭后所有持续动画停转并交由脏驱动休眠，极致省电。"),
        new(
            "targetFps",
            ThemeParameterSection.Motion,
            ThemeParameterValueKind.Integer,
            "motion",
            ThemeParameterTier.Basic,
            1,
            240,
            null,
            30,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.LiquidGlass] = 60,
                [ShaderFamily.FrostedMinimal] = 30
            },
            null,
            "目标帧率 (FPS)",
            "Target FPS",
            "活跃重绘/动效期间的目标上限帧率（静态闲置时由脏驱动休眠跳过提交）。"),
        new(
            "stateTransitionMs",
            ThemeParameterSection.Motion,
            ThemeParameterValueKind.Integer,
            "motion",
            ThemeParameterTier.Advanced,
            0,
            5000,
            null,
            180,
            null,
            null,
            "状态过渡时长 (ms)",
            "State Transition (ms)",
            "指标状态与交互高亮过渡时间（毫秒）。"),
        new(
            "scannerPeriodMs",
            ThemeParameterSection.Motion,
            ThemeParameterValueKind.Integer,
            "motion",
            ThemeParameterTier.Advanced,
            0,
            60000,
            null,
            0,
            new Dictionary<ShaderFamily, object>
            {
                [ShaderFamily.CyberHud] = 2800,
                [ShaderFamily.VaporSynth] = 3600
            },
            null,
            "扫描光效周期 (ms)",
            "Scanner Period (ms)",
            "赛博/蒸汽波周期性扫描脉冲时长（0 为关闭周期扫描）。")
    ];

    private static readonly Dictionary<ShaderFamily, ShaderFamilySpec> FamilyMap =
        Families.ToDictionary(spec => spec.Family);

    private static readonly Dictionary<string, ShaderFamilySpec> FamilyById =
        Families.ToDictionary(spec => spec.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, ThemeParameterSpec> ParameterByKey =
        Parameters.ToDictionary(spec => spec.Key, StringComparer.Ordinal);

    public static ShaderFamilySpec GetFamilySpec(ShaderFamily family) => FamilyMap[family];

    public static bool TryGetParameter(string key, out ThemeParameterSpec? spec) =>
        ParameterByKey.TryGetValue(key, out spec);

    public static IReadOnlyList<ThemeParameterSpec> GetParametersForFamily(ShaderFamily family) =>
        Parameters.Where(p => p.AppliesTo(family)).ToArray();

    public static bool TryParseFamily(string? text, out ShaderFamily family)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            string normalized = text.Trim().ToLowerInvariant();
            if (FamilyById.TryGetValue(normalized, out ShaderFamilySpec? spec))
            {
                family = spec.Family;
                return true;
            }

            // 兼容旧版 material 名作为别名
            if (normalized == ThemeRenderingConfig.CyberPunkMaterial)
            {
                family = ShaderFamily.CyberHud;
                return true;
            }
        }

        family = ShaderFamily.LiquidGlass;
        return false;
    }

    public static string ToFamilyId(ShaderFamily family) => FamilyMap[family].Id;

    public static bool TryParseBackdropMode(string? text, out BackdropSourceMode mode)
    {
        switch (text?.Trim().ToLowerInvariant())
        {
            case "none":
                mode = BackdropSourceMode.None;
                return true;
            case "procedural":
                mode = BackdropSourceMode.Procedural;
                return true;
            case "wallpaper":
                mode = BackdropSourceMode.Wallpaper;
                return true;
            case "live":
                mode = BackdropSourceMode.Live;
                return true;
            default:
                mode = BackdropSourceMode.None;
                return false;
        }
    }

    public static string ToBackdropModeId(BackdropSourceMode mode) => mode switch
    {
        BackdropSourceMode.None => "none",
        BackdropSourceMode.Procedural => "procedural",
        BackdropSourceMode.Wallpaper => "wallpaper",
        BackdropSourceMode.Live => "live",
        _ => "none"
    };

    /// <summary>
    /// 从主题渲染配置解析最终生效的着色器家族（兼容新字段 family 与旧字段 material + visualPreset）。
    /// </summary>
    public static bool TryResolveFamily(ThemeRenderingConfig? config, out ShaderFamily family)
    {
        family = ShaderFamily.LiquidGlass;
        if (config is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.Family))
        {
            return TryParseFamily(config.Family, out family);
        }

        string material = config.Material?.Trim().ToLowerInvariant() ?? string.Empty;
        string preset = ReadString(config.Parameters, "visualPreset");
        if (material == ThemeRenderingConfig.LiquidGlassMaterial)
        {
            family = ShaderFamily.LiquidGlass;
            return true;
        }

        if (material == ThemeRenderingConfig.CyberPunkMaterial)
        {
            family = preset switch
            {
                "nixiebrass" => ShaderFamily.NixieBrass,
                "crtphosphor" => ShaderFamily.CrtTerminal,
                _ => ShaderFamily.CyberHud
            };
            return true;
        }

        return TryParseFamily(material, out family);
    }

    /// <summary>
    /// 解析主题期望的背景源模式（显式 backdropMode 优先，否则按旧 liveBackground/visualPreset 与家族默认值推导）。
    /// </summary>
    public static BackdropSourceMode ResolveBackdropMode(
        ThemeRenderingConfig? config,
        ShaderFamily family)
    {
        if (config?.Parameters is { } parameters)
        {
            string explicitMode = ReadString(parameters, "backdropMode");
            if (TryParseBackdropMode(explicitMode, out BackdropSourceMode parsed))
            {
                return parsed;
            }

            if (parameters.TryGetValue("liveBackground", out JsonElement liveElem) &&
                liveElem.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (liveElem.GetBoolean())
                {
                    return BackdropSourceMode.Live;
                }

                string preset = ReadString(parameters, "visualPreset");
                if (preset == "nebulaaurora")
                {
                    return BackdropSourceMode.Procedural;
                }

                return family == ShaderFamily.LiquidGlass
                    ? BackdropSourceMode.Procedural
                    : BackdropSourceMode.None;
            }
        }

        return FamilyMap[family].DefaultBackdropMode;
    }

    /// <summary>
    /// 将新着色器家族映射为兼容旧接口的二元 MaterialKind（LiquidGlass / CyberPunk）。
    /// </summary>
    public static string ToLegacyMaterialId(ShaderFamily family) =>
        FamilyMap[family].LegacyMaterial;

    /// <summary>
    /// 校验参数字典与动效字典中的所有已注册键；未知扩展键原样放行。
    /// </summary>
    public static void ValidateParameters(
        Dictionary<string, JsonElement>? parameters,
        Dictionary<string, JsonElement>? motion,
        List<string> errors)
    {
        foreach (ThemeParameterSpec spec in Parameters)
        {
            Dictionary<string, JsonElement>? bag =
                spec.Section == ThemeParameterSection.Parameters ? parameters : motion;
            if (bag is null || !bag.TryGetValue(spec.Key, out JsonElement value))
            {
                continue;
            }

            string prefix = spec.Section == ThemeParameterSection.Parameters
                ? "rendering.parameters"
                : "rendering.motion";

            switch (spec.ValueKind)
            {
                case ThemeParameterValueKind.Number:
                {
                    double min = spec.Min ?? double.NegativeInfinity;
                    double max = spec.Max ?? double.PositiveInfinity;
                    if (value.ValueKind != JsonValueKind.Number ||
                        !value.TryGetDouble(out double number) ||
                        !double.IsFinite(number) ||
                        number < min ||
                        number > max)
                    {
                        errors.Add(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"{prefix}.{spec.Key} must be a finite number in [{min}, {max}]."));
                    }
                    break;
                }
                case ThemeParameterValueKind.Integer:
                {
                    int min = (int)(spec.Min ?? int.MinValue);
                    int max = (int)(spec.Max ?? int.MaxValue);
                    if (value.ValueKind != JsonValueKind.Number ||
                        !value.TryGetInt32(out int number) ||
                        number < min ||
                        number > max)
                    {
                        errors.Add(
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"{prefix}.{spec.Key} must be an integer in [{min}, {max}]."));
                    }
                    break;
                }
                case ThemeParameterValueKind.Boolean:
                {
                    if (value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
                    {
                        errors.Add($"{prefix}.{spec.Key} must be a boolean.");
                    }
                    break;
                }
                case ThemeParameterValueKind.Enum:
                {
                    string normalized = value.ValueKind == JsonValueKind.String
                        ? value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                        : string.Empty;
                    IReadOnlyList<string> choices = spec.EnumValues ?? Array.Empty<string>();
                    if (!choices.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                    {
                        errors.Add(
                            $"{prefix}.{spec.Key} must be one of: {string.Join(", ", choices)}.");
                    }
                    break;
                }
            }
        }
    }

    /// <summary>
    /// 导出供 AI 智能体与外部工具消费的自描述 JSON Schema 文档。
    /// </summary>
    public static JsonObject BuildSchemaDocument(ShaderFamily? filterFamily = null)
    {
        JsonArray familiesArray = [];
        foreach (ShaderFamilySpec spec in Families)
        {
            if (filterFamily.HasValue && spec.Family != filterFamily.Value)
            {
                continue;
            }

            familiesArray.Add(new JsonObject
            {
                ["id"] = spec.Id,
                ["legacyMaterial"] = spec.LegacyMaterial,
                ["labelZh"] = spec.LabelZh,
                ["labelEn"] = spec.LabelEn,
                ["defaultBackdropMode"] = ToBackdropModeId(spec.DefaultBackdropMode),
                ["defaultUsesBlur"] = spec.DefaultUsesBlur,
                ["defaultUsesBloom"] = spec.DefaultUsesBloom,
                ["defaultHasContinuousMotion"] = spec.DefaultHasContinuousMotion,
                ["description"] = spec.Description
            });
        }

        JsonArray paramsArray = [];
        foreach (ThemeParameterSpec param in Parameters)
        {
            if (filterFamily.HasValue && !param.AppliesTo(filterFamily.Value))
            {
                continue;
            }

            JsonObject node = new()
            {
                ["key"] = param.Key,
                ["section"] = param.Section == ThemeParameterSection.Parameters ? "parameters" : "motion",
                ["type"] = param.ValueKind.ToString().ToLowerInvariant(),
                ["category"] = param.Category,
                ["tier"] = param.Tier == ThemeParameterTier.Basic ? "basic" : "advanced",
                ["labelZh"] = param.LabelZh,
                ["labelEn"] = param.LabelEn,
                ["description"] = param.Description,
                ["default"] = ToJsonNode(filterFamily.HasValue ? param.GetDefaultFor(filterFamily.Value) : param.DefaultValue)
            };

            if (param.Min.HasValue) node["min"] = param.Min.Value;
            if (param.Max.HasValue) node["max"] = param.Max.Value;
            if (param.EnumValues is { Count: > 0 })
            {
                JsonArray choices = [];
                foreach (string c in param.EnumValues) choices.Add(c);
                node["enum"] = choices;
            }

            if (param.ApplicableFamilies is { Count: > 0 })
            {
                JsonArray applies = [];
                foreach (ShaderFamily fam in param.ApplicableFamilies) applies.Add(ToFamilyId(fam));
                node["families"] = applies;
            }

            paramsArray.Add(node);
        }

        JsonArray colorRoles =
        [
            "background", "groupBackground", "border", "shadow",
            "textTitle", "textGroup", "textPrimary", "textSecondary",
            "barBackground", "barLow", "barMid", "barHigh",
            "valueSafe", "valueWarn", "valueCrit"
        ];

        JsonArray layoutFields =
        [
            "width", "rowHeight", "padding", "cornerRadius", "groupRadius",
            "groupPadding", "groupSpacing", "groupBottom", "itemGap",
            "groupTitleOffset", "barStyle"
        ];

        return new JsonObject
        {
            ["schemaId"] = SchemaId,
            ["schemaVersion"] = SchemaVersion,
            ["renderingVersion"] = ThemeRenderingConfig.CurrentVersion,
            ["backend"] = ThemeRenderingConfig.GpuBackend,
            ["families"] = familiesArray,
            ["parameters"] = paramsArray,
            ["colorRoles"] = colorRoles,
            ["layoutFields"] = layoutFields
        };
    }

    /// <summary>
    /// 为指定着色器家族生成一份干净、开箱即用、无死字段的标准主题 JSON 骨架。
    /// </summary>
    public static JsonObject BuildScaffoldTheme(
        ShaderFamily family,
        string name,
        BackdropSourceMode? backdropOverride = null)
    {
        ShaderFamilySpec spec = GetFamilySpec(family);
        BackdropSourceMode backdrop = backdropOverride ?? spec.DefaultBackdropMode;

        (string bg, string grp, string border, string primary, string secondary, string barBg, string barLow, string barMid, string barHigh) = family switch
        {
            ShaderFamily.LiquidGlass => ("#101928", "#1E2D45", "#D8F2FF", "#F4F9FF", "#B8D0E4", "#24354D", "#4EE4C4", "#FFBF5E", "#FF5E6C"),
            ShaderFamily.CyberHud => ("#0A1116", "#111C24", "#2D6A7E", "#E6FAFF", "#7FA4B4", "#172631", "#3CE6F5", "#FFA834", "#FF3D52"),
            ShaderFamily.VaporSynth => ("#180A29", "#24103C", "#FF4FD8", "#FFF0FA", "#B98FE0", "#2F164D", "#39F5FF", "#FF8C42", "#FF3CA6"),
            ShaderFamily.NixieBrass => ("#17110B", "#22180F", "#A67C46", "#FFE8C8", "#BA9970", "#2C1F14", "#FF9A3C", "#FF6B1A", "#FF3B1F"),
            ShaderFamily.CrtTerminal => ("#060D08", "#0A170E", "#1F5E34", "#9CFFB8", "#4DA66A", "#0E2415", "#42FF7A", "#D9FF4D", "#FF5C4D"),
            _ => ("#16191F", "#1F242D", "#363E4D", "#F2F5FA", "#9AA5B8", "#2B3240", "#58A6FF", "#F5A623", "#F25C66")
        };

        JsonObject paramObj = new()
        {
            ["backdropMode"] = ToBackdropModeId(backdrop),
            ["headerPlacement"] = "inside",
            ["cornerRadius"] = ToJsonNode(GetDefaultDouble(family, "cornerRadius")),
            ["cardRadius"] = ToJsonNode(GetDefaultDouble(family, "cardRadius")),
            ["outlineWidth"] = ToJsonNode(GetDefaultDouble(family, "outlineWidth")),
            ["panelOpacity"] = ToJsonNode(GetDefaultDouble(family, "panelOpacity")),
            ["highlight"] = ToJsonNode(GetDefaultDouble(family, "highlight")),
            ["shadow"] = ToJsonNode(GetDefaultDouble(family, "shadow")),
            ["shadowRadius"] = ToJsonNode(GetDefaultDouble(family, "shadowRadius")),
            ["surfaceMargin"] = ToJsonNode(GetDefaultDouble(family, "surfaceMargin")),
            ["barShape"] = GetDefaultString(family, "barShape"),
            ["barGlow"] = ToJsonNode(GetDefaultDouble(family, "barGlow")),
            ["sparklineEnabled"] = false
        };

        if (family == ShaderFamily.LiquidGlass)
        {
            paramObj["squircleExponent"] = 4.6;
            paramObj["thickness"] = 3.2;
            paramObj["ior"] = 1.48;
            paramObj["refraction"] = 2.8;
            paramObj["dispersion"] = 0.55;
            paramObj["blurRadius"] = 12.0;
            paramObj["fogStrength"] = 0.38;
            paramObj["clearCenterRatio"] = 0.22;
            paramObj["vibrancy"] = 1.30;
            paramObj["surfaceOpacity"] = 0.14;
            paramObj["tintStrength"] = 0.16;
            paramObj["adaptiveContrast"] = 0.65;
            paramObj["counterHighlight"] = 0.55;
            paramObj["causticStrength"] = 0.42;
            paramObj["pointerLight"] = 0.55;
        }
        else if (family == ShaderFamily.CyberHud)
        {
            paramObj["primaryCut"] = 14.0;
            paramObj["secondaryCut"] = 8.0;
            paramObj["glow"] = 24.0;
            paramObj["bloomIntensity"] = 0.65;
            paramObj["metalBrush"] = 0.38;
            paramObj["circuitIntensity"] = 0.45;
            paramObj["barSegments"] = 16;
            paramObj["barSegmentGap"] = 1.5;
        }
        else if (family == ShaderFamily.VaporSynth)
        {
            paramObj["primaryCut"] = 10.0;
            paramObj["secondaryCut"] = 6.0;
            paramObj["glow"] = 32.0;
            paramObj["bloomIntensity"] = 0.85;
            paramObj["gridIntensity"] = 0.55;
            paramObj["gridSpeed"] = 0.65;
            paramObj["vignetteStrength"] = 0.35;
        }
        else if (family == ShaderFamily.NixieBrass)
        {
            paramObj["primaryCut"] = 8.0;
            paramObj["secondaryCut"] = 5.0;
            paramObj["glow"] = 28.0;
            paramObj["bloomIntensity"] = 0.78;
            paramObj["metalBrush"] = 0.65;
            paramObj["tubeSpecular"] = 0.62;
            paramObj["cathodeMesh"] = 0.35;
            paramObj["vignetteStrength"] = 0.35;
            paramObj["flickerStrength"] = 0.02;
        }
        else if (family == ShaderFamily.CrtTerminal)
        {
            paramObj["glow"] = 26.0;
            paramObj["bloomIntensity"] = 0.72;
            paramObj["scanlineIntensity"] = 0.48;
            paramObj["phosphorMask"] = 0.32;
            paramObj["crtCurvature"] = 0.055;
            paramObj["vignetteStrength"] = 0.45;
            paramObj["flickerStrength"] = 0.02;
            paramObj["barSegments"] = 18;
            paramObj["barSegmentGap"] = 1.5;
        }
        else
        {
            paramObj["squircleExponent"] = 4.2;
            paramObj["blurRadius"] = 0.0;
            paramObj["bloomIntensity"] = 0.0;
            paramObj["pointerLight"] = 0.25;
        }

        JsonObject motionObj = new()
        {
            ["motionEnabled"] = spec.DefaultHasContinuousMotion,
            ["targetFps"] = (int)GetDefaultDouble(family, "targetFps"),
            ["stateTransitionMs"] = 180,
            ["scannerPeriodMs"] = (int)GetDefaultDouble(family, "scannerPeriodMs")
        };

        return new JsonObject
        {
            ["name"] = string.IsNullOrWhiteSpace(name) ? spec.LabelEn : name.Trim(),
            ["version"] = CurrentThemeVersion,
            ["author"] = "LiteMonitor++",
            ["font"] = new JsonObject
            {
                ["family"] = "Segoe UI Variable",
                ["valueFamily"] = family is ShaderFamily.CrtTerminal or ShaderFamily.NixieBrass or ShaderFamily.CyberHud
                    ? "Cascadia Mono"
                    : "Segoe UI Variable",
                ["title"] = 12,
                ["group"] = 9.5,
                ["item"] = 9.5,
                ["value"] = 10.5,
                ["bold"] = true
            },
            ["layout"] = new JsonObject
            {
                ["width"] = 264,
                ["rowHeight"] = 34,
                ["padding"] = 12,
                ["cornerRadius"] = (int)GetDefaultDouble(family, "cornerRadius"),
                ["groupRadius"] = (int)GetDefaultDouble(family, "cardRadius"),
                ["groupPadding"] = 10,
                ["groupSpacing"] = 12,
                ["groupBottom"] = 6,
                ["itemGap"] = 6,
                ["groupTitleOffset"] = 6,
                ["barStyle"] = family is ShaderFamily.CyberHud or ShaderFamily.VaporSynth ? 1 : 0
            },
            ["color"] = new JsonObject
            {
                ["background"] = bg,
                ["groupBackground"] = grp,
                ["border"] = border,
                ["shadow"] = "#000000",
                ["textTitle"] = primary,
                ["textGroup"] = secondary,
                ["textPrimary"] = primary,
                ["textSecondary"] = secondary,
                ["barBackground"] = barBg,
                ["barLow"] = barLow,
                ["barMid"] = barMid,
                ["barHigh"] = barHigh,
                ["valueSafe"] = barLow,
                ["valueWarn"] = barMid,
                ["valueCrit"] = barHigh
            },
            ["rendering"] = new JsonObject
            {
                ["version"] = ThemeRenderingConfig.CurrentVersion,
                ["backend"] = ThemeRenderingConfig.GpuBackend,
                ["family"] = spec.Id,
                ["material"] = spec.LegacyMaterial,
                ["parameters"] = paramObj,
                ["motion"] = motionObj
            }
        };
    }

    private static double GetDefaultDouble(ShaderFamily family, string key) =>
        ParameterByKey.TryGetValue(key, out ThemeParameterSpec? spec)
            ? Convert.ToDouble(spec.GetDefaultFor(family), CultureInfo.InvariantCulture)
            : 0.0;

    private static string GetDefaultString(ShaderFamily family, string key) =>
        ParameterByKey.TryGetValue(key, out ThemeParameterSpec? spec)
            ? Convert.ToString(spec.GetDefaultFor(family), CultureInfo.InvariantCulture) ?? string.Empty
            : string.Empty;

    private static string ReadString(Dictionary<string, JsonElement>? values, string key) =>
        values is not null &&
        values.TryGetValue(key, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
            : string.Empty;

    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        float f => JsonValue.Create(Math.Round(f, 4)),
        double d => JsonValue.Create(Math.Round(d, 4)),
        string s => JsonValue.Create(s),
        _ => JsonValue.Create(Convert.ToString(value, CultureInfo.InvariantCulture))
    };
}
