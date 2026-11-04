using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.ExceptionServices;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Scene;
using LiteMonitor.src.Core;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class PreviewViewportRegressionTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(400, 240)]
    [InlineData(100, 80)]
    public void TallGdiPreviewMapsTheLastCardIntoTheVisibleImage(int width, int height) => Sta(() =>
    {
        Settings cfg = Settings.Load();
        int oldWidth = cfg.PanelWidth;
        bool oldGpu = cfg.GpuThemeEffectsEnabled;
        var theme = new Theme { Layout = new LayoutConfig { RowHeight = 50 } };
        theme.BuildFonts();
        int sourceRowHeight = theme.Layout.RowHeight;
        var sourceFont = theme.FontValue;
        try
        {
            cfg.PanelWidth = 240;
            cfg.GpuThemeEffectsEnabled = false;
            using var form = new Form { ClientSize = new Size(800, 700), ShowInTaskbar = false };
            using var host = new Panel { Size = new Size(width, height) };
            using var preview = new ThemePreviewControl();
            form.Controls.Add(host); host.Controls.Add(preview); form.Show();
            preview.SetTheme(theme);
            Pump(); preview.Refresh(); Pump();

            Assert.True(preview.DisplayScaleForTesting < 1);
            Assert.True(host.ClientRectangle.Contains(preview.Bounds));
            Bitmap natural = Field<Bitmap>(preview, "_cachedBitmap");
            Assert.Equal(preview.NaturalContentSizeForTesting, natural.Size);
            var groups = Field<List<GroupLayoutInfo>>(preview, "_groups");
            Rectangle last = groups[^1].Bounds;
            Rectangle content = preview.DisplayContentBoundsForTesting;
            Rectangle mapped = PreviewGeometry.Scale(last, preview.DisplayScaleForTesting);
            Assert.True(mapped.Bottom <= content.Height, $"{mapped} exceeds {content}");

            using var image = new Bitmap(preview.Width, preview.Height);
            preview.DrawToBitmap(image, new Rectangle(Point.Empty, image.Size));
            int y = Math.Clamp(content.Top + (mapped.Top + mapped.Bottom) / 2, 0, image.Height - 1);
            var colors = Enumerable.Range(Math.Max(0, content.Left + mapped.Left),
                    Math.Max(1, Math.Min(mapped.Width, image.Width - content.Left - mapped.Left)))
                .Select(x => image.GetPixel(x, y).ToArgb()).Distinct().Count();
            Assert.True(colors > 1, "The last card must contribute pixels to the displayed image.");
            Assert.Equal(sourceRowHeight, theme.Layout.RowHeight);
            Assert.Same(sourceFont, theme.FontValue);
            form.Close();
        }
        finally
        {
            cfg.PanelWidth = oldWidth; cfg.GpuThemeEffectsEnabled = oldGpu;
            theme.DisposeFonts();
        }
    });

    [Fact]
    public void ParentResizeReparentAndDisposeKeepGeometryStable() => Sta(() =>
    {
        using var form = new Form { ClientSize = new Size(1000, 800), ShowInTaskbar = false };
        using var first = new Panel { Size = new Size(400, 240) };
        using var second = new Panel { Size = new Size(600, 650) };
        using var preview = new ThemePreviewControl();
        var theme = new Theme(); theme.BuildFonts();
        try
        {
            form.Controls.Add(first); form.Controls.Add(second);
            first.Controls.Add(preview); form.Show(); preview.SetTheme(theme); Pump();
            Rectangle before = preview.Bounds;
            first.Size = new Size(700, 600); Pump();
            Assert.NotEqual(before, preview.Bounds);
            AssertCentered(first, preview);
            Rectangle stable = preview.Bounds; Pump();
            Assert.Equal(stable, preview.Bounds);
            // Leave an old-parent callback pending while attaching to another parent.
            first.Size = new Size(680, 580);
            second.Controls.Add(preview); Pump(); AssertCentered(second, preview);
            stable = preview.Bounds;
            first.Size = new Size(180, 180); Pump();
            Assert.Equal(stable, preview.Bounds);
            preview.Dispose(); second.Size = new Size(200, 200); Pump();
            form.Close();
        }
        finally { theme.DisposeFonts(); }
    });

    [GpuFact]
    public void FirstGpuViewportAndVersionedFailureUseTheCurrentTheme() => Sta(() =>
    {
        Settings cfg = Settings.Load();
        bool oldGpu = cfg.GpuThemeEffectsEnabled;
        int oldWidth = cfg.PanelWidth;
        string themes = Path.Combine(AppContext.BaseDirectory, "resources", "themes");
        Theme theme = ThemeFileService.LoadTheme(themes, "CosmicAurora_Nebula_GPU");
        try
        {
            cfg.GpuThemeEffectsEnabled = true; cfg.PanelWidth = 240;
            using var form = new Form { ClientSize = new Size(800, 700), ShowInTaskbar = false };
            using var host = new Panel { Size = new Size(400, 240) };
            using var preview = new ThemePreviewControl();
            form.Controls.Add(host); host.Controls.Add(preview); form.Show();
            int notices = 0;
            preview.GpuPreviewUnavailable += (_, _) => notices++;
            preview.SetTheme(theme, ThemeEditTarget.GpuMain);
            WaitForFrames(preview, 1);
            Assert.Null(preview.GdiRenderedThemeForTesting);
            GpuThemePreviewControl child = Assert.Single(preview.Controls.OfType<GpuThemePreviewControl>());
            Assert.Equal(preview.DisplayContentBoundsForTesting, child.Bounds);
            Assert.Equal(child.ClientSize, child.RenderSurfaceSize);
            Assert.True(child.LastBuiltContentHeight <= child.ClientSize.Height);
            Assert.Equal(theme.Rendering.Material, child.CommittedThemeForTesting.Rendering.Material);
            SceneSnapshot scene = Field<SceneSnapshot>(child, "_scene");
            Assert.All(scene.Groups, group => Assert.True((group.Bounds.Y + group.Bounds.Height) * child.DeviceDpi / 96d <= child.Height + 1));
            int devices = preview.DeviceCreationCount;
            host.Size = new Size(600, 650); Pump();
            AssertCentered(host, preview);
            Assert.Equal(child.ClientSize, child.RenderSurfaceSize);
            Assert.Equal(devices, preview.DeviceCreationCount);

            Theme current = AppearanceThemeConfig.CloneConfig(theme);
            current.Name = "CurrentAfterGpuUpdate";
            preview.SetTheme(current, ThemeEditTarget.GpuMain);
            typeof(GpuThemePreviewControl).GetMethod("Fail", PrivateInstance)!.Invoke(child, ["review-device-loss"]);
            preview.Refresh(); Pump();
            Assert.False(preview.IsGpuPreviewActive);
            // 方案二：GPU 运行期失败后显示占位，不派生经典外观、也不回到 GDI 主题绘制；
            // 占位原因必须携带真实失败码（降级不静默）。
            Assert.NotNull(preview.GpuPlaceholderReason);
            Assert.Contains("review-device-loss", preview.GpuPlaceholderReason);
            string placeholderReason = preview.GpuPlaceholderReason;
            preview.Refresh(); preview.Refresh(); Pump();
            Assert.Equal(placeholderReason, preview.GpuPlaceholderReason);
            Assert.Equal(1, notices);

            preview.SetTheme(current, ThemeEditTarget.GpuMain);
            WaitForFrames(preview, 1);
            Assert.True(preview.IsGpuPreviewActive, preview.GpuPreviewError);
            Theme invalid = AppearanceThemeConfig.CloneConfig(current);
            invalid.Name = "InvalidAfterRecovery";
            invalid.Rendering.Parameters["cornerRadius"] = System.Text.Json.JsonSerializer.SerializeToElement(1000);
            preview.SetTheme(invalid, ThemeEditTarget.GpuMain); preview.Refresh(); Pump();
            Assert.False(preview.IsGpuPreviewActive);
            // 无效 GPU 配置同样落在占位上（不再退回 GDI 派生着装），并再通知一次宿主。
            Assert.NotNull(preview.GpuPlaceholderReason);
            Assert.Equal(2, notices);
            form.Close();
        }
        finally { cfg.GpuThemeEffectsEnabled = oldGpu; cfg.PanelWidth = oldWidth; theme.DisposeFonts(); }
    });

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static void AssertCentered(Control parent, Control preview)
    {
        Assert.InRange(Math.Abs(preview.Left * 2 + preview.Width - parent.ClientSize.Width), 0, 1);
        Assert.InRange(Math.Abs(preview.Top * 2 + preview.Height - parent.ClientSize.Height), 0, 1);
    }

    private static void WaitForFrames(ThemePreviewControl preview, int frames)
    {
        var watch = Stopwatch.StartNew();
        while (preview.PresentedFrameCount < frames && watch.Elapsed < TimeSpan.FromSeconds(10))
        { Application.DoEvents(); Thread.Sleep(10); }
        Assert.True(preview.IsGpuPreviewActive, preview.GpuPreviewError);
        Assert.True(preview.PresentedFrameCount >= frames);
    }

    private static void Pump() { Application.DoEvents(); Application.DoEvents(); }

    private static void Sta(Action action)
    {
        Exception error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(40)), "Preview regression timed out.");
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
