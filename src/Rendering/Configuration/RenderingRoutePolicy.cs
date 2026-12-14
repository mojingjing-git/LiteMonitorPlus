using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Configuration;

public enum RenderingRoute
{
    /// <summary>GPU 渲染不可用（安全模式、配置缺失/非法或硬件初始化失败）：面板显示轻量中性占位。</summary>
    GpuUnavailable = 0,
    GpuFixedInput = 1,
    GpuLiveBackground = 2
}

/// <summary>主面板 GPU 渲染路线判定输入。</summary>
public sealed record RenderingRouteRequest(
    ThemeRenderingConfig? Configuration,
    bool LiveBackgroundEnabled,
    bool WdaCapturePolicyAccepted,
    bool SafeMode,
    bool WindowIsLayered = false);

public sealed record RenderingRouteDecision(
    RenderingRoute Route,
    RenderBackendKind EffectiveBackend,
    MaterialKind EffectiveMaterial,
    bool CaptureRequested,
    string? FallbackCode,
    IReadOnlyList<string> Errors)
{
    /// <summary>当前生效的着色器家族。</summary>
    public ShaderFamily EffectiveFamily { get; init; } = ShaderFamily.LiquidGlass;

    /// <summary>当前生效的背景源模式（wallpaper 无需 WDA；live 在未授权时优雅降级为 wallpaper）。</summary>
    public BackdropSourceMode EffectiveBackdropMode { get; init; } = BackdropSourceMode.None;

    /// <summary>
    /// 是否要求启动 GPU 呈现（仅 <see cref="RenderingRoute.GpuFixedInput"/> 与 <see cref="RenderingRoute.GpuLiveBackground"/>）。
    /// </summary>
    public bool GpuPresentationRequested =>
        Route is RenderingRoute.GpuFixedInput or RenderingRoute.GpuLiveBackground;
}

public static class RenderingRoutePolicy
{
    public static RenderingRouteDecision Decide(RenderingRouteRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        ThemeRenderingConfig? configuration = request.Configuration;
        if (configuration is null)
        {
            return GpuUnavailable("rendering_configuration_absent", MaterialKind.None, ShaderFamily.LiquidGlass, []);
        }

        IReadOnlyList<string> errors = configuration.Validate();
        if (errors.Count > 0)
        {
            return GpuUnavailable("rendering_configuration_invalid", MaterialKind.None, ShaderFamily.LiquidGlass, errors);
        }

        if (!ThemeSchemaRegistry.TryResolveFamily(configuration, out ShaderFamily family))
        {
            return GpuUnavailable("rendering_configuration_invalid", MaterialKind.None, ShaderFamily.LiquidGlass, errors);
        }

        MaterialKind materialKind = ThemeSchemaRegistry.ToLegacyMaterialId(family) == ThemeRenderingConfig.LiquidGlassMaterial
            ? MaterialKind.LiquidGlass
            : MaterialKind.CyberPunk;

        if (request.SafeMode)
        {
            return GpuUnavailable("safe_mode", materialKind, family, errors);
        }

        BackdropSourceMode requestedBackdrop = ThemeSchemaRegistry.ResolveBackdropMode(configuration, family);

        // 非透传家族或显式指定纯色/程序化背景的主题永不触发桌面捕获。
        if (family is ShaderFamily.CyberHud or ShaderFamily.VaporSynth or ShaderFamily.NixieBrass or ShaderFamily.CrtTerminal ||
            UsesFixedNamedVisualPreset(configuration) ||
            requestedBackdrop == BackdropSourceMode.None ||
            (requestedBackdrop == BackdropSourceMode.Procedural && HasExplicitBackdropMode(configuration)))
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                materialKind,
                CaptureRequested: false,
                FallbackCode: null,
                errors)
            {
                EffectiveFamily = family,
                EffectiveBackdropMode = requestedBackdrop
            };
        }

        // FrostedMinimal 若仅要求 wallpaper，不强制升级到 live。
        if (family == ShaderFamily.FrostedMinimal && requestedBackdrop == BackdropSourceMode.Wallpaper)
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                materialKind,
                CaptureRequested: false,
                FallbackCode: null,
                errors)
            {
                EffectiveFamily = family,
                EffectiveBackdropMode = BackdropSourceMode.Wallpaper
            };
        }

        // LiquidGlass：
        // - 主题显式声明 backdropMode="live"（如内置统一 LiquidGlass_GPU）时直接请求实时桌面捕获，
        //   不再被全局开关静默降级为壁纸，仅需一次 WDA 隐私确认；
        // - 主题声明 backdropMode="wallpaper" 或遗留 liveBackground 字段时，默认走零 WDA 壁纸光学透镜；
        //   当用户在设置中显式开启「实时桌面背景」（LiveBackgroundEnabled）时统一升级为实时捕获。
        bool explicitLiveTheme =
            HasExplicitBackdropMode(configuration) &&
            requestedBackdrop == BackdropSourceMode.Live;

        if (!explicitLiveTheme && !request.LiveBackgroundEnabled)
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                materialKind,
                CaptureRequested: false,
                FallbackCode: null,
                errors)
            {
                EffectiveFamily = family,
                EffectiveBackdropMode = requestedBackdrop == BackdropSourceMode.Procedural
                    ? BackdropSourceMode.Procedural
                    : BackdropSourceMode.Wallpaper
            };
        }

        if (!request.WdaCapturePolicyAccepted)
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                materialKind,
                CaptureRequested: false,
                FallbackCode: "wda_capture_policy_not_accepted",
                errors)
            {
                EffectiveFamily = family,
                EffectiveBackdropMode = BackdropSourceMode.Wallpaper
            };
        }

        if (request.WindowIsLayered)
        {
            errors = errors.Append("diagnostic_window_is_layered").ToList();
        }

        return new RenderingRouteDecision(
            RenderingRoute.GpuLiveBackground,
            RenderBackendKind.Gpu,
            materialKind,
            CaptureRequested: true,
            FallbackCode: null,
            errors)
        {
            EffectiveFamily = family,
            EffectiveBackdropMode = BackdropSourceMode.Live
        };
    }

    private static bool HasExplicitBackdropMode(ThemeRenderingConfig configuration) =>
        configuration.Parameters is { } parameters &&
        parameters.TryGetValue("backdropMode", out System.Text.Json.JsonElement value) &&
        value.ValueKind == System.Text.Json.JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());

    private static bool UsesFixedNamedVisualPreset(
        ThemeRenderingConfig configuration)
    {
        if (configuration.Parameters is not { } parameters ||
            !parameters.TryGetValue(
                "visualPreset",
                out System.Text.Json.JsonElement value) ||
            value.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            return false;
        }

        string? preset = value.GetString()?.Trim();
        return string.Equals(
                   preset,
                   ThemeRenderingConfig.NebulaAuroraVisualPreset,
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   preset,
                   ThemeRenderingConfig.NixieBrassVisualPreset,
                   StringComparison.OrdinalIgnoreCase) ||
               string.Equals(
                   preset,
                   ThemeRenderingConfig.CrtPhosphorVisualPreset,
                   StringComparison.OrdinalIgnoreCase);
    }

    private static RenderingRouteDecision GpuUnavailable(
        string reasonCode,
        MaterialKind material,
        ShaderFamily family,
        IReadOnlyList<string> errors) =>
        new(
            RenderingRoute.GpuUnavailable,
            RenderBackendKind.None,
            material,
            CaptureRequested: false,
            reasonCode,
            errors)
        {
            EffectiveFamily = family,
            EffectiveBackdropMode = BackdropSourceMode.None
        };
}
