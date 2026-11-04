using System;
using System.Drawing;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using LiteMonitor.Rendering;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests
{
    /// <summary>
    /// R2 回归：F04/F05 GPU 路线不可用时预览只出占位（不派生经典外观），
    /// 导出按 Classic 偏好显式失败（不产图）；F06 任务栏预览必须接收设置快照；
    /// F09 任务栏导出必须是独立形态。
    /// </summary>
    public class R2PreviewExportRegressionTests : IDisposable
    {
        private readonly string _dir;

        public R2PreviewExportRegressionTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "litemonitor-r2-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        private static Theme CreateGpuTheme()
        {
            var theme = new Theme
            {
                Name = "R2-Gpu",
                Version = 1,
                Color = new ColorConfig
                {
                    Background = "#101010",
                    GroupBackground = "#202020",
                    Border = "#303030",
                    TextPrimary = "#FFFFFF",
                    TextSecondary = "#AAAAAA",
                    TextTitle = "#FF0000"
                },
                Rendering = new ThemeRenderingConfig
                {
                    Backend = ThemeRenderingConfig.GpuBackend,
                    Material = ThemeRenderingConfig.LiquidGlassMaterial,
                    Parameters =
                    {
                        ["liveBackground"] = System.Text.Json.JsonSerializer.SerializeToElement(false)
                    }
                }
            };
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
            thread.Join(TimeSpan.FromMinutes(2));
            if (captured != null) ExceptionDispatchInfo.Capture(captured).Throw();
        }

        [Fact]
        public void F04_主效果目标_本机无GPU时_显示占位不派生经典外观()
        {
            RunSta(() =>
            {
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ForceUnavailableForTesting();
                try
                {
                    using var control = new ThemePreviewControl();
                    using var form = new Form();
                    form.Controls.Add(control);
                    control.Size = new Size(300, 400);
                    form.Show();

                    Theme theme = CreateGpuTheme();
                    control.SetTheme(theme, ThemeEditTarget.GpuMain, PreviewShape.Vertical);

                    Assert.False(control.IsGpuPreviewActive, "本机无 GPU 时不应激活 GPU 预览");
                    // 方案二：不可用时显示中性占位，不派生经典外观、不绘制 GDI 主题。
                    Assert.NotNull(control.GpuPlaceholderReason);
                    Assert.Equal("test_forced_unavailable", control.GpuPlaceholderReason);
                    Assert.Null(control.RenderedTheme);

                    form.Close();
                }
                finally
                {
                    LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
                }
            });
        }

        [Fact]
        public void F05_横向形态_本机无GPU时保持Horizontal并显示占位()
        {
            RunSta(() =>
            {
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ForceUnavailableForTesting();
                try
                {
                    using var control = new ThemePreviewControl();
                    using var form = new Form();
                    form.Controls.Add(control);
                    control.Size = new Size(400, 300);
                    form.Show();

                    control.SetTheme(CreateGpuTheme(), ThemeEditTarget.GpuMain, PreviewShape.Horizontal);

                    Assert.Equal(PreviewShape.Horizontal, control.CurrentShape);
                    Assert.False(control.IsGpuPreviewActive);
                    Assert.NotNull(control.GpuPlaceholderReason);

                    form.Close();
                }
                finally
                {
                    LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
                }
            });
        }

        [Fact]
        public void F06_任务栏预览_应用设置快照后使用单行与颜色来源()
        {
            RunSta(() =>
            {
                using var control = new TaskbarPreviewControl();
                using var form = new Form();
                form.Controls.Add(control);
                control.Size = new Size(600, 80);
                form.Show();
                control.SetTheme(CreateGpuTheme());
                var settings = new Settings
                {
                    TaskbarSingleLine = true,
                    TaskbarColorBg = "#123456",
                    TaskbarColorLabel = "#ABCDEF",
                    TaskbarFontSize = 13
                };

                control.ApplySettings(settings);

                Assert.True(control.SingleLine, "ApplySettings 应把 TaskbarSingleLine 带入预览");
                Assert.True(control.ContentWidth > 0);
                Assert.True(control.ContentHeight > 0);
                Assert.Contains("设置", control.ColorSourceNote);
                form.Close();
            });
        }

        [Fact]
        public void F09_任务栏形态导出_固定400x32且不落入竖向()
        {
            RunSta(() =>
            {
                string themePath = Path.Combine(_dir, "theme.json");
                File.WriteAllText(themePath, @"{
  ""version"": 3,
  ""name"": ""R2-Taskbar"",
  ""layout"": { ""rowHeight"": 40, ""padding"": 12 },
  ""font"": { ""family"": ""Microsoft YaHei UI"", ""value"": 14.0 },
  ""color"": { ""background"": ""#202020"", ""textTitle"": ""#FFFFFF"" }
}", new UTF8Encoding(false));

                ThemeDocumentSession session = ThemeDocumentSession.FromSourceBytes(
                    "R2-Taskbar", themePath, File.ReadAllBytes(themePath));
                string png = Path.Combine(_dir, "taskbar.png");

                ThemeImageExportResult result = ThemeExportService.ExportEffectImage(
                    session, png, ImageRoutePreference.Auto, ThemeExportImageFormFactor.Taskbar,
                    new Settings { TaskbarSingleLine = true }, taskbarLightMode: false);

                Assert.True(result.Success, result.Error);
                using var bitmap = new Bitmap(png);
                Assert.Equal(ThemeExportService.TaskbarImageWidth, bitmap.Width);
                Assert.Equal(ThemeExportService.TaskbarImageHeight, bitmap.Height);
            });
        }

        [Fact]
        public void F09_任务栏形态_Gpu路线必须明确失败而不是静默竖向()
        {
            RunSta(() =>
            {
                string themePath = Path.Combine(_dir, "theme-gpu.json");
                File.WriteAllText(themePath, @"{
  ""version"": 3,
  ""name"": ""R2-Taskbar-Gpu"",
  ""layout"": { ""rowHeight"": 40, ""padding"": 12 },
  ""font"": { ""family"": ""Microsoft YaHei UI"", ""value"": 14.0 },
  ""color"": { ""background"": ""#202020"", ""textTitle"": ""#FFFFFF"" }
}", new UTF8Encoding(false));

                ThemeDocumentSession session = ThemeDocumentSession.FromSourceBytes(
                    "R2-Taskbar-Gpu", themePath, File.ReadAllBytes(themePath));
                string png = Path.Combine(_dir, "taskbar-gpu.png");

                ThemeImageExportResult result = ThemeExportService.ExportEffectImage(
                    session, png, ImageRoutePreference.Gpu, ThemeExportImageFormFactor.Taskbar);

                Assert.False(result.Success);
                Assert.Contains("任务栏", result.Error);
                Assert.False(File.Exists(png));
            });
        }
    }
}
