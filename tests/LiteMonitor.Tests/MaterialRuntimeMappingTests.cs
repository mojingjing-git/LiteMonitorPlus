using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Collections.Immutable;
using System.Text.Json;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.src.Core;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class MaterialRuntimeMappingTests
{
    [Fact]
    public void LiquidGlassParametersReachFrameConstants()
    {
        ThemeRenderingConfig configuration = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["liveBackground"] = JsonSerializer.SerializeToElement(false),
                ["cornerRadius"] = JsonSerializer.SerializeToElement(31),
                ["thickness"] = JsonSerializer.SerializeToElement(2.2),
                ["refraction"] = JsonSerializer.SerializeToElement(3.3),
                ["blurRadius"] = JsonSerializer.SerializeToElement(7),
                ["clearCenterRatio"] = JsonSerializer.SerializeToElement(0.4),
                ["surfaceOpacity"] = JsonSerializer.SerializeToElement(0.2),
                ["highlight"] = JsonSerializer.SerializeToElement(0.6),
                ["counterHighlight"] = JsonSerializer.SerializeToElement(0.3),
                ["shadow"] = JsonSerializer.SerializeToElement(0.5)
            },
            Motion = new Dictionary<string, JsonElement>
            {
                ["targetFps"] = JsonSerializer.SerializeToElement(45),
                ["motionEnabled"] = JsonSerializer.SerializeToElement(false)
            }
        };
        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(
            configuration,
            MaterialKind.LiquidGlass);

        SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
            Scene(),
            MaterialKind.LiquidGlass,
            320,
            240,
            new Rectangle(0, 0, 320, 240),
            new Rectangle(0, 0, 320, 240),
            hasLiveBackground: false,
            animationSeconds: 8,
            settings);

        Assert.Equal(31, layout.Constants.Theme1.X);
        Assert.Equal(3.3f, layout.Constants.Theme1.Y);
        Assert.Equal(7, layout.Constants.Theme1.Z);
        Assert.Equal(2.2f, layout.Constants.Theme1.W);
        Assert.Equal(0.2f, layout.Constants.Theme0.W);
        Assert.Equal(0.4f, layout.Constants.Theme3.W);
        Assert.Equal(0.6f, layout.Constants.Theme4.X);
        Assert.Equal(0.3f, layout.Constants.Theme4.Y);
        Assert.Equal(0.5f, layout.Constants.Theme2.W);
        Assert.Equal(0, layout.Constants.Motion.X);
        Assert.Equal(45, layout.Constants.Motion.Y);
    }

    [Fact]
    public void CyberParametersReachFrameConstants()
    {
        ThemeRenderingConfig configuration = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.CyberPunkMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["liveBackground"] = JsonSerializer.SerializeToElement(false),
                ["primaryCut"] = JsonSerializer.SerializeToElement(21),
                ["secondaryCut"] = JsonSerializer.SerializeToElement(7),
                ["outlineWidth"] = JsonSerializer.SerializeToElement(2),
                ["glow"] = JsonSerializer.SerializeToElement(24),
                ["ambientRatio"] = JsonSerializer.SerializeToElement(0.3),
                ["panelOpacity"] = JsonSerializer.SerializeToElement(0.8)
            }
        };
        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(
            configuration,
            MaterialKind.CyberPunk);

        SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
            Scene(),
            MaterialKind.CyberPunk,
            320,
            240,
            new Rectangle(0, 0, 320, 240),
            new Rectangle(0, 0, 320, 240),
            hasLiveBackground: false,
            animationSeconds: 1,
            settings);

        Assert.Equal(21, layout.Constants.Theme1.X);
        Assert.Equal(7, layout.Constants.Theme1.Y);
        Assert.Equal(2, layout.Constants.Theme4.X);
        Assert.Equal(2, layout.Constants.Theme4.Y);
        Assert.Equal(0.8f, layout.Constants.Theme4.Z);
        Assert.Equal(0.3f, layout.Constants.Theme4.W);
    }

    [Fact]
    public void NamedVisualPresetsMapToDistinctConstantsAndThemeColors()
    {
        ThemeRenderingConfig configuration = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.CyberPunkMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["visualPreset"] = JsonSerializer.SerializeToElement("nixieBrass")
            }
        };
        var theme = new Theme
        {
            Font = new FontConfig
            {
                Family = "Bahnschrift",
                ValueFamily = "Cascadia Mono",
                Title = 12,
                Group = 11,
                Item = 10,
                Value = 18
            },
            Color = new ColorConfig
            {
                Background = "#120E0B",
                GroupBackground = "#1F1712",
                Border = "#8A6538",
                Shadow = "#00000055",
                TextPrimary = "#FFD6A0",
                TextSecondary = "#B88652",
                TextGroup = "#B88652",
                ValueSafe = "#FFD6A0",
                ValueWarn = "#FF7A1A",
                ValueCrit = "#FF2200",
                BarBackground = "#18120D",
                BarLow = "#FFA028",
                BarMid = "#FF5900",
                BarHigh = "#FF2200"
            }
        };

        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(
            configuration,
            MaterialKind.CyberPunk,
            theme);
        SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
            Scene(),
            MaterialKind.CyberPunk,
            320,
            240,
            new Rectangle(0, 0, 320, 240),
            new Rectangle(0, 0, 320, 240),
            hasLiveBackground: false,
            animationSeconds: 0,
            settings);

        Assert.Equal(GpuVisualPreset.NixieBrass, settings.VisualPreset);
        Assert.Equal((float)GpuVisualPreset.NixieBrass, layout.Constants.PresetStyle.X);
        Assert.Equal(0x12 / 255f, layout.Constants.PaletteBase.X, 3);
        Assert.Equal(0x1F / 255f, layout.Constants.PalettePanel.X, 3);
        Assert.Equal(0x8A / 255f, layout.Constants.PaletteBorder.X, 3);
        Assert.Equal(0xFF / 255f, layout.Constants.PaletteAccent.X, 3);
        Assert.True(settings.ForegroundTheme.UsesThemeTypography);
        Assert.Equal("Bahnschrift", settings.ForegroundTheme.UiFontFamily);
        Assert.Equal("Cascadia Mono", settings.ForegroundTheme.ValueFontFamily);
    }

    [Theory]
    [InlineData(
        ThemeRenderingConfig.LiquidGlassMaterial,
        MaterialKind.LiquidGlass,
        "nebulaAurora",
        GpuVisualPreset.NebulaAurora)]
    [InlineData(
        ThemeRenderingConfig.CyberPunkMaterial,
        MaterialKind.CyberPunk,
        "nixieBrass",
        GpuVisualPreset.NixieBrass)]
    [InlineData(
        ThemeRenderingConfig.CyberPunkMaterial,
        MaterialKind.CyberPunk,
        "crtPhosphor",
        GpuVisualPreset.CrtPhosphor)]
    public void EveryNamedPresetHasItsOwnStableShaderId(
        string materialName,
        MaterialKind material,
        string presetName,
        GpuVisualPreset expected)
    {
        ThemeRenderingConfig configuration = Configuration(materialName, presetName);
        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(
            configuration,
            material);
        SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
            Scene(),
            material,
            320,
            240,
            new Rectangle(0, 0, 320, 240),
            new Rectangle(0, 0, 320, 240),
            hasLiveBackground: false,
            animationSeconds: 0,
            settings);

        Assert.Equal(expected, settings.VisualPreset);
        Assert.Equal((float)expected, layout.Constants.PresetStyle.X);
    }

    [Fact]
    public void DefaultAndMissingPresetsKeepCompleteDefaultForeground()
    {
        var theme = new Theme
        {
            Font = new FontConfig { Family = "Custom UI", ValueFamily = "Custom Mono" },
            Color = new ColorConfig
            {
                TextPrimary = "#123456",
                TextSecondary = "#234567",
                ValueSafe = "#345678",
                ValueWarn = "#456789",
                ValueCrit = "#56789A",
                BarLow = "#6789AB",
                Border = "#789ABC",
                Shadow = "#89ABCD",
                BarBackground = "#9ABCDE",
                TextGroup = "#ABCDEF",
                BarMid = "#BCDEF0",
                BarHigh = "#CDEF01"
            }
        };
        ThemeRenderingConfig missing = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.CyberPunkMaterial
        };
        ThemeRenderingConfig explicitDefault = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.CyberPunkMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["visualPreset"] = JsonSerializer.SerializeToElement("default")
            }
        };

        // 无 theme 对象时仍保留材质默认前景；传入 theme 时所有着色器家族统一消费主题字体与调色板。
        ForegroundThemeStyle expectedDefault = ForegroundThemeStyle.Default(MaterialKind.CyberPunk);
        Assert.Equal(
            expectedDefault,
            MaterialRuntimeSettings.Create(missing, MaterialKind.CyberPunk).ForegroundTheme);

        ForegroundThemeStyle fromMissing = MaterialRuntimeSettings.Create(missing, MaterialKind.CyberPunk, theme).ForegroundTheme;
        ForegroundThemeStyle fromExplicit = MaterialRuntimeSettings.Create(explicitDefault, MaterialKind.CyberPunk, theme).ForegroundTheme;
        Assert.True(fromMissing.UsesThemeTypography);
        Assert.Equal("Custom UI", fromMissing.UiFontFamily);
        Assert.Equal("Custom Mono", fromMissing.ValueFontFamily);
        Assert.Equal(fromMissing, fromExplicit);
    }

    [Fact]
    public void VisualPresetParameterValidatesMaterialPairs()
    {
        ThemeRenderingConfig valid = Configuration(
            ThemeRenderingConfig.LiquidGlassMaterial,
            "nebulaAurora");
        Assert.Empty(valid.Validate());

        ThemeRenderingConfig wrongPair = Configuration(
            ThemeRenderingConfig.CyberPunkMaterial,
            "nebulaAurora");
        Assert.Contains(
            wrongPair.Validate(),
            error => error.Contains("visualPreset", StringComparison.OrdinalIgnoreCase));

        ThemeRenderingConfig unknown = Configuration(
            ThemeRenderingConfig.CyberPunkMaterial,
            "not-a-preset");
        Assert.Contains(
            unknown.Validate(),
            error => error.Contains("visualPreset", StringComparison.OrdinalIgnoreCase));

        ThemeRenderingConfig nonString = Configuration(
            ThemeRenderingConfig.CyberPunkMaterial,
            "nixieBrass");
        nonString.Parameters["visualPreset"] = JsonSerializer.SerializeToElement(1);
        Assert.Contains(
            nonString.Validate(),
            error => error.Contains("visualPreset", StringComparison.OrdinalIgnoreCase));

        ThemeRenderingConfig nebulaLive = Configuration(
            ThemeRenderingConfig.LiquidGlassMaterial,
            "nebulaAurora");
        nebulaLive.Parameters["liveBackground"] = JsonSerializer.SerializeToElement(true);
        Assert.Contains(
            nebulaLive.Validate(),
            error => error.Contains("liveBackground", StringComparison.OrdinalIgnoreCase));

        ThemeRenderingConfig nebulaToolbar = Configuration(
            ThemeRenderingConfig.LiquidGlassMaterial,
            "nebulaAurora");
        nebulaToolbar.Parameters["glassStyle"] =
            JsonSerializer.SerializeToElement("FloatingToolbar");
        Assert.Contains(
            nebulaToolbar.Validate(),
            error => error.Contains("floatingToolbar", StringComparison.OrdinalIgnoreCase));

        var legacy = new ThemeRenderingConfig
        {
            Backend = "legacy",
            Material = "legacy"
        };
        Assert.NotEmpty(legacy.Validate());
    }

    [Fact]
    public void MaterialFrameConstantsKeepFrozenOffsetsAndGrowOnlyByFiveVectors()
    {
        Assert.Equal(464, Unsafe.SizeOf<MaterialFrameConstants>());
        Assert.Equal(
            (nint)368,
            Marshal.OffsetOf<MaterialFrameConstants>(nameof(MaterialFrameConstants.State)));
        Assert.Equal(
            (nint)384,
            Marshal.OffsetOf<MaterialFrameConstants>(nameof(MaterialFrameConstants.PresetStyle)));
        Assert.Equal(
            (nint)400,
            Marshal.OffsetOf<MaterialFrameConstants>(nameof(MaterialFrameConstants.PaletteBase)));
        Assert.Equal(
            (nint)416,
            Marshal.OffsetOf<MaterialFrameConstants>(nameof(MaterialFrameConstants.PalettePanel)));
        Assert.Equal(
            (nint)432,
            Marshal.OffsetOf<MaterialFrameConstants>(nameof(MaterialFrameConstants.PaletteBorder)));
        Assert.Equal(
            (nint)448,
            Marshal.OffsetOf<MaterialFrameConstants>(nameof(MaterialFrameConstants.PaletteAccent)));
    }

    [Fact]
    public void SceneMaterialLayoutBuilderStablySelectsTopTwelveGroupsByOrder()
    {
        var builder = ImmutableArray.CreateBuilder<SceneGroup>(15);
        int[] orders = [20, 5, 1, 9, 5, 14, 2, 12, 3, 5, 8, 11, 0, 7, 13];
        for (int i = 0; i < orders.Length; i++)
        {
            builder.Add(new SceneGroup(
                StableId: $"g{i}",
                Title: $"Group {i}",
                Metrics: ImmutableArray<SceneMetric>.Empty,
                Bounds: new LogicalRect(i * 100, 10, 80, 40),
                Order: orders[i]));
        }

        var scene = new SceneSnapshot(
            RenderingContractVersion.Core,
            new RenderGenerations(1, 1, 1, 1, 1),
            800,
            600,
            96,
            builder.ToImmutable(),
            ImmutableArray<SceneNotice>.Empty);

        SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
            scene,
            MaterialKind.LiquidGlass,
            800,
            600,
            new Rectangle(0, 0, 800, 600),
            new Rectangle(0, 0, 800, 600),
            hasLiveBackground: false,
            animationSeconds: 0);

        Assert.Equal(12, layout.GroupCount);
        Assert.Equal(12f, layout.Constants.State.Y);

        // Expected stable indices by Order (ties at Order=5 keep original order: 1, 4, 9):
        // i=12(0), 2(1), 6(2), 8(3), 1(5), 4(5), 9(5), 13(7), 10(8), 3(9), 11(11), 7(12)
        float[] expectedPanelX =
        [
            12 * 100 + 1,
            2 * 100 + 1,
            6 * 100 + 1,
            8 * 100 + 1,
            1 * 100 + 1,
            4 * 100 + 1,
            9 * 100 + 1,
            13 * 100 + 1,
            10 * 100 + 1,
            3 * 100 + 1,
            11 * 100 + 1,
            7 * 100 + 1,
        ];
        Assert.Equal(expectedPanelX[0], layout.Constants.Panel0.X);
        Assert.Equal(expectedPanelX[1], layout.Constants.Panel1.X);
        Assert.Equal(expectedPanelX[2], layout.Constants.Panel2.X);
        Assert.Equal(expectedPanelX[3], layout.Constants.Panel3.X);
        Assert.Equal(expectedPanelX[4], layout.Constants.Panel4.X);
        Assert.Equal(expectedPanelX[5], layout.Constants.Panel5.X);
        Assert.Equal(expectedPanelX[6], layout.Constants.Panel6.X);
        Assert.Equal(expectedPanelX[7], layout.Constants.Panel7.X);
        Assert.Equal(expectedPanelX[8], layout.Constants.Panel8.X);
        Assert.Equal(expectedPanelX[9], layout.Constants.Panel9.X);
        Assert.Equal(expectedPanelX[10], layout.Constants.Panel10.X);
        Assert.Equal(expectedPanelX[11], layout.Constants.Panel11.X);
    }

    [Fact]
    public void FloatingGlassLayoutAndTextVibrancyParseForLiquidGlass()
    {
        ThemeRenderingConfig configuration = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "liquid_glass",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("wallpaper"),
                ["glassLayout"] = JsonSerializer.SerializeToElement("floating"),
                ["headerPlacement"] = JsonSerializer.SerializeToElement("outside"),
                ["textVibrancy"] = JsonSerializer.SerializeToElement(0.6)
            }
        };

        Assert.Empty(configuration.Validate());
        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(configuration, MaterialKind.LiquidGlass);

        Assert.Equal(GlassLayout.Floating, settings.GlassLayout);
        Assert.Equal(GroupHeaderPlacement.Inside, settings.HeaderPlacement);
        Assert.Equal(0.6f, settings.TextVibrancy, 3);
    }

    [Fact]
    public void GlassLayoutDefaultsToPanelAndRejectsUnknownValues()
    {
        ThemeRenderingConfig defaults = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "liquid_glass",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["backdropMode"] = JsonSerializer.SerializeToElement("wallpaper")
            }
        };
        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(defaults, MaterialKind.LiquidGlass);
        Assert.Equal(GlassLayout.Panel, settings.GlassLayout);
        Assert.Equal(0f, settings.TextVibrancy);

        defaults.Parameters["glassLayout"] = JsonSerializer.SerializeToElement("stacked");
        defaults.Parameters["textVibrancy"] = JsonSerializer.SerializeToElement(1.5);
        IReadOnlyList<string> errors = defaults.Validate();
        Assert.Contains(errors, error => error.Contains("glassLayout", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("textVibrancy", StringComparison.Ordinal));
    }

    [Fact]
    public void GlassLayoutIsIgnoredOutsideLiquidGlass()
    {
        ThemeRenderingConfig configuration = new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Family = "frosted_minimal",
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["glassLayout"] = JsonSerializer.SerializeToElement("floating"),
                ["textVibrancy"] = JsonSerializer.SerializeToElement(0.8)
            }
        };
        MaterialRuntimeSettings settings = MaterialRuntimeSettings.Create(configuration, MaterialKind.LiquidGlass);

        Assert.Equal(GlassLayout.Panel, settings.GlassLayout);
        Assert.Equal(0f, settings.TextVibrancy);
    }

    private static ThemeRenderingConfig Configuration(string material, string preset) =>
        new()
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = material,
            Parameters = new Dictionary<string, JsonElement>
            {
                ["liveBackground"] = JsonSerializer.SerializeToElement(false),
                ["visualPreset"] = JsonSerializer.SerializeToElement(preset)
            }
        };

    private static SceneSnapshot Scene() =>
        new(
            RenderingContractVersion.Core,
            new RenderGenerations(1, 1, 1, 1, 1),
            320,
            240,
            96,
            ImmutableArray<SceneGroup>.Empty,
            ImmutableArray<SceneNotice>.Empty);
}
