using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.src.Core;
using LiteMonitor.src.WebServer;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests;

/// <summary>
/// GPU 主题"本机不可用"的生产呈现与预览呈现：占位必须成为唯一出口
/// （不派生经典外观、不发布主题配色、市场实时预览不得退回 GDI 绘制）。
/// </summary>
public sealed class GpuUnavailablePlaceholderTests
{
    private static FieldInfo Field(string name) =>
        typeof(UIController).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static PropertyInfo Property(string name) =>
        typeof(UIController).GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

    // ThemeManager.Current 只有私有 setter；测试内用反射写入并在用例结束后复位。
    private static Theme CurrentTheme() => ThemeManager.Current;

    private static void SetCurrentTheme(Theme theme) =>
        typeof(ThemeManager).GetProperty("Current")!.SetValue(null, theme);

    private static UIController UninitializedController(Form form)
    {
        UIController controller = (UIController)RuntimeHelpers.GetUninitializedObject(typeof(UIController));
        Field("_form").SetValue(controller, form);
        return controller;
    }

    private static Theme GpuTheme()
    {
        Theme theme = new()
        {
            Name = "占位测试",
            Color = new ColorConfig { Background = "#112233", TextPrimary = "#FFFFFF" },
            Rendering = new ThemeRenderingConfig
            {
                Backend = ThemeRenderingConfig.GpuBackend,
                Material = ThemeRenderingConfig.CyberPunkMaterial,
                Parameters = { ["primaryCut"] = JsonSerializer.SerializeToElement(14) }
            }
        };
        theme.BuildFonts();
        return theme;
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        Thread thread = new(() =>
        {
            try { Application.EnableVisualStyles(); action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(60));
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void 进入占位发布中性配色并改写窗口底色()
    {
        RunSta(() =>
        {
            using Form form = new();
            _ = form.Handle;
            UIController controller = UninitializedController(form);

            MethodInfo enter = typeof(UIController).GetMethod(
                "EnterGpuUnavailablePresentation", BindingFlags.Instance | BindingFlags.NonPublic)!;
            enter.Invoke(controller, new object?[] { "safe_mode" });

            Assert.True(controller.IsGpuThemeUnavailable);
            Assert.Equal(
                ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultBackground),
                form.BackColor);

            WebThemeColorSnapshot? snapshot = WebThemeColorPublisher.Current;
            Assert.NotNull(snapshot);
            Assert.Equal(
                ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultBackground),
                snapshot!.Background);
            Assert.NotEqual(
                ThemeManager.ParseColor("#112233"),
                snapshot.Background);

            // 占位画面可绘制且不抛异常（原因码原样出现在文案里）。
            using var bitmap = new Bitmap(240, 420);
            using (Graphics g = Graphics.FromImage(bitmap))
            {
                MethodInfo draw = typeof(UIController).GetMethod(
                    "DrawGpuUnavailablePlaceholder", BindingFlags.Instance | BindingFlags.NonPublic)!;
                draw.Invoke(controller, new object[] { g });
            }

            Assert.Equal(
                ThemeManager.ParseColor(LegacyFallbackStyleResolver.DefaultBackground),
                bitmap.GetPixel(2, 2));
        });
    }

    [Fact]
    public void 启动重试窗口同样按不可用呈现()
    {
        Theme theme = GpuTheme();
        Theme previous = CurrentTheme();
        SetCurrentTheme(theme);
        try
        {
            using Form form = new();
            UIController controller = UninitializedController(form);
            Field("_gpuStartupRetrying").SetValue(controller, true);

            Assert.True(controller.IsGpuThemeUnavailable);
            Assert.True((bool)Property("IsGpuPlaceholderActive").GetValue(controller)!);
            Assert.Equal(
                "gpu_startup_retrying",
                (string)Property("PlaceholderReasonCode").GetValue(controller)!);

            Field("_gpuStartupRetrying").SetValue(controller, false);
            Assert.False((bool)Property("IsGpuPlaceholderActive").GetValue(controller)!);
        }
        finally
        {
            theme.DisposeFonts();
            SetCurrentTheme(previous);
        }
    }

    [Fact]
    public void 市场实时预览未传目标时GPU主题也不退回GDI绘制()
    {
        RunSta(() =>
        {
            GpuCapabilityProbe.ResetForTesting();
            try
            {
                GpuCapabilityProbe.ForceUnavailableForTesting();
                Theme theme = GpuTheme();
                using var control = new ThemePreviewControl();
                using var form = new Form();
                form.Controls.Add(control);
                control.Size = new Size(300, 400);
                form.Show();

                // 调用方形状与 PluginMarketPage 一致：不传编辑目标（默认 Classic）。
                control.SetTheme(theme);

                Assert.False(control.IsGpuPreviewActive);
                Assert.NotNull(control.GpuPlaceholderReason);
                Assert.Null(control.RenderedTheme); // 没有任何 GDI 绘制主题

                form.Close();
            }
            finally
            {
                GpuCapabilityProbe.ResetForTesting();
            }
        });
    }

    [Fact]
    public void GPU主题属性集与编辑目标无关()
    {
        Theme theme = GpuTheme();

        IReadOnlyList<ThemePropertyDescriptor> viaMain =
            ThemePropertyCatalog.GetProperties(theme, ThemeEditTarget.GpuMain);
        IReadOnlyList<ThemePropertyDescriptor> viaClassic =
            ThemePropertyCatalog.GetProperties(theme, ThemeEditTarget.Classic);

        Assert.NotEmpty(viaMain);
        Assert.Equal(
            viaMain.Select(p => p.JsonPath).OrderBy(x => x, StringComparer.Ordinal).ToList(),
            viaClassic.Select(p => p.JsonPath).OrderBy(x => x, StringComparer.Ordinal).ToList());
        Assert.Contains(viaClassic, p => p.JsonPath.StartsWith("rendering.", StringComparison.Ordinal));
    }
}
