using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;
using LiteMonitor.src.UI.SettingsPage;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests
{
    /// <summary>
    /// 市场卡片 GPU 快照回归（Lane B 复审发现的句柄缺陷）：
    /// 未显示窗体不建 HWND ⇒ 渲染器从未启动并静默回退经典帧。
    /// 不变量：**直接 GPU 捕获能成功时，服务快照必须也成功**（无 GPU 环境自动跳过）。
    /// </summary>
    public class ThemePreviewServiceGpuSnapshotTests
    {
        private static Theme CreateGpuTheme()
        {
            var theme = new Theme { Name = "玻璃" };
            theme.Rendering = new ThemeRenderingConfig
            {
                Backend = ThemeRenderingConfig.GpuBackend,
                Material = ThemeRenderingConfig.LiquidGlassMaterial
            };
            theme.Rendering.Parameters["liveBackground"] = System.Text.Json.JsonSerializer.SerializeToElement(false);
            theme.Rendering.Parameters["glassStyle"] = System.Text.Json.JsonSerializer.SerializeToElement("standard");
            theme.BuildFonts();
            return theme;
        }

        [Fact]
        public void 直接GPU捕获可行时_服务快照同样成功()
        {
            string dir = Path.Combine(Path.GetTempPath(), "litemonitor-snapshot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string directPng = Path.Combine(dir, "direct.png");
            string servicePng = Path.Combine(dir, "service.png");
            bool directOk = false;
            Exception? failure = null;

            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    Application.EnableVisualStyles();
                    Theme theme = CreateGpuTheme();

                    // 1) 直接路径探针（同 Lane B 的建链方式）
                    directOk = TryDirectCapture(theme, directPng);

                    if (directOk)
                    {
                        // 2) 服务路径必须同样成功（回归：句柄未建 ⇒ 静默 false）
                        Assert.True(ThemePreviewService.TryRenderGpuSnapshot(theme, servicePng));
                        Assert.True(new FileInfo(servicePng).Length > 0);
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.Start();
            thread.Join(TimeSpan.FromSeconds(60));

            try
            {
                Assert.Null(failure);
                if (!directOk)
                {
                    Console.WriteLine("[GPU snapshot] 本机 GPU 捕获不可用，按环境跳过服务断言。");
                }
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void 本机无GPU时_主题载荷返回占位且不落缓存()
        {
            string dir = Path.Combine(Path.GetTempPath(), "litemonitor-snap-placeholder-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
            try
            {
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ForceUnavailableForTesting();

                byte[] payload = new System.Text.UTF8Encoding(false).GetBytes(GpuPayloadJson);
                string png = Path.Combine(dir, "gpu.png");
                var entry = new LiteMonitor.src.Plugins.MarketThemeEntry
                {
                    Id = "placeholder-gpu",
                    Sha256 = "ABCDEF1234567890"
                };

                string? result = ThemePreviewService.RenderFromPayloadForTesting(entry, payload, png);

                Assert.Null(result);
                Assert.False(File.Exists(png));
            }
            finally
            {
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void 快照缓存键带格式版本_旧版兼容图不会命中()
        {
            string path = ThemePreviewService.CachePath("some-theme", "ABCDEF1234567890");

            // v3 前缀：升级前生成的缓存（无版本或旧版本前缀）不会再被命中。
            Assert.Equal("v3", ThemePreviewService.CacheFormatVersion);
            Assert.StartsWith("v3-", Path.GetFileName(path), StringComparison.Ordinal);
            Assert.Contains("abcdef123456", Path.GetFileName(path), StringComparison.Ordinal);
        }

        [Fact]
        public void 段非法的GPU主题_仍返回占位而不是示意帧()
        {
            string dir = Path.Combine(Path.GetTempPath(), "litemonitor-snap-invalid-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
            try
            {
                // 可用机器上段非法：类型仍是 GPU 主题 ⇒ 不给 legacy 示意帧。
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ProbeCoreOverrideForTesting =
                    () => new LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbeResult(
                        LiteMonitor.Rendering.Gpu.Device.GpuAvailability.Available, null);

                byte[] payload = new System.Text.UTF8Encoding(false).GetBytes(InvalidGpuPayloadJson);
                string png = Path.Combine(dir, "invalid.png");
                var entry = new LiteMonitor.src.Plugins.MarketThemeEntry
                {
                    Id = "invalid-gpu",
                    Sha256 = "FEE1234567890ABC"
                };

                Assert.Null(ThemePreviewService.RenderFromPayloadForTesting(entry, payload, png));
                Assert.False(File.Exists(png));
            }
            finally
            {
                LiteMonitor.Rendering.Gpu.Device.GpuCapabilityProbe.ResetForTesting();
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }

        private const string InvalidGpuPayloadJson = """
        {
          "version": 3,
          "name": "段非法GPU",
          "rendering": {
            "version": 1,
            "backend": "gpu",
            "material": "cyber_punk",
            "parameters": { "primaryCut": 999 }
          }
        }
        """;

        private const string GpuPayloadJson = """
        {
          "version": 3,
          "name": "占位GPU",
          "rendering": {
            "version": 1,
            "backend": "gpu",
            "material": "cyber_punk",
            "parameters": { "primaryCut": 14 }
          }
        }
        """;

        private static bool TryDirectCapture(Theme theme, string pngPath)
        {
            string guardDir = Path.Combine(Path.GetTempPath(), "litemonitor-guard-" + Guid.NewGuid().ToString("N"));
            try
            {
                using var owner = new Form
                {
                    ShowInTaskbar = false,
                    StartPosition = FormStartPosition.Manual,
                    Location = new Point(-30000, -30000),
                    Size = new Size(280, 480),
                    FormBorderStyle = FormBorderStyle.None,
                    Opacity = 0d
                };
                var guard = new GpuStartupGuard(guardDir, AppContext.BaseDirectory);
                var host = new GpuThemePreviewControl(theme, ThemePreviewControl.CreateMockGroups(), guard)
                {
                    Bounds = new Rectangle(10, 10, 240, 420)
                };
                owner.Controls.Add(host);
                _ = owner.Handle;
                _ = host.Handle; // CreateControl() 对不可见控件空操作；必须强制建句柄
                if (!host.IsHandleCreated) return false;
                return host.TryCaptureOnce(pngPath);
            }
            catch
            {
                return false;
            }
            finally
            {
                try { if (Directory.Exists(guardDir)) Directory.Delete(guardDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void 远端主题ID不得越出缓存目录()
        {
            string path = ThemePreviewService.CachePath("../../evil", "ABCDEF1234567890");

            // 消毒后必须仍是缓存目录下的单个文件：不含目录段，也不含 ".."。
            Assert.False(path.Contains("..", StringComparison.Ordinal));
            Assert.StartsWith($"{ThemePreviewService.CacheFormatVersion}-", Path.GetFileName(path), StringComparison.Ordinal);
            Assert.Equal(3, Path.GetFileName(path).Split('-').Length); // v3 / evil / sha12
            Assert.Equal("evil", Path.GetFileName(path).Split('-')[1]);
        }
    }
}
