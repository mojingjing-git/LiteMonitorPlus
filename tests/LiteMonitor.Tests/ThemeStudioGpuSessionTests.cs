using System;
using System.Collections.Generic;
using System.Drawing;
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
    /// 主题工作室 GPU 会话回归（N02/N04）：
    /// 编辑目标按主题类型锁定（经典 → Classic，GPU → GpuMain），不提供派生兼容外观视图。
    /// </summary>
    public class ThemeStudioGpuSessionTests
    {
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
            if (!thread.Join(TimeSpan.FromMinutes(2)))
            {
                throw new TimeoutException("STA 测试线程未在 2 分钟内完成。");
            }

            if (captured != null)
            {
                throw captured;
            }
        }

        private static Theme CreateTestTheme(bool isGpu = true, string material = ThemeRenderingConfig.LiquidGlassMaterial)
        {
            var theme = new Theme
            {
                Name = "GpuTestTheme",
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
                Rendering = isGpu ? new ThemeRenderingConfig
                {
                    Backend = ThemeRenderingConfig.GpuBackend,
                    Material = material
                } : null
            };
            theme.BuildFonts();
            return theme;
        }

        [Fact]
        public void N04_HorizontalPreviewMock_正确构建模拟数据与列布局()
        {
            var metrics = HorizontalPreviewMock.BuildMockMetrics();
            Assert.NotEmpty(metrics);
            Assert.Contains(metrics, m => m.Key == "CPU.Load");

            Theme theme = CreateTestTheme(isGpu: false);
            var cols = HorizontalPreviewMock.BuildColumns(theme: theme, singleLine: false, width: 400);
            Assert.NotEmpty(cols);
            Assert.True(cols[0].Bounds.Width > 0, "BuildColumns 应当计算并填充列边界");
        }

        [Fact]
        public void N02_ThemePreviewControl_两锁定入口_经典走GDI绘制_GPU不派生()
        {
            RunSta(() =>
            {
                using var control = new ThemePreviewControl();
                using var form = new Form();
                form.Controls.Add(control);
                control.Size = new Size(300, 400);
                form.Show();

                // 1. GPU 主题锁定主效果入口：只有两种合法落点 —— GPU 预览活跃（宿主机
                //    有 GPU）或占位（本机不可用，GpuPlaceholderReason 非空）。
                //    绝不允许第三态"画了 GDI 派生兼容外观"。
                Theme theme = CreateTestTheme(isGpu: true);
                control.SetTheme(theme, ThemeEditTarget.GpuMain);
                Assert.Equal(ThemeEditTarget.GpuMain, control.RenderedTarget);
                Assert.True(
                    control.IsGpuPreviewActive || control.GpuPlaceholderReason is not null,
                    "GPU 主题主效果入口必须落在 GPU 预览或占位，实际走了 GDI 派生绘制。");

                // 2. 诊断穿透属性存在且可读
                Assert.True(control.DeviceCreationCount >= 0);
                Assert.True(control.SessionUpdateCount >= 0);
                Assert.True(control.CurrentGeneration >= 0);

                // 3. 经典模式：Classic 锁定入口，画布走 GDI 绘制（不进 GPU 预览）。
                Theme classicTheme = CreateTestTheme(isGpu: false);
                control.SetTheme(classicTheme, ThemeEditTarget.Classic);
                Assert.False(control.IsGpuPreviewActive);
                Assert.Equal(ThemeEditTarget.Classic, control.RenderedTarget);
                Assert.Same(classicTheme, control.RenderedTheme);

                form.Close();
            });
        }
    }
}
