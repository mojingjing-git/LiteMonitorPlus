using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.Rendering.Materials;
using LiteMonitor.Rendering.Scene;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.Helpers;
using Xunit;

namespace LiteMonitor.Tests;

/// <summary>
/// v2.0.0 纯 GPU 主面板架构核心契约测试：
/// - 旧经典皮肤配置自动迁移至默认 GPU 主题；
/// - ThemeManager 严格拒收非 GPU 主题并兜底到有效 GPU 主题；
/// - WindowAppearanceController.ResolveGpuOutline 对齐 5 条着色器分支；
/// - 横屏 GPU 管线（ShortLabel / 隐藏标签 / 矮条通知居中 / >12 列单带合并 / 横排状态点留白）。
/// </summary>
public sealed class GpuOnlyV2ContractTests
{
    [Fact]
    public void SettingsHelper_MigratesLegacyClassicSkinToDefaultGpuSkin()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "litemonitor-v2-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string? prevPath = SettingsHelper.PathOverride;
        bool prevBlock = SettingsHelper.GlobalBlockSave;
        try
        {
            SettingsHelper.PathOverride = tempDir;
            SettingsHelper.GlobalBlockSave = false;

            File.WriteAllText(
                Path.Combine(tempDir, "settings.json"),
                """{"Skin":"DarkFlat_Classic","GpuLiveBackgroundEnabled":false}""",
                new UTF8Encoding(false));

            Settings loaded = SettingsHelper.Load();
            Assert.Equal(ThemeManager.DefaultSkin, loaded.Skin);
        }
        finally
        {
            SettingsHelper.PathOverride = prevPath;
            SettingsHelper.GlobalBlockSave = prevBlock;
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ThemeManager_InspectRejectsNonGpuThemeAndLoadFallsBackToGpu()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "litemonitor-v2-tm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string oldClassicPath = Path.Combine(tempDir, "OldClassic.json");
            File.WriteAllText(
                oldClassicPath,
                """{"version":3,"name":"OldClassic","color":{"background":"#101010"}}""",
                new UTF8Encoding(false));
            File.WriteAllText(
                Path.Combine(tempDir, ThemeManager.DefaultSkin + ".json"),
                """
                {
                  "version": 5,
                  "name": "Liquid Glass GPU",
                  "rendering": {
                    "version": 1,
                    "backend": "gpu",
                    "material": "liquid_glass",
                    "parameters": { "liveBackground": false }
                  }
                }
                """,
                new UTF8Encoding(false));

            Assert.False(ThemeManager.IsGpuThemeInDir(tempDir, "OldClassic"));
            Assert.True(ThemeManager.IsGpuThemeInDir(tempDir, ThemeManager.DefaultSkin));

            ThemeManager.ThemeLoadResult inspect = ThemeManager.Inspect(oldClassicPath, "OldClassic");
            Assert.False(inspect.Success);
            Assert.Equal(ThemeManager.GpuThemeRequiredError, inspect.Error);

            ThemeManager.ThemeLoadResult loaded = ThemeManager.LoadWithResult("NonExistentClassicTheme_v2Test");
            Assert.False(loaded.Success);
            Assert.True(loaded.UsedDefault);
            Assert.NotNull(loaded.Theme);
            Assert.NotNull(loaded.Theme!.Rendering);
            Assert.True(loaded.Theme.Rendering!.IsGpuRequested);
        }
        finally
        {
            ThemeManager.ClearThemeKindCache();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowAppearanceController_ResolveGpuOutline_MatchesAllFiveShaderBranches()
    {
        var size = new Size(320, 480);

        // 0. 占位态（无 rendering 配置）→ SystemRounded
        WindowOutlineSpec placeholder = WindowAppearanceController.ResolveGpuOutline(null, 96, 1.0f, size);
        Assert.Equal(WindowShapeStrategy.SystemRounded, placeholder.Strategy);
        Assert.False(placeholder.DisableSystemRounding);

        // 1. LiquidGlass + FloatingToolbar → round(cornerRadius * dpiScale * userScale)
        var toolbar = new ThemeRenderingConfig
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters =
            {
                ["glassStyle"] = JsonSerializer.SerializeToElement("FloatingToolbar"),
                ["cornerRadius"] = JsonSerializer.SerializeToElement(20)
            }
        };
        WindowOutlineSpec toolbarSpec = WindowAppearanceController.ResolveGpuOutline(toolbar, 144, 1.25f, size);
        Assert.Equal(WindowShapeStrategy.Rounded, toolbarSpec.Strategy);
        Assert.True(toolbarSpec.DisableSystemRounding);
        Assert.Equal(38, toolbarSpec.RadiusPx); // 20 * 1.5 * 1.25 = 37.5 -> AwayFromZero = 38

        // 2. LiquidGlass + NebulaAurora → round(cornerRadius)（不截断 14、不乘 dpiScale）
        var nebula = new ThemeRenderingConfig
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters =
            {
                ["visualPreset"] = JsonSerializer.SerializeToElement("nebulaAurora"),
                ["cornerRadius"] = JsonSerializer.SerializeToElement(24)
            }
        };
        WindowOutlineSpec nebulaSpec = WindowAppearanceController.ResolveGpuOutline(nebula, 144, 1.0f, size);
        Assert.Equal(WindowShapeStrategy.Rounded, nebulaSpec.Strategy);
        Assert.True(nebulaSpec.DisableSystemRounding);
        Assert.Equal(24, nebulaSpec.RadiusPx);

