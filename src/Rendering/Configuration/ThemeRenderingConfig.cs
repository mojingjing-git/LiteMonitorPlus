using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteMonitor.Rendering.Configuration;

public sealed class ThemeRenderingConfig
{
    public const int CurrentVersion = 1;
    public const string GpuBackend = "gpu";
    public const string LegacyBackend = "legacy";
    public const string LiquidGlassMaterial = "liquid_glass";
    public const string CyberPunkMaterial = "cyber_punk";
    public const string LegacyMaterial = "legacy";
    public const string StandardGlassStyle = "standard";
    public const string FloatingToolbarGlassStyle = "floatingtoolbar";
    public const string DefaultVisualPreset = "default";
    public const string NebulaAuroraVisualPreset = "nebulaAurora";
    public const string NixieBrassVisualPreset = "nixieBrass";
    public const string CrtPhosphorVisualPreset = "crtPhosphor";

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("backend")]
    public string Backend { get; set; } = LegacyBackend;

    [JsonPropertyName("material")]
    public string Material { get; set; } = LegacyMaterial;

    [JsonPropertyName("parameters")]
    public Dictionary<string, JsonElement> Parameters { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("motion")]
    public Dictionary<string, JsonElement> Motion { get; set; } = new(StringComparer.Ordinal);

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 是否请求 GPU 后端。trim 口径与 <see cref="Validate"/>、
    /// <see cref="ThemeKindClassifier"/> 一致，避免 " gpu " 这类值在三处判定分叉。
    /// </summary>
    public bool IsGpuRequested =>
        string.Equals(Backend?.Trim(), GpuBackend, StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<string> Validate() => Validate(out _);

    /// <summary>
    /// 校验主题，并额外返回**非致命**诊断（当前恒为空集合，保留参数以兼容调用方）。
    /// </summary>
    /// <param name="diagnostics">非致命诊断，不参与"整份主题是否可用"的判定。</param>
    public IReadOnlyList<string> Validate(out IReadOnlyList<string> diagnostics)
    {
        List<string> errors = [];

        if (Version != CurrentVersion)
        {
            errors.Add($"rendering.version must be {CurrentVersion}.");
        }

        string backend = Backend?.Trim().ToLowerInvariant() ?? string.Empty;
        string material = Material?.Trim().ToLowerInvariant() ?? string.Empty;
        if (backend is not GpuBackend and not LegacyBackend)
        {
            errors.Add("rendering.backend must be gpu or legacy.");
        }

        if (material is not LiquidGlassMaterial and not CyberPunkMaterial and not LegacyMaterial)
        {
            errors.Add("rendering.material is not supported.");
        }

        if (backend == LegacyBackend && material != LegacyMaterial)
        {
            errors.Add("rendering.backend=legacy requires rendering.material=legacy.");
        }

        if (backend == GpuBackend && material == LegacyMaterial)
        {
            errors.Add("rendering.backend=gpu requires a GPU material.");
        }

        if (material == LiquidGlassMaterial && !HasBoolean(Parameters, "liveBackground"))
        {
            errors.Add("liquid_glass requires parameters.liveBackground.");
        }

        if (material == CyberPunkMaterial && HasBoolean(Parameters, "liveBackground") &&
            GetBoolean(Parameters, "liveBackground"))
        {
            errors.Add("cyber_punk must not request desktop capture.");
        }

        ValidateVisualPreset(backend, material, errors);

        ValidateNumber(Parameters, "cornerRadius", 0, 64, errors);
        ValidateNumber(Parameters, "thickness", 0, 8, errors);
        ValidateNumber(Parameters, "refraction", 0, 8, errors);
        ValidateNumber(Parameters, "blurRadius", 0, 32, errors);
        ValidateNumber(Parameters, "primaryCut", 0, 64, errors);
        ValidateNumber(Parameters, "secondaryCut", 0, 32, errors);
        ValidateNumber(Parameters, "glow", 0, 100, errors);
        ValidateNumber(Parameters, "outlineWidth", 0, 8, errors);
        ValidateNumber(Parameters, "ambientRatio", 0, 1, errors);
        ValidateNumber(Parameters, "panelOpacity", 0, 1, errors);
        ValidateNumber(Parameters, "clearCenterRatio", 0, 1, errors);
        ValidateNumber(Parameters, "surfaceOpacity", 0, 1, errors);
        ValidateNumber(Parameters, "highlight", 0, 1, errors);
        ValidateNumber(Parameters, "counterHighlight", 0, 1, errors);
        ValidateNumber(Parameters, "shadow", 0, 1, errors);
        ValidateNumber(Parameters, "shadowRadius", 0, 64, errors);
        ValidateNumber(Parameters, "fogStrength", 0, 1, errors);
        ValidateNumber(Parameters, "tintStrength", 0, 1, errors);
        ValidateEnumString(
            Parameters,
            "barShape",
            ["round", "square", "chamfer"],
            errors);
        ValidateNumber(Parameters, "barHighlight", 0, 1, errors);
        ValidateInteger(
            Parameters,
            "rendering.parameters",
            "barSegments",
            0,
            64,
            errors);
        ValidateNumber(Parameters, "barSegmentGap", 0, 4, errors);
        ValidateNumber(Parameters, "barGlow", 0, 100, errors);
        ValidateNumber(Parameters, "barHeightScale", 0.75, 1.35, errors);
        ValidateEnumString(
            Parameters,
            "glassStyle",
            [StandardGlassStyle, FloatingToolbarGlassStyle],
            errors);
        ValidateInteger(Motion, "targetFps", 1, 240, errors);
        ValidateInteger(Motion, "stateTransitionMs", 0, 5000, errors);
        ValidateInteger(Motion, "scannerPeriodMs", 0, 60000, errors);

        if (Motion is not null &&
            Motion.ContainsKey("motionEnabled") &&
            !HasBoolean(Motion, "motionEnabled"))
        {
            errors.Add("rendering.motion.motionEnabled must be a boolean.");
        }

        diagnostics = Array.Empty<string>();
        return errors;
    }

    private static bool HasBoolean(Dictionary<string, JsonElement>? values, string key) =>
        values is not null &&
        values.TryGetValue(key, out JsonElement value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private void ValidateVisualPreset(
        string backend,
        string material,
        List<string> errors)
    {
        if (Parameters is null ||
            !Parameters.TryGetValue("visualPreset", out JsonElement value))
        {
            return;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            errors.Add("rendering.parameters.visualPreset must be a string.");
            return;
        }

        string preset = value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
        if (preset is not (
                "default" or
                "nebulaaurora" or
                "nixiebrass" or
                "crtphosphor"))
        {
            errors.Add("rendering.parameters.visualPreset is not supported.");
            return;
        }

        string expectedMaterial = preset switch
        {
            "nebulaaurora" => LiquidGlassMaterial,
            "nixiebrass" or "crtphosphor" => CyberPunkMaterial,
            _ => material
        };
        // "default" 语义等同缺省（仅清掉命名预设），对 backend/material 不设约束：
        // legacy 或非 GPU 材质主题显式写 default 不应整份判无效。
        if (preset != "default" &&
            (backend != GpuBackend || material != expectedMaterial))
        {
            errors.Add(
                $"rendering.parameters.visualPreset={preset} requires " +
                $"backend=gpu and material={expectedMaterial}.");
        }

        if (preset == "nebulaaurora")
        {
            if (HasBoolean(Parameters, "liveBackground") &&
                GetBoolean(Parameters, "liveBackground"))
            {
                errors.Add(
                    "rendering.parameters.visualPreset=nebulaaurora requires liveBackground=false.");
            }

            if (string.Equals(
                GetString(Parameters, "glassStyle"),
                FloatingToolbarGlassStyle,
                StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(
                    "rendering.parameters.visualPreset=nebulaaurora does not support floatingToolbar.");
            }
        }
    }

    private static bool GetBoolean(Dictionary<string, JsonElement>? values, string key) =>
        values is not null &&
        values.TryGetValue(key, out JsonElement value) &&
        value.ValueKind == JsonValueKind.True;

    private static string GetString(Dictionary<string, JsonElement>? values, string key) =>
        values is not null &&
        values.TryGetValue(key, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
            : string.Empty;

    private static void ValidateNumber(
        Dictionary<string, JsonElement>? values,
        string key,
        double minimum,
        double maximum,
        List<string> errors)
    {
        if (values is null || !values.TryGetValue(key, out JsonElement value))
        {
            return;
        }

        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetDouble(out double number) ||
            !double.IsFinite(number) ||
            number < minimum ||
            number > maximum)
        {
            errors.Add($"rendering.parameters.{key} must be a finite number in [{minimum}, {maximum}].");
        }
    }

    private static void ValidateInteger(
        Dictionary<string, JsonElement>? values,
        string key,
        int minimum,
        int maximum,
        List<string> errors) =>
        ValidateInteger(
            values,
            "rendering.motion",
            key,
            minimum,
            maximum,
            errors);

    private static void ValidateInteger(
        Dictionary<string, JsonElement>? values,
        string path,
        string key,
        int minimum,
        int maximum,
        List<string> errors)
    {
        if (values is null || !values.TryGetValue(key, out JsonElement value))
        {
            return;
        }

        if (value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int number) ||
            number < minimum ||
            number > maximum)
        {
            errors.Add($"{path}.{key} must be an integer in [{minimum}, {maximum}].");
        }
    }

    private static void ValidateEnumString(
        Dictionary<string, JsonElement>? values,
        string key,
        IReadOnlyCollection<string> supported,
        List<string> errors)
    {
        if (values is null || !values.TryGetValue(key, out JsonElement value))
        {
            return;
        }

        string normalized =
            value.ValueKind == JsonValueKind.String
                ? value.GetString()?.Trim().ToLowerInvariant() ?? string.Empty
                : string.Empty;
        if (!supported.Contains(normalized, StringComparer.Ordinal))
        {
            errors.Add(
                $"rendering.parameters.{key} must be one of: {string.Join(", ", supported)}.");
        }
    }
}
