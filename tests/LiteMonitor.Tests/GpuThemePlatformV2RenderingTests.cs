using System.Collections.Immutable;
using System.Drawing;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.Rendering.Gpu.Surface;
using LiteMonitor.Rendering.Presentation;
using LiteMonitor.src.Core;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class GpuThemePlatformV2RenderingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(),
        "litemonitor-gpu-platform-v2",
        Guid.NewGuid().ToString("N"));

    public GpuThemePlatformV2RenderingTests()
    {
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Theory]
    [InlineData("LiquidGlass_GPU.json", "liquid_glass", "Prep+Blur+Mat+Post", 40)]
    [InlineData("CyberPunk_GPU.json", "cyber_hud", "Mat+Bloom+Post", 36)]
    [InlineData("VaporSynth_GPU.json", "vapor_synth", "Mat+Bloom+Post", 36)]
    [InlineData("NixieTube_Brass_GPU.json", "nixie_brass", "Mat+Bloom+Post", 36)]
    [InlineData("RetroCRT_Phosphor_GPU.json", "crt_terminal", "Mat+Bloom+Post", 36)]
    [InlineData("FrostedMinimal_Dark.json", "frosted_minimal", "Mat+Post", 18)]
    public void OffscreenThemeRenderer_RendersEveryShaderFamilyWithinLazyPassAndResourceBudget(
        string fileName,
        string expectedFamily,
        string expectedPasses,
        int maxResources)
    {
        string themePath = ResolveThemePath(fileName);
        Theme theme = JsonSerializer.Deserialize<Theme>(
            File.ReadAllText(themePath),
            ThemeManager.CreateSerializerOptions())!;

        string pngPath = Path.Combine(_tempDir, Path.GetFileNameWithoutExtension(fileName) + ".png");
        OffscreenThemeRenderResult result = OffscreenThemeRenderer.RenderToPng(
            new OffscreenThemeRenderRequest(
                Theme: theme,
                OutputPath: pngPath,
                Horizontal: false,
                Dpi: 144,
                Backdrop: fileName.Contains("LiquidGlass", StringComparison.Ordinal) ? "vibrant" : "dark",
                AnimationSeconds: 1.0,
                IncludeOuterMargin: true));

        Assert.True(result.Success, result.Error);
        Assert.Equal(expectedFamily, result.Family);
        Assert.True(File.Exists(pngPath));
        Assert.NotNull(result.Metrics);
        Assert.Equal(expectedPasses, result.Metrics!.ActivePasses);
        Assert.True(result.Metrics.ResourceCount <= maxResources,
            $"{fileName}: expected <= {maxResources} resources, actual {result.Metrics.ResourceCount}.");
        Assert.True(result.Metrics.MeanLuminance > 0.02,
            $"{fileName}: rendered frame appears completely black (mean={result.Metrics.MeanLuminance:F4}).");
    }

    [Fact]
    public void DirectCompositionSurfaceTarget_CreatesAndRendersOnNoRedirectionWindow()
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new DirectCompositionTestForm();
                _ = form.Handle;
                var ledger = new GpuResourceLedger(byteBudget: 512L * 1024 * 1024, resourceBudget: 64);
                var generations = new RenderGenerations(1, 1, 1, 1, 1);
                var settings = MaterialRuntimeSettings.Create(
                    new ThemeRenderingConfig
                    {
                        Backend = ThemeRenderingConfig.GpuBackend,
                        Family = "liquid_glass",
                        Material = ThemeRenderingConfig.LiquidGlassMaterial
                    },
                    MaterialKind.LiquidGlass);

                bool created = GpuSceneRenderer.TryCreate(
                    form.Handle,
                    generations,
                    320,
                    240,
                    MaterialKind.LiquidGlass,
                    ledger,
                    settings,
                    dpi: 96,
                    userScale: 1f,
                    initializationHook: null,
                    out GpuSceneRenderer? renderer,
                    out string? errorCode,
                    out string? errorMessage,
                    surfaceKind: SurfaceTargetKind.DirectComposition);

                Assert.True(created, $"{errorCode}: {errorMessage}");
                using GpuSceneRenderer active = renderer!;
                Assert.Equal(SurfaceTargetKind.DirectComposition, active.SurfaceKind);

                var scene = new SceneSnapshot(
                    RenderingContractVersion.Core,
                    generations,
                    280,
                    200,
                    96,
                    ImmutableArray<SceneGroup>.Empty,
                    ImmutableArray<SceneNotice>.Empty);
                active.Render(
                    scene,
                    generations,
                    new Rectangle(0, 0, 320, 240),
                    TimeSpan.Zero,
                    captureRequested: false,
                    horizontalLayout: false,
                    materialRoot: new Rectangle(20, 20, 280, 200),
                    drawForeground: true,
                    syncInterval: 0);
                Assert.True(active.PresentedFrameCount >= 1);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)));
        if (captured is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
        }
    }

    private sealed class DirectCompositionTestForm : Form
    {
        public DirectCompositionTestForm()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Location = new Point(-30000, -30000);
            Size = new Size(320, 240);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x00200000; // WS_EX_NOREDIRECTIONBITMAP
                return cp;
            }
        }
    }

    private static string ResolveThemePath(string fileName)
    {
        string direct = Path.Combine(AppContext.BaseDirectory, "resources", "themes", fileName);
        if (File.Exists(direct))
        {
            return direct;
        }

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string candidate = Path.Combine(dir.FullName, "resources", "themes", fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }
            dir = dir.Parent;
        }

        throw new FileNotFoundException($"Unable to locate built-in theme '{fileName}'.");
    }
}
