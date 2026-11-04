using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Configuration;

public enum RenderingRoute
{
    Legacy,
    GpuFixedInput,
    GpuLiveBackground,
    /// <summary>GPU 主题在本机不可用（设备创建失败/安全模式/特效开关关闭）：面板显示占位，不派生经典外观。</summary>
    GpuUnavailable
}

/// <summary>
/// 【T02 合同 §3.1 / 裁决 D9 配套】期望路由的输入。
/// <para><c>WindowIsLayered</c> 是**唯一**新增成员，且为**尾部可选参数、默认 false</c>：
/// 既有 <c>src/UI/UIController.cs:941-946</c> 的 4 处具名参数构造**无需改动即可编译**，
/// 且未显式传入时 <c>Decide</c> 的输出与改造前**逐位相同**（合同 §3.1"既有行为零变化"）。</para>
/// </summary>
public sealed record RenderingRouteRequest(
    ThemeRenderingConfig? Configuration,
    bool GpuEffectsEnabled,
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
    /// <summary>
    /// 是否要求 GPU 呈现（仅 GpuFixedInput/GpuLiveBackground）。
    /// <para>★ 路由三态语义：Classic（<see cref="RenderingRoute.Legacy"/>）/
    /// GPU 呈现（本属性为 true）/ GPU 主题不可用占位（<see cref="RenderingRoute.GpuUnavailable"/>）。
    /// "启动宿主 / 出帧 / 发布场景 / 自动重试"类判定必须用本属性；
    /// GpuUnavailable 与 Legacy 同属"非 GPU 呈现"，但前者面板显示占位而非经典渲染。</para>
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
            return Legacy("rendering_configuration_absent");
        }

        IReadOnlyList<string> errors = configuration.Validate();
        if (errors.Count > 0)
        {
            // GPU 主题配置非法 ⇒ 占位（不再派生经典外观）；经典主题非法 ⇒ 照旧 legacy + 诊断。
            return configuration.IsGpuRequested
                ? GpuUnavailable("rendering_configuration_invalid", MaterialKind.Legacy, errors)
                : new RenderingRouteDecision(
                    RenderingRoute.Legacy,
                    RenderBackendKind.LegacyGdiPlus,
                    MaterialKind.Legacy,
                    CaptureRequested: false,
                    FallbackCode: "rendering_configuration_invalid",
                    errors);
        }

        string backend = configuration.Backend.Trim().ToLowerInvariant();
        string material = configuration.Material.Trim().ToLowerInvariant();
        if (backend == ThemeRenderingConfig.LegacyBackend)
        {
            return Legacy(null);
        }

        // 走到这里必为 GPU 主题（Validate 保证 backend ∈ {gpu, legacy}）。
        // ★ 安全模式 / 用户关闭 GPU 特效 ⇒ GPU 主题"本机不可用"占位，
        //   不再派生经典外观；期望路由保留占位语义，用户选择不被改写。
        MaterialKind materialKind = material switch
        {
            ThemeRenderingConfig.LiquidGlassMaterial => MaterialKind.LiquidGlass,
            ThemeRenderingConfig.CyberPunkMaterial => MaterialKind.CyberPunk,
            _ => MaterialKind.Legacy
        };

        if (request.SafeMode)
        {
            return GpuUnavailable("safe_mode", materialKind, errors);
        }

        if (!request.GpuEffectsEnabled)
        {
            return GpuUnavailable("gpu_effects_opt_in_required", materialKind, errors);
        }

        if (materialKind == MaterialKind.CyberPunk ||
            UsesFixedNamedVisualPreset(configuration))
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                materialKind,
                CaptureRequested: false,
                FallbackCode: null,
                errors);
        }

        // The material declares live-background capability/default in the theme,
        // while the user setting is the independent opt-in. A packaged default
        // of false must not make the settings switch ineffective.
        bool liveBackground = request.LiveBackgroundEnabled;
        if (!liveBackground)
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                MaterialKind.LiquidGlass,
                CaptureRequested: false,
                FallbackCode: null,
                errors);
        }

        if (!request.WdaCapturePolicyAccepted)
        {
            return new RenderingRouteDecision(
                RenderingRoute.GpuFixedInput,
                RenderBackendKind.Gpu,
                MaterialKind.LiquidGlass,
                CaptureRequested: false,
                FallbackCode: "wda_capture_policy_not_accepted",
                errors);
        }

        // 【步0 实验 2026-10-24 / R3 §3.2】layered 判定降级为**仅诊断**。
        // 原硬闸（T02 合同 GPU-003："分层 ⇒ GpuFixedInput + wda_capture_policy_unsupported_on_layered_window"）
        // 的前提"WS_EX_LAYERED 与 WDA_EXCLUDEFROMCAPTURE 互斥"已被 legacy 路线在**同一块分层窗口**
        // （Opacity=0.85）上实测证伪（R3 §1.4：生效模式=Glass、已发布帧持续增长、亲和性 0x11）。
        // 本实验不再因分层改变 Route；分层事实以诊断条目记入 Errors，供状态行与排障读取。
        // 实测结论决定本改动去留（R3 §3.4 三分支：A 保留 / C 强制不透明 / B 另出计划）。
        if (request.WindowIsLayered)
        {
            errors = errors.Append("diagnostic_window_is_layered").ToList();
        }

        return new RenderingRouteDecision(
            RenderingRoute.GpuLiveBackground,
            RenderBackendKind.Gpu,
            MaterialKind.LiquidGlass,
            CaptureRequested: true,
            FallbackCode: null,
            errors);
    }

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

    private static RenderingRouteDecision Legacy(string? fallbackCode) =>
        new(
            RenderingRoute.Legacy,
            RenderBackendKind.LegacyGdiPlus,
            MaterialKind.Legacy,
            CaptureRequested: false,
            fallbackCode,
            []);

    /// <summary>GPU 主题在本机不可用（安全模式 / 特效开关关闭 / 配置非法）：面板显示占位。</summary>
    private static RenderingRouteDecision GpuUnavailable(
        string reasonCode,
        MaterialKind material,
        IReadOnlyList<string> errors) =>
        new(
            RenderingRoute.GpuUnavailable,
            RenderBackendKind.Gpu,
            material,
            CaptureRequested: false,
            reasonCode,
            errors);

    private static bool GetBoolean(
        IReadOnlyDictionary<string, System.Text.Json.JsonElement> values,
        string key) =>
        values.TryGetValue(key, out System.Text.Json.JsonElement value) &&
        value.ValueKind == System.Text.Json.JsonValueKind.True;
}
