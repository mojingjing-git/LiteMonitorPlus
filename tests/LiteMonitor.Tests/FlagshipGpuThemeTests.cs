using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class FlagshipGpuThemeTests : IDisposable
{
    private readonly string _tempDir;

    public FlagshipGpuThemeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "LiteMonitor.Tests", "FlagshipGpuThemes", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        ThemeDocumentStore.SetThemeDirForTests(null);
        ThemeDocumentStore.ResetRecoveryDir();
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, true);
            }
        }
        catch { }
    }

    private static string ResolveThemesDirectory()
    {
        string direct = Path.Combine(AppContext.BaseDirectory, "resources", "themes");
        if (Directory.Exists(direct) && File.Exists(Path.Combine(direct, "CyberPunk_GPU.json")))
        {
            return direct;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            string candidate = Path.Combine(dir.FullName, "resources", "themes");
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "CyberPunk_GPU.json")))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("未能定位到 resources/themes 目录。");
    }

    private static Theme LoadThemeFromFile(string themeName)
    {
        string themesDir = ResolveThemesDirectory();
        string path = Path.Combine(themesDir, $"{themeName}.json");
        Assert.True(File.Exists(path), $"主题文件不存在: {path}");

        string json = File.ReadAllText(path);
        Theme? theme = JsonSerializer.Deserialize<Theme>(json, ThemeManager.CreateSerializerOptions());
        Assert.NotNull(theme);
        theme.BuildFonts();
        return theme;
    }

    private static void RunSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(
            thread.Join(TimeSpan.FromMinutes(2)),
            "STA test thread did not terminate within two minutes.");

        if (captured != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    [Theory]
    [InlineData("NixieTube_Brass_GPU", "cyber_punk", "nixieBrass")]
    [InlineData("CosmicAurora_Nebula_GPU", "liquid_glass", "nebulaAurora")]
    [InlineData("RetroCRT_Phosphor_GPU", "cyber_punk", "crtPhosphor")]
    public void Theme_FileExists_AndDeserializesSuccessfully(
        string themeName,
        string expectedMaterial,
        string expectedVisualPreset)
    {
        Theme theme = LoadThemeFromFile(themeName);

        Assert.Equal(5, theme.Version);
        Assert.False(string.IsNullOrWhiteSpace(theme.Name));
        Assert.NotNull(theme.Rendering);
        Assert.Equal(ThemeRenderingConfig.CurrentVersion, theme.Rendering.Version);
        Assert.Equal(ThemeRenderingConfig.GpuBackend, theme.Rendering.Backend);
        Assert.Equal(expectedMaterial, theme.Rendering.Material);
        Assert.Equal(
            expectedVisualPreset,
            theme.Rendering.Parameters["visualPreset"].GetString());

        IReadOnlyList<string> errors = theme.Rendering.Validate(out IReadOnlyList<string> diagnostics);
        Assert.True(errors.Count == 0, $"主题 {themeName} 存在 rendering 校验错误: {string.Join("; ", errors)}");
        Assert.True(diagnostics.Count == 0, $"主题 {themeName} 存在非致命诊断: {string.Join("; ", diagnostics)}");

        Assert.NotNull(theme.Layout);
        Assert.True(theme.Layout.RowHeight >= 20 && theme.Layout.RowHeight <= 100);
        Assert.NotNull(theme.Font);
        Assert.False(string.IsNullOrWhiteSpace(theme.Font.Family));
        Assert.NotNull(theme.Color);
        Assert.NotEqual(Color.Transparent, ThemeManager.ParseColor(theme.Color.Background));
    }

    [Fact]
    public void GpuUnavailablePlaceholderColorsAreOpaqueAndReadable()
    {
        string background = LegacyFallbackStyleResolver.DefaultBackground;
        Color[] palette =
        [
            ThemeManager.ParseColor(background),
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultPanelBackground),
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultBorder),
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultText),
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultMutedText),
            ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultAccent),
        ];

        foreach (Color color in palette)
        {
            Assert.Equal(255, color.A);
        }

        Assert.True(ContrastRatio(LegacyFallbackStyleResolver.DefaultText, background) >= 4.5d);
        Assert.True(ContrastRatio(LegacyFallbackStyleResolver.DefaultMutedText, background) >= 3.0d);
    }

    [Theory]
    [InlineData("NixieTube_Brass_GPU")]
    [InlineData("CosmicAurora_Nebula_GPU")]
    [InlineData("RetroCRT_Phosphor_GPU")]
    [InlineData("CyberPunk_GPU")]
    [InlineData("LiquidGlass_GPU")]
    [InlineData("LiquidGlass_Toolbar_GPU")]
    public void PackagedGpuThemesCarryNoClassicFallbackDressing(string themeName)
    {
        string path = Path.Combine(ResolveThemesDirectory(), themeName + ".json");
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement rendering = document.RootElement.GetProperty("rendering");
        Assert.False(rendering.TryGetProperty("fallback", out _));
        Assert.False(rendering.TryGetProperty("fallbackStyle", out _));
    }

    [Theory]
    [InlineData("NixieTube_Brass_GPU")]
    [InlineData("CosmicAurora_Nebula_GPU")]
    [InlineData("RetroCRT_Phosphor_GPU")]
    public void Theme_DocumentSession_RoundTripSaveAndExport(string themeName)
    {
        string themesDir = ResolveThemesDirectory();
        string sourcePath = Path.Combine(themesDir, $"{themeName}.json");
        string testThemesDir = Path.Combine(_tempDir, "themes");
        string testRecoveryDir = Path.Combine(_tempDir, "recovery");
        Directory.CreateDirectory(testThemesDir);
        Directory.CreateDirectory(testRecoveryDir);

        string copiedPath = Path.Combine(testThemesDir, $"{themeName}.json");
        File.Copy(sourcePath, copiedPath, true);

        ThemeDocumentStore.SetThemeDirForTests(testThemesDir);
        ThemeDocumentStore.SetRecoveryDirForTests(testRecoveryDir);

        try
        {
            using var session = ThemeDocumentSession.Open(themeName);
            Assert.NotNull(session);
            Assert.Equal(themeName, session.ThemeName);
            Assert.False(session.IsDirty);
            Assert.Equal(5, session.Draft.Version);

            string originalMaterial = session.Draft.Rendering?.Material ?? string.Empty;
            var rowHeightProp = FindProperty("layout.rowHeight");
            double originalRowHeight = Convert.ToDouble(rowHeightProp.Getter(session.Draft));
            session.ApplyEdit(new ThemeFieldEdit(
                rowHeightProp.JsonPath,
                rowHeightProp.ToJson(originalRowHeight + 2),
                t => rowHeightProp.Setter(t, originalRowHeight + 2)));

            Assert.True(session.IsDirty);
            var saveResult = session.Save();
            Assert.True(saveResult.Success, saveResult.Error);
            Assert.False(session.IsDirty);

            using var reopened = ThemeDocumentSession.Open(themeName);
            Assert.Equal(originalRowHeight + 2, Convert.ToDouble(rowHeightProp.Getter(reopened.Draft)));
            Assert.NotNull(reopened.Draft.Rendering);
            Assert.Equal(originalMaterial, reopened.Draft.Rendering.Material);

            RunSta(() =>
            {
                foreach (ThemeExportImageOrientation orientation in new[]
                {
                    ThemeExportImageOrientation.Vertical,
                    ThemeExportImageOrientation.Horizontal
                })
                {
                    string png = Path.Combine(_tempDir, $"{themeName}_{orientation}.png");
                    var result = ThemeExportService.ExportEffectImage(
                        session, png, ImageRoutePreference.Classic, orientation);

                    Assert.False(result.Success, $"{orientation} 方向不应产出经典图");
                    Assert.Contains("经典渲染图", result.Error ?? string.Empty, StringComparison.Ordinal);
                    Assert.False(File.Exists(png));
                }
            });
        }
        finally
        {
            ThemeDocumentStore.SetThemeDirForTests(null);
            ThemeDocumentStore.ResetRecoveryDir();
        }
    }

    [Fact]
    public void ThemeStudioVisualPresetChoiceRebuildsPropertiesAcrossResetUndoAndRedo()
    {
        RunSta(() =>
        {
            const string themeName = "EditableGpuTheme";
            string themeDir = Path.Combine(_tempDir, "studio-themes");
            string recoveryDir = Path.Combine(_tempDir, "studio-recovery");
            Directory.CreateDirectory(themeDir);
            Directory.CreateDirectory(recoveryDir);
            File.WriteAllText(
                Path.Combine(themeDir, themeName + ".json"),
                EditableGpuThemeJson,
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(themeDir, "EditableCyberPunkTheme.json"),
                EditableCyberPunkThemeJson,
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(themeDir, "CaseNebulaTheme.json"),
                CaseVariantNebulaJson,
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(themeDir, "CaseToolbarTheme.json"),
                CaseVariantToolbarJson,
                new UTF8Encoding(false));

            ThemeDocumentStore.SetThemeDirForTests(themeDir);
            ThemeDocumentStore.SetRecoveryDirForTests(recoveryDir);
            try
            {
                using var form = new ThemeStudioForm();
                form.Show();
                form.OpenThemeForTesting(themeName);
                form.SelectTargetForTesting(ThemeEditTarget.GpuMain);

                const string presetPath = "rendering.parameters.visualPreset";
                PropertyInspector inspector = form.InspectorForTesting;
                ComboBox initial =
                    Assert.IsType<ComboBox>(inspector.EditorForTesting(presetPath));
                Assert.Equal(ThemeRenderingConfig.DefaultVisualPreset, initial.SelectedItem);
                Assert.NotNull(inspector.EditorForTesting("rendering.parameters.glassStyle"));
                Assert.Null(inspector.EditorForTesting("font.family"));

                // 模拟下拉展开中切换预设，验证异步重建不崩溃且收起下拉。
                initial.DroppedDown = true;
                initial.SelectedItem = ThemeRenderingConfig.NebulaAuroraVisualPreset;
                Application.DoEvents();
                Application.DoEvents();

                ComboBox named =
                    Assert.IsType<ComboBox>(inspector.EditorForTesting(presetPath));
                Assert.Equal(ThemeRenderingConfig.NebulaAuroraVisualPreset, named.SelectedItem);
                Assert.False(named.DroppedDown);
                Assert.Null(inspector.EditorForTesting("rendering.parameters.glassStyle"));
                Assert.NotNull(inspector.EditorForTesting("font.family"));

                Assert.True(inspector.ResetPropertyForTesting(presetPath));
                Application.DoEvents();
                ComboBox reset =
                    Assert.IsType<ComboBox>(inspector.EditorForTesting(presetPath));
                Assert.Equal(ThemeRenderingConfig.DefaultVisualPreset, reset.SelectedItem);

                form.UndoForTesting();
                Assert.Equal(
                    ThemeRenderingConfig.NebulaAuroraVisualPreset,
                    Assert.IsType<ComboBox>(inspector.EditorForTesting(presetPath)).SelectedItem);

                form.RedoForTesting();
                Assert.Equal(
                    ThemeRenderingConfig.DefaultVisualPreset,
                    Assert.IsType<ComboBox>(inspector.EditorForTesting(presetPath)).SelectedItem);

                // 同窗口切换到 EditableCyberPunkTheme：验证命名预设增量刷新与文本防抖提交。
                form.OpenThemeForTesting("EditableCyberPunkTheme");
                form.SelectTargetForTesting(ThemeEditTarget.GpuMain);
                ComboBox presetCombo = Assert.IsType<ComboBox>(inspector.EditorForTesting(presetPath));
                Control fontEditor = Assert.IsAssignableFrom<Control>(inspector.EditorForTesting("font.family"));
                presetCombo.SelectedIndex = presetCombo.Items.IndexOf(ThemeRenderingConfig.CrtPhosphorVisualPreset);
                Application.DoEvents();
                Assert.Same(presetCombo, inspector.EditorForTesting(presetPath));
                Assert.Same(fontEditor, inspector.EditorForTesting("font.family"));

                ThemeDocumentSession session = form.SessionForTesting!;
                TextBox fontBox = Assert.IsType<TextBox>(fontEditor);
                fontBox.Text = "Tahoma";
                inspector.FlushPendingEdits();
                Assert.Equal("Tahoma", session.Draft.Font.Family);

                fontBox.Text = "Microsoft YaHei";
                form.UndoForTesting();
                WaitTextDebounce();
                Assert.NotEqual("Microsoft YaHei", session.Draft.Font.Family);
                form.RedoForTesting();
                Assert.Equal("Tahoma", session.Draft.Font.Family);
            }
            finally
            {
                ThemeDocumentStore.SetThemeDirForTests(null);
                ThemeDocumentStore.ResetRecoveryDir();
            }
        });
    }

    private static void WaitTextDebounce()
    {
        DateTime deadline = DateTime.UtcNow.AddMilliseconds(320);
        while (DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(15);
        }
    }

    private static ThemePropertyDescriptor FindProperty(string path) =>
        System.Linq.Enumerable.Single(
            ThemePropertyCatalog.ClassicProperties,
            p => p.JsonPath == path);

    private const string EditableCyberPunkThemeJson = """
    {
      "version": 5,
      "name": "EditableCyberPunkTheme",
      "rendering": {
        "version": 1,
        "backend": "gpu",
        "material": "cyber_punk",
        "parameters": {
          "visualPreset": "NixieBrass",
          "liveBackground": false
        }
      }
    }
    """;

    private const string EditableGpuThemeJson = """
    {
      "version": 5,
      "name": "EditableGpuTheme",
      "rendering": {
        "version": 1,
        "backend": "gpu",
        "material": "liquid_glass",
        "parameters": {
          "liveBackground": false
        }
      }
    }
    """;

    private const string CaseVariantNebulaJson = """
    {
      "version": 5,
      "name": "Case Nebula",
      "rendering": {
        "version": 1,
        "backend": "gpu",
        "material": "liquid_glass",
        "parameters": {
          "liveBackground": false,
          "visualPreset": "NebulaAurora"
        }
      }
    }
    """;

    private const string CaseVariantToolbarJson = """
    {
      "version": 5,
      "name": "Case Toolbar",
      "rendering": {
        "version": 1,
        "backend": "gpu",
        "material": "liquid_glass",
        "parameters": {
          "liveBackground": false,
          "glassStyle": "FloatingToolbar"
        }
      }
    }
    """;

    private static double ContrastRatio(string foreground, string background)
    {
        Color front = ThemeManager.ParseColor(foreground);
        Color back = ThemeManager.ParseColor(background);
        double light = Math.Max(RelativeLuminance(front), RelativeLuminance(back));
        double dark = Math.Min(RelativeLuminance(front), RelativeLuminance(back));
        return (light + 0.05d) / (dark + 0.05d);
    }

    private static double RelativeLuminance(Color color)
    {
        return 0.2126d * Channel(color.R)
             + 0.7152d * Channel(color.G)
             + 0.0722d * Channel(color.B);
    }

    private static double Channel(byte value)
    {
        double v = value / 255d;
        return v <= 0.03928d ? v / 12.92d : Math.Pow((v + 0.055d) / 1.055d, 2.4d);
    }
}
