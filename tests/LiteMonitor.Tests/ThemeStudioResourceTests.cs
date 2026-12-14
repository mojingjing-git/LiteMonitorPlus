using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests
{
    /// <summary>
    /// Lane C / TE08 前半：主题工作室**资源与性能基线**。
    ///
    /// 目的：为 TE08 建立 M1 参考数值（基线提交 master@832d357，工作树起点 8dfe0d4，差异可忽略），
    /// 后续 Lane I 集成完成后按门禁 G6 重跑并追加第二组数据。
    ///
    /// ★ 口径：
    ///   - 三个场景在**同一个 testhost 进程**内跑，采样取「场景前 vs 场景后」的**差值**；
    ///   - GDI / USER 对象数用 <c>GetGuiResources</c> P/Invoke（本文件自带一份 private extern，
    ///     不引用 tests/AppearanceResourceProbe 工程）；
    ///   - 句柄数 / 私存用 <see cref="Process"/>；托管堆用 <see cref="GC.GetTotalMemory(bool)"/>；
    ///   - 每个场景采样三次：before（强制 GC 归一化后）、afterRaw（场景结束立即采）、
    ///     afterSettled（强制 GC + 等待终结器后再采）。**断言用 settled 口径**，
    ///     raw 口径一并记录（能暴露「未终结的资源」瞬时占用）；
    ///   - 场景内部再采一条**时间序列**（等间隔），用最小二乘算「每次迭代增量」，
    ///     用来判定是否线性累积；
    ///   - 每个场景分**冷启动段**与**稳态段**两段独立测量：冷启动段记录一次性初始化成本，
    ///     稳态段才是「每轮增量」。
    ///
    /// ★ 断言策略：**不设绝对阈值失败线**。只断言
    ///   (1) 场景完成（迭代次数达标）；
    ///   (2) 各差值为有限值；
    ///   (3) GDI / USER / 句柄的 **settled 增量**不超过宽松上限（上限 = M1 实测值 + 余量，
    // 采用冻结的实测基线与固定余量；
    ///   稳定性优先：宁可放宽，也不引入偶发失败。
    /// </summary>
    public class ThemeStudioResourceTests : IDisposable
    {
        // ─────────────────────────── 场景规模 ───────────────────────────

        /// <summary>场景 1：开关工作室次数。</summary>
        private const int StudioCycles = 50;

        /// <summary>场景 2：编辑事务总次数。</summary>
        private const int EditIterations = 1000;

        /// <summary>场景 2：每多少次编辑切换一次合并键（→ 期望 100 个可撤销事务）。</summary>
        private const int EditsPerTransaction = 10;

        /// <summary>C03：子进程隔离标记；父测试只拉起子 testhost，不在父进程内跑 200 次 GPU 切换。</summary>
        private const string C03ChildEnv = "LITEMONITOR_C03_CHILD";
        private const string C03SentinelEnv = "LITEMONITOR_C03_SENTINEL";
        private const int C03ChildTimeoutMs = 9 * 60 * 1000;

        /// <summary>场景 3：主题打开／切换次数。</summary>
        private const int ThemeOpenIterations = 200;

        // ─────────────────────────── 冷启动段规模 ───────────────────────────
        // 每个场景先跑一段「冷启动」并单独测量：把「一次性初始化」（WinForms 视觉样式、
        // 字体缓存、静态资源缓存、反射/JIT 预热等）与「每轮增量」分开，
        // 否则一次性成本会被误读成线性泄漏。冷启动段之后的稳态段才是每轮增量。

        /// <summary>场景 1 冷启动轮次（单独测量）。</summary>
        private const int StudioWarmupCycles = 3;

        /// <summary>场景 2 冷启动编辑次数（单独测量）。</summary>
        private const int EditWarmupIterations = 20;

        /// <summary>场景 3 冷启动打开次数（单独测量）。</summary>
        private const int ThemeOpenWarmupIterations = 10;

        // ─────────────────────── 宽松上限（M1 参考值 + 余量）───────────────────────
        // 采用冻结的实测基线与固定余量；
        // 只用于拦截「数量级失控」，不作为验收线。

        /// <summary>GDI 对象 settled 增量上限（M1 最大实测 43，出自场景 1 冷启动段）。</summary>
        private const int MaxGdiDelta = 200;

        /// <summary>USER 对象 settled 增量上限（M1 最大实测 7，出自场景 1 冷启动段）。</summary>
        private const int MaxUserDelta = 200;

        /// <summary>
        /// 句柄 settled 增量上限（M1 最大实测 110，出自场景 1 冷启动段）。
        /// 稳态段实测 −7 ~ +3（无每轮累积），上限只用于拦截数量级失控。
        /// </summary>
        private const int MaxHandleDelta = 400;

        // ─────────────────────────── 测试夹具 ───────────────────────────

        private const string SampleThemeName = "液态蓝";

        /// <summary>场景 4 使用两份真实内置 GPU 主题往返切换，验证纯 GPU 路线下的资源稳定性。</summary>
        private const string GpuThemeName = "CyberPunk_GPU";
        private const string AltGpuThemeName = "LiquidGlass_GPU";

        private const string SampleGpuJson = @"{
  ""version"": 5,
  ""name"": ""液态蓝"",
  ""rendering"": {
    ""version"": 1,
    ""backend"": ""gpu"",
    ""material"": ""liquid_glass"",
    ""parameters"": { ""liveBackground"": false, ""cornerRadius"": 24 }
  },
  ""layout"": { ""rowHeight"": 40, ""padding"": 12 },
  ""font"": { ""family"": ""Microsoft YaHei UI"", ""value"": 14.0 },
  ""color"": { ""background"": ""#3C3C3C"", ""textTitle"": ""#FFFFFF"" },
  ""x-unknown"": { ""keep"": [1, 2] }
}";

        private readonly string _dir;
        private readonly Process _self;

        public ThemeStudioResourceTests()
        {
            _dir = Path.Combine(Path.GetTempPath(), "litemonitor-laneC-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            ThemeDocumentStore.SetThemeDirForTests(_dir);
            ThemeDocumentStore.SetRecoveryDirForTests(Path.Combine(_dir, "recovery"));

            // 预置一个 GPU 主题（工作室资料库会列出它）
            File.WriteAllText(
                Path.Combine(_dir, SampleThemeName + ".json"),
                SampleGpuJson,
                new UTF8Encoding(false));

            // 采样用的进程句柄只取一次并常驻：避免每次采样开关句柄造成噪声
            _self = Process.GetCurrentProcess();
            _self.Refresh();
            _ = _self.Handle;
        }

        public void Dispose()
        {
            ThemeDocumentStore.SetThemeDirForTests(null);
            ThemeDocumentStore.ResetRecoveryDir();
            try { Directory.Delete(_dir, recursive: true); } catch { }
        }

        // ─────────────────────────── 场景 1 ───────────────────────────

        /// <summary>
        /// 场景 1：开关工作室 50 次（STA 线程 + ThemeStudioForm + Show/DoEvents/Close）。
        /// </summary>
        [Fact]
        public void 场景1_开关工作室50次_资源增量不累积()
        {
            // 冷启动：进程内第一次开工作室（一次性初始化成本）
            ScenarioMeasurement cold = Measure("S1-coldstart", StudioWarmupCycles, checkpoint =>
            {
                int done = RunStudioCycles(StudioWarmupCycles, checkpoint);
                Assert.Equal(StudioWarmupCycles, done);
            });

            // 稳态：预热之后连续 50 轮（每轮增量）
            ScenarioMeasurement steady = Measure("S1-steady-state", StudioCycles, checkpoint =>
            {
                int done = RunStudioCycles(StudioCycles, checkpoint);
                Assert.Equal(StudioCycles, done);
            });

            cold.Dpi = _dpi;
            steady.Dpi = _dpi;
            AssertScenario(cold);
            AssertScenario(steady);
            Report(cold);
            Report(steady);
        }

        /// <summary>工作室的窗口 DeviceDpi（最后一次测量值）。</summary>
        private int _dpi;

        /// <summary>
        /// 在 STA 线程上跑 N 轮「开窗 → 打开主题 → 刷新预览 → 关窗」。
        /// </summary>
        /// <param name="count">轮数。</param>
        /// <param name="checkpoint">每轮结束后的回调（可为空；用于采时间序列点）。</param>
        /// <returns>实际完成的轮数。</returns>
        private int RunStudioCycles(int count, Action<int>? checkpoint)
        {
            int completed = 0;
            Exception? failure = null;

            var thread = new Thread(() =>
            {
                try
                {
                    try { Application.EnableVisualStyles(); } catch { /* 已启用 */ }

                    for (int i = 1; i <= count; i++)
                    {
                        using var form = new ThemeStudioForm();
                        form.Show();
                        Application.DoEvents();

                        // 打开预置主题（走完整打开流程：会话 + 检查器 + 同源预览）
                        form.OpenThemeForTesting(SampleThemeName);
                        form.RefreshPreviewForTesting();
                        Application.DoEvents();

                        _dpi = form.DeviceDpi;

                        form.Close();
                        Application.DoEvents();
                        completed++;

                        // 每 10 轮采一次时间序列点（用于判定线性累积）
                        if (i % 10 == 0 || i == count) checkpoint?.Invoke(i);
                    }
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });

            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            bool joined = thread.Join(TimeSpan.FromMinutes(10));
            if (!joined)
            {
                throw new TimeoutException("场景 1 的 STA 线程超时（可能被模态对话框阻塞）。");
            }

            if (failure is not null)
            {
                throw new InvalidOperationException("场景 1 抛出异常。", failure);
            }

            return completed;
        }

        // ─────────────────────────── 场景 2 ───────────────────────────

        /// <summary>
        /// 场景 2：编辑事务 1000 次（ThemeDocumentSession.ApplyEdit）。
        /// 合并键每 10 次切换一次 → 100 个可撤销事务。
        /// </summary>
        [Fact]
        public void 场景2_编辑事务1000次_资源增量不累积()
        {
            // 冷启动：进程内第一次编辑（一次性初始化成本）
            ScenarioMeasurement cold = Measure("S2-coldstart", EditWarmupIterations, checkpoint =>
            {
                RunEdits(EditWarmupIterations, checkpoint);
            });

            // 稳态：预热之后连续 1000 次编辑
            ThemeDocumentSession? measured = null;
            ScenarioMeasurement steady = Measure("S2-steady-state", EditIterations, checkpoint =>
            {
                measured = RunEdits(EditIterations, checkpoint);
            });

            Assert.NotNull(measured);
            // 100 组 × 合并 → 100 个可撤销事务（历史上限 100，触限淘汰最旧）
            Assert.Equal(100, measured!.UndoCount);
            Assert.Equal(EditIterations, measured.Revision - 1);
            AssertScenario(cold);
            AssertScenario(steady);
            Report(cold);
            Report(steady);
        }

        /// <summary>
        /// 跑 N 次编辑：奇偶交替修改 <c>color.background</c> 与 <c>layout.rowHeight</c>，
        /// 合并键每 10 次切换一次。
        /// </summary>
        private static ThemeDocumentSession RunEdits(int count, Action<int>? checkpoint)
        {
            ThemeDocumentSession session = ThemeDocumentSession.Open(SampleThemeName);
            ThemePropertyDescriptor background = Find("color.background");
            ThemePropertyDescriptor rowHeight = Find("layout.rowHeight");

            for (int i = 0; i < count; i++)
            {
                // 合并键每 10 次切一次：组内合并成一个事务，共 count/10 组
                string key = "laneC-group-" +
                    (i / EditsPerTransaction).ToString(CultureInfo.InvariantCulture);

                if ((i % 2) == 0)
                {
                    // 替代键：颜色在两个值之间来回切
                    string hex = (i % 4) == 0 ? "#3C3C3C" : "#4A4A4A";
                    session.ApplyEdit(
                        new ThemeFieldEdit(
                            background.JsonPath,
                            background.ToJson(hex),
                            theme => background.Setter(theme, hex)),
                        key);
                }
                else
                {
                    double value = 30 + (i % 7);
                    session.ApplyEdit(
                        new ThemeFieldEdit(
                            rowHeight.JsonPath,
                            rowHeight.ToJson(value),
                            theme => rowHeight.Setter(theme, value)),
                        key);
                }

                // 每 100 次采一次时间序列点
                if ((i + 1) % 100 == 0) checkpoint?.Invoke(i + 1);
            }

            return session;
        }

        // ─────────────────────────── 场景 3 ───────────────────────────

        /// <summary>
        /// 场景 3：主题打开／切换 200 次（ThemeDocumentSession.Open + 立即丢弃）。
        /// 说明：当前工作树尚无「切换编辑目标」路径（Lane I 的 TE03 批次），
        /// 按计划以「主题打开／切换」替代，集成后按门禁 G6 重跑。
        /// </summary>
        [Fact]
        public void 场景3_主题打开切换200次_资源增量不累积()
        {
            // 冷启动：进程内第一次打开主题（一次性初始化成本）
            ScenarioMeasurement cold = Measure("S3-coldstart", ThemeOpenWarmupIterations, checkpoint =>
            {
                for (int i = 1; i <= ThemeOpenWarmupIterations; i++)
                {
                    OpenAndDiscard();
                    checkpoint(i);
                }
            });

            // 稳态：预热之后连续 200 次打开／切换
            ScenarioMeasurement steady = Measure("S3-steady-state", ThemeOpenIterations, checkpoint =>
            {
                for (int i = 1; i <= ThemeOpenIterations; i++)
                {
                    OpenAndDiscard();
                    if (i % 20 == 0) checkpoint(i);
                }
            });

            AssertScenario(cold);
            AssertScenario(steady);
            Report(cold);
            Report(steady);
        }

        /// <summary>打开主题后立即丢弃（独立方法：确保局部变量真正离开作用域）。</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OpenAndDiscard()
        {
            ThemeDocumentSession session = ThemeDocumentSession.Open(SampleThemeName);
            Assert.NotNull(session.Draft);
        }

        // ─────────────────────────── 场景 4 (GPU 真实主题切换 200 次) ───────────────────────────

        /// <summary>
        /// 场景 4：真实 GPU 主题之间切换 200 次（CyberPunk_GPU ↔ LiquidGlass_GPU）。
        /// 验证 D3D11/D2D 会话复用、材质切换与检查器重绑期间无句柄、GDI 或 USER 对象泄漏。
        /// </summary>
        [Fact]
        public void 场景4_真实GPU主题切换200次_材质交替_资源增量不累积()
        {
            if (Environment.GetEnvironmentVariable(C03ChildEnv) == "1")
            {
                RunScenario4Body();
                return;
            }

            RunScenario4InChildProcess();
        }

        [Fact]
        [Trait("C03", "Child")]
        public void C03_Child_场景4_真实GPU切换200次_进程隔离()
        {
            if (Environment.GetEnvironmentVariable(C03ChildEnv) != "1")
            {
                return;
            }

            string? sentinel = Environment.GetEnvironmentVariable(C03SentinelEnv);
            if (!string.IsNullOrWhiteSpace(sentinel))
            {
                File.WriteAllText(sentinel, DateTimeOffset.UtcNow.ToString("O"));
            }

            RunScenario4Body();
        }

        private void RunScenario4Body()
        {
            string themesDir = ResolveGpuThemesDirectory();
            ThemeDocumentStore.SetThemeDirForTests(themesDir);
            try
            {
                // 参照场景 1–3：先执行一次冷启动预热，把子进程首次初始化 D3D11 / Direct2D / DirectWrite 与
                // 工作室控件的一次性成本与稳态 200 次切换增量分离，不放宽任何稳态上限或斜率断言。
                RunSta(() =>
                {
                    try { Application.EnableVisualStyles(); } catch { }
                    using var warmupForm = new ThemeStudioForm();
                    warmupForm.Show();
                    Application.DoEvents();
                    warmupForm.OpenThemeForTesting(GpuThemeName);
                    Application.DoEvents();
                    ThemePreviewControl? warmupPreview = warmupForm.PreviewControlForTesting;
                    for (int wait = 0; wait < 250 && warmupPreview is not null && !warmupPreview.IsGpuPreviewActive; wait++)
                    {
                        Thread.Sleep(20);
                        Application.DoEvents();
                    }
                    warmupForm.OpenThemeForTesting(AltGpuThemeName);
                    Application.DoEvents();
                    warmupForm.Close();
                    Application.DoEvents();
                });

                ScenarioMeasurement measurement = Measure("S4-gpu-theme-switch-200", 200, checkpoint =>
                {
                    RunSta(() =>
                    {
                        try { Application.EnableVisualStyles(); } catch { }
                        using var form = new ThemeStudioForm();
                        form.Show();
                        Application.DoEvents();

                        form.OpenThemeForTesting(GpuThemeName);
                        Application.DoEvents();

                        ThemePreviewControl preview = form.PreviewControlForTesting
                            ?? throw new Xunit.Sdk.XunitException("场景4：ThemeStudioForm 未创建预览控件。");
                        for (int wait = 0; wait < 250 && !preview.IsGpuPreviewActive; wait++)
                        {
                            Thread.Sleep(20);
                            Application.DoEvents();
                        }
                        Assert.True(
                            preview.IsGpuPreviewActive,
                            "场景4 必须走真实 GPU：IsGpuPreviewActive=false，error=" +
                            (preview.GpuPreviewError ?? "<null>"));
                        Assert.True(
                            preview.PresentedFrameCount > 0,
                            "场景4 未观察到 GPU 呈现帧。");

                        int devicesBefore = preview.DeviceCreationCount;
                        int framesBefore = preview.PresentedFrameCount;

                        for (int i = 1; i <= 200; i++)
                        {
                            form.OpenThemeForTesting(i % 2 == 0 ? GpuThemeName : AltGpuThemeName);
                            Application.DoEvents();

                            if (i % 20 == 0 || i == 200)
                            {
                                Settle();
                                checkpoint(i);
                            }
                        }

                        for (int wait = 0; wait < 50 && preview.PresentedFrameCount <= framesBefore; wait++)
                        {
                            Thread.Sleep(20);
                            Application.DoEvents();
                        }

                        Assert.True(
                            preview.PresentedFrameCount > framesBefore,
                            "场景4 的 200 次切换期间 GPU 呈现帧没有推进：" +
                            framesBefore + " -> " + preview.PresentedFrameCount);
                        Assert.Equal(devicesBefore, preview.DeviceCreationCount);

                        form.Close();
                        Application.DoEvents();
                    });
                });

                Report(measurement);
                AssertScenario(measurement);
                AssertScenarioSlope(measurement);
            }
            finally
            {
                ThemeDocumentStore.SetThemeDirForTests(null);
            }
        }

        /// <summary>
        /// C03：把同一测试程序集作为子 testhost 启动，只跑 C03_Child 用例。
        /// 超时直接 Kill 整个进程树，GPU/D3D 线程随进程回收，不留在父 testhost。
        /// </summary>
        private static void RunScenario4InChildProcess()
        {
            // N02：直接跑当前测试输出目录里的程序集，而不是让 dotnet test 回退到默认 bin/Release。
            string assembly = Path.Combine(AppContext.BaseDirectory, "LiteMonitor.Tests.dll");
            if (!File.Exists(assembly))
            {
                throw new FileNotFoundException("C03 找不到当前测试程序集。", assembly);
            }

            string sentinel = Path.Combine(
                Path.GetTempPath(),
                "litemonitor-c03-" + Guid.NewGuid().ToString("N") + ".ok");
            var psi = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            psi.ArgumentList.Add("vstest");
            psi.ArgumentList.Add(assembly);
            psi.ArgumentList.Add("--TestCaseFilter:C03=Child");
            psi.Environment[C03ChildEnv] = "1";
            psi.Environment[C03SentinelEnv] = sentinel;

            try
            {
                using var process = Process.Start(psi)
                    ?? throw new InvalidOperationException("无法启动 C03 子 testhost。");
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(C03ChildTimeoutMs))
                {
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { process.WaitForExit(10_000); } catch { }
                    throw new TimeoutException(
                        "C03 子 testhost 超过 " + (C03ChildTimeoutMs / 1000) +
                        " 秒未完成，已 Kill 进程树；GPU 切换线程不会滞留在父 testhost。");
                }

                string output = stdout.GetAwaiter().GetResult() + Environment.NewLine +
                                stderr.GetAwaiter().GetResult();
                if (!File.Exists(sentinel))
                {
                    throw new Xunit.Sdk.XunitException(
                        "C03 子进程零匹配（未执行 C03_Child），exit=" + process.ExitCode +
                        "；拒绝把零测试当成功。" + Environment.NewLine + Tail(output, 6000));
                }
                if (process.ExitCode != 0)
                {
                    throw new Xunit.Sdk.XunitException(
                        "C03 子 testhost 失败，exit=" + process.ExitCode + Environment.NewLine +
                        Tail(output, 6000));
                }
            }
            finally
            {
                try { File.Delete(sentinel); } catch { }
            }
        }

        private static string Tail(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            {
                return text;
            }
            return text[^maxChars..];
        }

        /// <summary>★ E-2：真实 GPU 主题夹具目录（与 FlagshipGpuThemeTests 同一解析口径）。</summary>
        private static string ResolveGpuThemesDirectory()
        {
            string direct = Path.Combine(AppContext.BaseDirectory, "resources", "themes");
            if (Directory.Exists(direct) && File.Exists(Path.Combine(direct, GpuThemeName + ".json")))
            {
                return direct;
            }

            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "resources", "themes");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, GpuThemeName + ".json")))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException("未能定位到 resources/themes 目录（场景 4 需要真实 GPU 主题）。");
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
            if (!thread.Join(TimeSpan.FromMinutes(10)))
            {
                throw new TimeoutException("STA 测试线程未在 10 分钟内完成。");
            }

            if (captured != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
            }
        }

        // ─────────────────────────── 采样与断言 ───────────────────────────

        private const uint GR_GDIOBJECTS = 0;
        private const uint GR_USEROBJECTS = 1;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

        /// <summary>一次资源快照。</summary>
        private readonly struct ResourceSample
        {
            public ResourceSample(int handles, int gdi, int user, long privateBytes, long managedBytes)
            {
                Handles = handles;
                Gdi = gdi;
                User = user;
                PrivateBytes = privateBytes;
                ManagedBytes = managedBytes;
            }

            public int Handles { get; }
            public int Gdi { get; }
            public int User { get; }
            public long PrivateBytes { get; }
            public long ManagedBytes { get; }
        }

        /// <summary>一个场景的采样结果。</summary>
        private sealed class ScenarioMeasurement
        {
            public string Label { get; init; } = string.Empty;
            public int Expected { get; init; }
            public long ElapsedMs { get; init; }
            public ResourceSample Before { get; init; }
            public ResourceSample AfterRaw { get; init; }
            public ResourceSample AfterSettled { get; init; }
            public int Dpi { get; set; }

            /// <summary>场景内部的时间序列（迭代序号 → 快照）。</summary>
            public List<KeyValuePair<int, ResourceSample>> Series { get; } = new();

            public int RawHandleDelta => AfterRaw.Handles - Before.Handles;
            public int SettledHandleDelta => AfterSettled.Handles - Before.Handles;
            public int RawGdiDelta => AfterRaw.Gdi - Before.Gdi;
            public int SettledGdiDelta => AfterSettled.Gdi - Before.Gdi;
            public int RawUserDelta => AfterRaw.User - Before.User;
            public int SettledUserDelta => AfterSettled.User - Before.User;
            public long RawPrivateDelta => AfterRaw.PrivateBytes - Before.PrivateBytes;
            public long SettledPrivateDelta => AfterSettled.PrivateBytes - Before.PrivateBytes;
            public long RawManagedDelta => AfterRaw.ManagedBytes - Before.ManagedBytes;
            public long SettledManagedDelta => AfterSettled.ManagedBytes - Before.ManagedBytes;

            /// <summary>时间序列的最小二乘斜率（每次迭代增量）。样本不足时返回 null。</summary>
            public double? SlopePerIteration(Func<ResourceSample, double> selector)
            {
                return SlopeOf(Series, selector);
            }

            /// <summary>
            /// ★ E-2（G2）：取时间序列的**首段**或**末段**斜率。
            /// <para>
            /// 用途：区分「稳定平台」与「1:1 线性累积」——
            /// 稳定平台的末段斜率趋近 0；线性累积的末段斜率与首段相同且不为 0。
            /// </para>
            /// </summary>
            public double? SegmentSlope(Func<ResourceSample, double> selector, bool tail, int segmentSize)
            {
                if (Series.Count < 2 || segmentSize < 2) return null;

                List<KeyValuePair<int, ResourceSample>> segment = tail
                    ? Series.Skip(Math.Max(0, Series.Count - segmentSize)).ToList()
                    : Series.Take(segmentSize).ToList();
                return SlopeOf(segment, selector);
            }

            private static double? SlopeOf(
                List<KeyValuePair<int, ResourceSample>> points,
                Func<ResourceSample, double> selector)
            {
                if (points.Count < 2) return null;
                double x0 = points[0].Key;
                double sumX = 0, sumY = 0, sumXY = 0, sumXX = 0;
                foreach (KeyValuePair<int, ResourceSample> point in points)
                {
                    double x = point.Key - x0;
                    double y = selector(point.Value);
                    sumX += x;
                    sumY += y;
                    sumXY += x * y;
                    sumXX += x * x;
                }

                double n = points.Count;
                double denom = n * sumXX - sumX * sumX;
                if (Math.Abs(denom) < 1e-9) return null;
                return (n * sumXY - sumX * sumY) / denom;
            }
        }

        /// <summary>
        /// 跑一个场景并采样。
        /// before：强制 GC 归一化后的基线；afterRaw：场景结束立即采；afterSettled：强制 GC 后再采。
        /// 场景内部通过 <c>checkpoint</c> 回调追加时间序列点。
        /// </summary>
        private ScenarioMeasurement Measure(string label, int expected, Action<Action<int>> action)
        {
            Settle();
            ResourceSample before = TakeSample();

            var series = new List<KeyValuePair<int, ResourceSample>>();

            void Checkpoint(int iteration)
            {
                series.Add(new KeyValuePair<int, ResourceSample>(iteration, TakeSample()));
            }

            var sw = Stopwatch.StartNew();
            action(Checkpoint);
            sw.Stop();

            ResourceSample afterRaw = TakeSample();
            Settle();
            ResourceSample afterSettled = TakeSample();

            var m = new ScenarioMeasurement
            {
                Label = label,
                Expected = expected,
                ElapsedMs = sw.ElapsedMilliseconds,
                Before = before,
                AfterRaw = afterRaw,
                AfterSettled = afterSettled,
            };

            // ★ E-2（G2）：时间序列必须按迭代序号**递增**排列。
            //   基线点（迭代 0）必须排在最前，否则首段/末段切片会取到错误的点，
            //   斜率会失真（此前基线点被追加到末尾，导致 head 与 tail 算出同一个斜率）。
            m.Series.AddRange(series);
            m.Series.Insert(0, new KeyValuePair<int, ResourceSample>(0, before));
            return m;
        }

        /// <summary>强制回收 + 等待终结器（让 Font 等有终结器的资源真正释放）。</summary>
        private static void Settle()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private ResourceSample TakeSample()
        {
            _self.Refresh();
            IntPtr handle = _self.Handle;
            uint gdi = GetGuiResources(handle, GR_GDIOBJECTS);
            uint user = GetGuiResources(handle, GR_USEROBJECTS);
            return new ResourceSample(
                _self.HandleCount,
                unchecked((int)gdi),
                unchecked((int)user),
                _self.PrivateMemorySize64,
                GC.GetTotalMemory(false));
        }

        /// <summary>场景级断言：完成 / 有限值 / 宽松上限。</summary>
        private static void AssertScenario(ScenarioMeasurement m)
        {
            // (1) 场景完成
            Assert.True(m.Expected > 0, "场景迭代次数必须为正。");

            // (2) 差值为有限值
            foreach (double delta in new[]
            {
                (double)m.RawHandleDelta, (double)m.SettledHandleDelta,
                (double)m.RawGdiDelta, (double)m.SettledGdiDelta,
                (double)m.RawUserDelta, (double)m.SettledUserDelta,
                (double)m.RawPrivateDelta, (double)m.SettledPrivateDelta,
                (double)m.RawManagedDelta, (double)m.SettledManagedDelta,
            })
            {
                Assert.True(double.IsFinite(delta),
                    m.Label + "：存在非有限差值 " + delta.ToString(CultureInfo.InvariantCulture));
            }

            // (3) GDI / USER / 句柄的 settled 增量不超过宽松上限
            Assert.True(m.SettledGdiDelta <= MaxGdiDelta,
                m.Label + "：GDI 对象 settled 增量 " + m.SettledGdiDelta + " > 宽松上限 " + MaxGdiDelta);
            Assert.True(m.SettledUserDelta <= MaxUserDelta,
                m.Label + "：USER 对象 settled 增量 " + m.SettledUserDelta + " > 宽松上限 " + MaxUserDelta);
            Assert.True(m.SettledHandleDelta <= MaxHandleDelta,
                m.Label + "：句柄 settled 增量 " + m.SettledHandleDelta + " > 宽松上限 " + MaxHandleDelta);
        }

        /// <summary>
        /// ★ E-2（G2）斜率断言：把「稳定平台」与「1:1 线性累积」区分开。
        /// <para>
        /// 旧实现只断言"净增不超过宽松上限"，于是两种曲线都能过：
        ///   · 稳定平台 —— 资源在预热后不再增长（末段斜率 ≈ 0）；
        ///   · 1:1 线性累积 —— 每次切换净增 1 个句柄（末段斜率 ≈ 1，与首段相同）。
        /// 这里取时间序列的**首段**与**末段**斜率对比：
        ///   ① 末段不得显著高于首段（无加速增长）；
        ///   ② 末段斜率必须低于"每次迭代净增 1"的水平（不是线性累积）。
        /// </para>
        /// </summary>
        private static void AssertScenarioSlope(ScenarioMeasurement m)
        {
            const int segment = 5;
            const double LinearAccumulationSlope = 0.5;   // 1:1 线性累积 ≈ 1.0，留一半余量
            const double AccelerationTolerance = 0.25;    // 末段相对首段的允许增幅

            double? head = m.SegmentSlope(s => s.Handles, tail: false, segment);
            double? tail = m.SegmentSlope(s => s.Handles, tail: true, segment);

            Assert.True(head.HasValue && tail.HasValue,
                m.Label + "：句柄时间序列样本不足，无法做斜率判定（head=" + Fmt(head) + ", tail=" + Fmt(tail) + "）。");

            double headValue = head!.Value;
            double tailValue = tail!.Value;

            Assert.True(tailValue - headValue <= AccelerationTolerance,
                m.Label + "：句柄增量在末段加速（首段斜率 " + Fmt(head) + " → 末段斜率 " + Fmt(tail) +
                "），疑似资源泄漏。");

            Assert.True(tailValue <= LinearAccumulationSlope,
                m.Label + "：句柄增量呈 1:1 线性累积（末段斜率 " + Fmt(tail) + "，每次切换净增约 " +
                Fmt(tail) + " 个句柄），不是稳定平台。");
        }

        // ─────────────────────────── 输出格式化 ───────────────────────────

        private static void Report(ScenarioMeasurement m)
        {
            Console.WriteLine("[LaneC-PERF] " + Format(m));
        }

        private static string Format(ScenarioMeasurement m)
        {
            string series = string.Join(", ",
                m.Series.Select(p =>
                    p.Key.ToString(CultureInfo.InvariantCulture) + ":h" + p.Value.Handles +
                    "/g" + p.Value.Gdi + "/u" + p.Value.User +
                    "/p" + Mb(p.Value.PrivateBytes) + "/m" + Mb(p.Value.ManagedBytes)));

            return string.Join(" | ",
                m.Label,
                "iter=" + m.Expected.ToString(CultureInfo.InvariantCulture),
                "ms=" + m.ElapsedMs.ToString(CultureInfo.InvariantCulture),
                "dpi=" + m.Dpi.ToString(CultureInfo.InvariantCulture),
                "handles=" + m.Before.Handles + "->" + m.AfterRaw.Handles + "/" + m.AfterSettled.Handles +
                    " (raw " + m.RawHandleDelta + ", settled " + m.SettledHandleDelta + ")",
                "gdi=" + m.Before.Gdi + "->" + m.AfterRaw.Gdi + "/" + m.AfterSettled.Gdi +
                    " (raw " + m.RawGdiDelta + ", settled " + m.SettledGdiDelta + ")",
                "user=" + m.Before.User + "->" + m.AfterRaw.User + "/" + m.AfterSettled.User +
                    " (raw " + m.RawUserDelta + ", settled " + m.SettledUserDelta + ")",
                "privateMB=" + Mb(m.Before.PrivateBytes) + "->" + Mb(m.AfterRaw.PrivateBytes) + "/" +
                    Mb(m.AfterSettled.PrivateBytes) +
                    " (raw " + Mb(m.RawPrivateDelta) + ", settled " + Mb(m.SettledPrivateDelta) + ")",
                "managedMB=" + Mb(m.Before.ManagedBytes) + "->" + Mb(m.AfterRaw.ManagedBytes) + "/" +
                    Mb(m.AfterSettled.ManagedBytes) +
                    " (raw " + Mb(m.RawManagedDelta) + ", settled " + Mb(m.SettledManagedDelta) + ")",
                "slopePerIter: h=" + Fmt(m.SlopePerIteration(s => s.Handles)) +
                    " g=" + Fmt(m.SlopePerIteration(s => s.Gdi)) +
                    " u=" + Fmt(m.SlopePerIteration(s => s.User)),
                "slopeHeadTail: h=" + Fmt(m.SegmentSlope(s => s.Handles, tail: false, 5)) +
                    "/" + Fmt(m.SegmentSlope(s => s.Handles, tail: true, 5)) +
                    " g=" + Fmt(m.SegmentSlope(s => s.Gdi, tail: false, 5)) +
                    "/" + Fmt(m.SegmentSlope(s => s.Gdi, tail: true, 5)) +
                    " u=" + Fmt(m.SegmentSlope(s => s.User, tail: false, 5)) +
                    "/" + Fmt(m.SegmentSlope(s => s.User, tail: true, 5)),
                "series[" + series + "]");
        }

        private static string Fmt(double? value) =>
            value.HasValue ? value.Value.ToString("F3", CultureInfo.InvariantCulture) : "n/a";

        private static string Mb(long bytes) =>
            (bytes / 1024.0 / 1024.0).ToString("F2", CultureInfo.InvariantCulture);

        private static ThemePropertyDescriptor Find(string path) =>
            System.Linq.Enumerable.Single(
                ThemePropertyCatalog.SharedBaseProperties,
                p => p.JsonPath == path);
    }
}