        // 3. LiquidGlass（标准）→ round(min(cornerRadius, 14) * dpiScale)
        var standardGlass = new ThemeRenderingConfig
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.LiquidGlassMaterial,
            Parameters =
            {
                ["cornerRadius"] = JsonSerializer.SerializeToElement(26)
            }
        };
        WindowOutlineSpec glassSpec = WindowAppearanceController.ResolveGpuOutline(standardGlass, 144, 1.0f, size);
        Assert.Equal(WindowShapeStrategy.Rounded, glassSpec.Strategy);
        Assert.True(glassSpec.DisableSystemRounding);
        Assert.Equal(21, glassSpec.RadiusPx); // min(26, 14) * 1.5 = 21

        // 4. CyberPunk + CrtPhosphor → round(10 * dpiScale)
        var crt = new ThemeRenderingConfig
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.CyberPunkMaterial,
            Parameters =
            {
                ["visualPreset"] = JsonSerializer.SerializeToElement("crtPhosphor"),
                ["primaryCut"] = JsonSerializer.SerializeToElement(14)
            }
        };
        WindowOutlineSpec crtSpec = WindowAppearanceController.ResolveGpuOutline(crt, 144, 1.0f, size);
        Assert.Equal(WindowShapeStrategy.Rounded, crtSpec.Strategy);
        Assert.True(crtSpec.DisableSystemRounding);
        Assert.Equal(15, crtSpec.RadiusPx); // 10 * 1.5 = 15

        // 5. CyberPunk（标准 / NixieBrass）→ 切角 primaryCut（不乘 dpiScale）
        var cyber = new ThemeRenderingConfig
        {
            Backend = ThemeRenderingConfig.GpuBackend,
            Material = ThemeRenderingConfig.CyberPunkMaterial,
            Parameters =
            {
                ["primaryCut"] = JsonSerializer.SerializeToElement(14)
            }
        };
        WindowOutlineSpec cyberSpec = WindowAppearanceController.ResolveGpuOutline(cyber, 144, 1.0f, size);
        Assert.Equal(WindowShapeStrategy.Chamfered, cyberSpec.Strategy);
        Assert.True(cyberSpec.DisableSystemRounding);
        Assert.Equal(14, cyberSpec.CornerLengthPx);
    }

    [Fact]
    public void GpuHorizontal_AdapterUsesShortLabelAndRespectsHiddenLabel()
    {
        var visibleItem = new MetricItem
        {
            Key = "CPU.Load",
            Label = "CPU 使用率",
            ShortLabel = "CPU",
            Value = 42f,
            DisplayValue = 42f
        };
        var hiddenLabelItem = new MetricItem
        {
            Key = "GPU.Temp",
            Label = "GPU 温度",
            ShortLabel = " ",
            Value = 61f,
            DisplayValue = 61f
        };
        var col = new Column
        {
            Top = visibleItem,
            Bottom = hiddenLabelItem,
            Bounds = new Rectangle(8, 4, 120, 36),
            BoundsTop = new Rectangle(8, 4, 120, 18),
            BoundsBottom = new Rectangle(8, 22, 120, 18)
        };

        SceneSnapshot snapshot = UiSceneSnapshotAdapter.BuildHorizontal(
            [col],
            new RenderGenerations(1, 1, 1, 1, 1),
            new Rectangle(0, 0, 140, 44),
            dpi: 96);

        Assert.Single(snapshot.Groups);
        Assert.Equal(2, snapshot.Groups[0].Metrics.Length);
        Assert.Equal("CPU", snapshot.Groups[0].Metrics[0].Label);
        Assert.Equal(string.Empty, snapshot.Groups[0].Metrics[1].Label);

        ForegroundDrawList drawList = ForegroundDrawListBuilder.Build(snapshot, horizontalLayout: true);
        Assert.Contains(drawList.Commands, c => c.Kind == ForegroundCommandKind.Text && c.Text == "CPU" && c.VerticalCenter);
        Assert.DoesNotContain(drawList.Commands, c => c.Kind == ForegroundCommandKind.Text && c.StableId.EndsWith(":label", StringComparison.Ordinal) && c.StableId.Contains("GPU.Temp"));
        Assert.Contains(drawList.Commands, c => c.Kind == ForegroundCommandKind.Text && c.StableId.Contains("GPU.Temp") && c.StableId.EndsWith(":value", StringComparison.Ordinal) && c.VerticalCenter);
    }

    [Fact]
    public void GpuHorizontal_LowHeightEmptyNoticeIsCenteredWithoutNegativeY()
    {
        SceneSnapshot emptyHorizontal = UiSceneSnapshotAdapter.BuildHorizontal(
            Array.Empty<Column>(),
            new RenderGenerations(1, 1, 1, 1, 1),
            new Rectangle(0, 0, 260, 34),
            dpi: 96,
            notices: [new SceneNotice("empty", "未启用任何监控项", MetricStatus.Warning)]);

        ForegroundDrawList drawList = ForegroundDrawListBuilder.Build(emptyHorizontal, horizontalLayout: true);
        ForegroundCommand notice = Assert.Single(drawList.Commands, c => c.StableId == "notice:empty");
        Assert.True(notice.Bounds.Y >= 0f, $"矮条通知 Y 不应为负：{notice.Bounds.Y}");
        Assert.True(notice.Bounds.Bottom <= 34f, $"矮条通知不应越界底边：{notice.Bounds.Bottom}");
        Assert.True(notice.VerticalCenter);
    }

    [Fact]
    public void GpuHorizontal_MaterialLayoutMergesIntoSingleStripWhenColumnsExceedTwelve()
    {
        var groups = ImmutableArray.CreateBuilder<SceneGroup>(15);
        for (int i = 0; i < 15; i++)
        {
            groups.Add(new SceneGroup(
                StableId: $"hx:{i}",
                Title: string.Empty,
                Metrics: ImmutableArray<SceneMetric>.Empty,
                Bounds: new LogicalRect(8 + i * 50, 4, 46, 36),
                Order: i));
        }

        var scene = new SceneSnapshot(
            RenderingContractVersion.Core,
            new RenderGenerations(1, 1, 1, 1, 1),
            LogicalWidth: 780,
            LogicalHeight: 44,
            Dpi: 96,
            Groups: groups.ToImmutable(),
            Notices: ImmutableArray<SceneNotice>.Empty);

        SceneMaterialLayout layout = SceneMaterialLayoutBuilder.Build(
            scene,
            MaterialKind.LiquidGlass,
            780,
            44,
            new Rectangle(0, 0, 780, 44),
            new Rectangle(0, 0, 1920, 1080),
            hasLiveBackground: false,
            animationSeconds: 0);

        Assert.Equal(1, layout.GroupCount);
        Assert.Equal(1f, layout.Constants.State.Y);
        Assert.Equal(8 + 1, layout.Constants.Panel0.X);
        Assert.True(layout.Constants.Panel0.Z >= 14 * 50 + 46 - 2);
    }

    [Fact]
    public void HorizontalLayout_StatusDotMarginAppliesOnlyToHorizontalModeNotTaskbar()
    {
        Theme theme = ThemeManager.CreateFallbackGpuTheme();
        try
        {
            var settings = new Settings { HorizontalSingleLine = true, TaskbarSingleLine = true };
            var metric = new MetricItem
            {
                Key = "CPU.Load",
                Label = "CPU",
                ShortLabel = "CPU",
                Value = 50f,
                DisplayValue = 50f
            };

            var horizontalCols = new List<Column> { new() { Top = metric } };
            var taskbarCols = new List<Column> { new() { Top = metric } };

            var hLayout = new HorizontalLayout(theme, 240, LayoutMode.Horizontal, settings, null);
            hLayout.Build(horizontalCols);

            var tLayout = new HorizontalLayout(theme, 240, LayoutMode.Taskbar, settings, null);
            tLayout.Build(taskbarCols, 32);

            Assert.True(horizontalCols[0].ColumnWidth > taskbarCols[0].ColumnWidth,
                $"横屏列宽({horizontalCols[0].ColumnWidth})应包含状态点与卡片内边距并大于任务栏列宽({taskbarCols[0].ColumnWidth})");

            // 横屏卡片内容行必须内缩于卡片安全区，任务栏保持紧贴列边界
            Assert.True(horizontalCols[0].BoundsTop.Left > horizontalCols[0].Bounds.Left);
            Assert.True(horizontalCols[0].BoundsTop.Right < horizontalCols[0].Bounds.Right);
            Assert.True(horizontalCols[0].BoundsTop.Top > horizontalCols[0].Bounds.Top);
            Assert.True(horizontalCols[0].BoundsTop.Bottom < horizontalCols[0].Bounds.Bottom);
            Assert.Equal(taskbarCols[0].Bounds.Left, taskbarCols[0].BoundsTop.Left);

            // 双行横屏卡片上下行具备行距与完整内边距，且精确标签/数值宽度透传到前景绘制列表
            var twoRowSettings = new Settings { HorizontalSingleLine = false };
            var longLabelMetric = new MetricItem { Key = "GPU.0.Temp", ShortLabel = "3080 Ti 温度", Value = 50f, DisplayValue = 50f };
            var wideEmptyLabelMetric = new MetricItem { Key = "DASH.Uptime", ShortLabel = " ", TextValue = "1天 16时 19分" };
            var twoRowCols = new List<Column> { new() { Top = longLabelMetric, Bottom = wideEmptyLabelMetric } };
            var twoRowLayout = new HorizontalLayout(theme, 240, LayoutMode.Horizontal, twoRowSettings, null);
            int twoRowH = twoRowLayout.Build(twoRowCols);
            Column c0 = twoRowCols[0];
            Assert.True(c0.BoundsTop.Top > c0.Bounds.Top);
            Assert.True(c0.BoundsBottom.Top > c0.BoundsTop.Bottom);
            Assert.True(c0.BoundsBottom.Bottom < c0.Bounds.Bottom);
            Assert.True(c0.TopLabelWidth > 0 && c0.TopValueWidth > 0);
            Assert.True(twoRowH > c0.Bounds.Height);

            SceneSnapshot hxSnap = UiSceneSnapshotAdapter.BuildHorizontal(
                twoRowCols,
                new RenderGenerations(1, 1, 1, 1, 1),
                new Rectangle(0, 0, twoRowLayout.PanelWidth, twoRowH),
                dpi: 96);
            ForegroundDrawList hxDraw = ForegroundDrawListBuilder.Build(hxSnap, horizontalLayout: true);
            ForegroundCommand lblCmd = Assert.Single(hxDraw.Commands, c => c.StableId == "GPU.0.Temp:label");
            ForegroundCommand valCmd = Assert.Single(hxDraw.Commands, c => c.StableId == "GPU.0.Temp:value");
            Assert.True(lblCmd.Bounds.Right < valCmd.Bounds.X, "长标签与数值不得重叠");
            Assert.True(lblCmd.Bounds.X > c0.Bounds.Left && valCmd.Bounds.Right < c0.Bounds.Right);

            // 短标签动态变化（如显卡简称就绪）必须反映到布局签名
            string sigBefore = twoRowLayout.GetLayoutSignature(twoRowCols);
            longLabelMetric.ShortLabel = "RTX 4090 温度";
            string sigAfter = twoRowLayout.GetLayoutSignature(twoRowCols);
            Assert.NotEqual(sigBefore, sigAfter);

            // 超出屏幕可用宽度时自动折行，避免右侧截断
            var manyCols = Enumerable.Range(0, 6)
                .Select(i => new Column
                {
                    Top = new MetricItem { Key = $"CPU.M{i}", ShortLabel = "3080 Ti 温度", Value = 55f, DisplayValue = 55f }
                })
                .ToList();
            int wrappedH = twoRowLayout.Build(manyCols, 32, maxPanelWidth: 420);
            Assert.True(twoRowLayout.PanelWidth <= 420, $"折行后总宽({twoRowLayout.PanelWidth})应不超过上限 420");
            Assert.True(manyCols.Any(c => c.Bounds.Y > manyCols[0].Bounds.Bottom), "溢出列应折到下一行");
            Assert.True(wrappedH > manyCols[0].Bounds.Height * 2);

            // PreviewGeometry.ScaleGroups 必须同步缩放分组与全部子项矩形，且不篡改源分组
            var srcItem = new MetricItem
            {
                Key = "CPU.Load",
                Label = "CPU 负载",
                Value = 42f,
                DisplayValue = 42f,
                Bounds = new Rectangle(12, 40, 240, 36),
                LabelRect = new Rectangle(20, 44, 120, 18),
                ValueRect = new Rectangle(150, 44, 90, 18),
                BarRect = new Rectangle(20, 64, 220, 8)
            };
            var srcGroup = new GroupLayoutInfo("CPU", new List<MetricItem> { srcItem })
            {
                Label = "处理器",
                Bounds = new Rectangle(8, 12, 248, 80)
            };
            List<GroupLayoutInfo> scaled = LiteMonitor.ThemeEditor.PreviewGeometry.ScaleGroups([srcGroup], 0.75f);
            GroupLayoutInfo sg = Assert.Single(scaled);
            MetricItem si = Assert.Single(sg.Items);
            Assert.Equal(new Rectangle(6, 9, 186, 60), sg.Bounds);
            Assert.Equal(new Rectangle(9, 30, 180, 27), si.Bounds);
            Assert.Equal(new Rectangle(15, 33, 90, 14), si.LabelRect);
            Assert.Equal(new Rectangle(113, 33, 67, 14), si.ValueRect);
            Assert.Equal(new Rectangle(15, 48, 165, 6), si.BarRect);
            Assert.True(si.Bounds.Top >= sg.Bounds.Top && si.Bounds.Bottom <= sg.Bounds.Bottom);
            Assert.Equal(new Rectangle(12, 40, 240, 36), srcItem.Bounds);
        }
        finally
        {
            theme.DisposeFonts();
        }
    }
}
