using System.Text.Json;
using System.Text.Json.Serialization;

namespace LiteMonitor.Rendering.Configuration;

public sealed class ThemeRenderingConfig
{
    public const int CurrentVersion = 1;
    public const string GpuBackend = "gpu";
    public const string LiquidGlassMaterial = "liquid_glass";
    public const string CyberPunkMaterial = "cyber_punk";
    public const string StandardGlassStyle = "standard";
    public const string FloatingToolbarGlassStyle = "floatingtoolbar";
    public const string DefaultVisualPreset = "default";
    public const string NebulaAuroraVisualPreset = "nebulaAurora";
    public const string NixieBrassVisualPreset = "nixieBrass";
    public const string CrtPhosphorVisualPreset = "crtPhosphor";

    [JsonPropertyName("version")]
    public int Version { get; set; } = CurrentVersion;

    [JsonPropertyName("backend")]
    public string Backend { get; set; } = GpuBackend;

    /// <summary>
    /// 精细化着色器家族（liquid_glass / cyber_hud / vapor_synth / nixie_brass / crt_terminal / frosted_minimal）。
    /// 缺省时由旧字段 <see cref="Material"/> 与 <c>parameters.visualPreset</c> 自动映射。
    /// </summary>
    [JsonPropertyName("family")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Family { get; set; }

    [JsonPropertyName("material")]
    public string Material { get; set; } = LiquidGlassMaterial;

    [JsonPropertyName("parameters")]
    public Dictionary<string, JsonElement> Parameters { get; set; } = new(StringComparer.Ordinal);

    [JsonPropertyName("motion")]
    public Dictionary<string, JsonElement> Motion { get; set; } = new(StringComparer.Ordinal);

    [JsonExtensionData]
    public Dictionary<string, JsonElement> ExtensionData { get; set; } = new(StringComparer.Ordinal);

    /// <summary>
    /// 是否请求 GPU 后端。trim 口径与 <see cref="Validate"/>、
    /// <see cref="ThemeKindClassifier"/> 一致。
    /// </summary>
    public bool IsGpuRequested =>
        string.Equals(Backend?.Trim(), GpuBackend, StringComparison.OrdinalIgnoreCase);

    /// <summary>解析当前配置对应的着色器家族。</summary>
    public ShaderFamily ResolveFamily() =>
        ThemeSchemaRegistry.TryResolveFamily(this, out ShaderFamily family)
            ? family
            : ShaderFamily.LiquidGlass;

    /// <summary>解析当前配置期望的背景源模式。</summary>
    public BackdropSourceMode ResolveBackdropMode() =>
        ThemeSchemaRegistry.ResolveBackdropMode(this, ResolveFamily());

    /// <summary>返回向后兼容的二元材质标识（liquid_glass / cyber_punk）。</summary>
    public string EffectiveLegacyMaterial() =>
        ThemeSchemaRegistry.ToLegacyMaterialId(ResolveFamily());

    public IReadOnlyList<string> Validate() => Validate(out _);

    /// <summary>
    /// 基于 <see cref="ThemeSchemaRegistry"/> 校验整份渲染配置。未知扩展字段无损保留。
    /// </summary>
    public IReadOnlyList<string> Validate(out IReadOnlyList<string> diagnostics)
    {
        List<string> errors = [];

        if (Version != CurrentVersion)
        {
            errors.Add($"rendering.version must be {CurrentVersion}.");
        }

        string backend = Backend?.Trim().ToLowerInvariant() ?? string.Empty;
        if (backend != GpuBackend)
        {
            errors.Add("rendering.backend must be gpu.");
        }

        bool hasExplicitFamily = !string.IsNullOrWhiteSpace(Family);
        bool familyResolved = ThemeSchemaRegistry.TryResolveFamily(this, out ShaderFamily family);
        if (hasExplicitFamily && !ThemeSchemaRegistry.TryParseFamily(Family, out _))
        {
            errors.Add(
                "rendering.family must be one of: liquid_glass, cyber_hud, vapor_synth, nixie_brass, crt_terminal, frosted_minimal.");
        }

        string material = Material?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!hasExplicitFamily)
        {
            if (material is not LiquidGlassMaterial and not CyberPunkMaterial &&
                !ThemeSchemaRegistry.TryParseFamily(material, out _))
            {
                errors.Add("rendering.material must be liquid_glass, cyber_punk, or a valid shader family.");
            }
        }
        else if (!string.IsNullOrWhiteSpace(material) &&
                 material is not LiquidGlassMaterial and not CyberPunkMaterial &&
                 !ThemeSchemaRegistry.TryParseFamily(material, out _))
        {
            errors.Add("rendering.material must be liquid_glass, cyber_punk, or a valid shader family.");
        }

        bool hasBackdropMode = HasString(Parameters, "backdropMode");
        bool hasLiveFlag = HasBoolean(Parameters, "liveBackground");
        if (!hasExplicitFamily &&
            material == LiquidGlassMaterial &&
            !hasLiveFlag &&
            !hasBackdropMode)
        {
            errors.Add("liquid_glass requires parameters.liveBackground.");
        }

        bool requestsLive =
            (hasLiveFlag && GetBoolean(Parameters, "liveBackground")) ||
            string.Equals(GetString(Parameters, "backdropMode"), "live", StringComparison.OrdinalIgnoreCase);

        if (familyResolved &&
            family is ShaderFamily.CyberHud or ShaderFamily.VaporSynth or ShaderFamily.NixieBrass or ShaderFamily.CrtTerminal &&
            requestsLive)
        {
            errors.Add($"{ThemeSchemaRegistry.ToFamilyId(family)} / cyber_punk must not request desktop capture.");
        }

        ValidateVisualPreset(backend, material, hasExplicitFamily, errors);
        ThemeSchemaRegistry.ValidateParameters(Parameters, Motion, errors);

        diagnostics = Array.Empty<string>();
        return errors;
    }

    private static bool HasBoolean(Dictionary<string, JsonElement>? values, string key) =>
        values is not null &&
        values.TryGetValue(key, out JsonElement value) &&
        value.ValueKind is JsonValueKind.True or JsonValueKind.False;

    private static bool HasString(Dictionary<string, JsonElement>? values, string key) =>
        values is not null &&
        values.TryGetValue(key, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString());

    private void ValidateVisualPreset(
        string backend,
        string material,
        bool hasExplicitFamily,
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

        if (hasExplicitFamily || preset == "default")
        {
            return;
        }

        string expectedMaterial = preset switch
        {
            "nebulaaurora" => LiquidGlassMaterial,
            "nixiebrass" or "crtphosphor" => CyberPunkMaterial,
            _ => material
        };
        if (backend != GpuBackend || material != expectedMaterial)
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
}
