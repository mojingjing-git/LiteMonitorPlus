using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using LiteMonitor.Rendering.Presentation;
using LiteMonitor.src.Core;

namespace LiteMonitor.Tools.ThemeRenderHost;

internal static class Program
{
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly JsonSerializerOptions ThemeReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false
    };

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            return Run(args);
        }
        catch (Exception ex)
        {
            WriteJson(new
            {
                ok = false,
                command = "theme-render",
                error_code = "unhandled_exception",
                message = ex.Message
            });
            Console.Error.WriteLine($"ThemeRenderHost exception: {ex.Message}");
            return 70;
        }
    }

    private static int Run(string[] args)
    {
        string? themePath = null;
        string? outPath = null;
        bool horizontal = false;
        int? width = null;
        int? height = null;
        int dpi = 96;
        string backdrop = "vibrant";
        double animTime = 1.2;
        bool includeMargin = true;

        foreach (string arg in args)
        {
            if (arg.StartsWith("--path=", StringComparison.Ordinal))
                themePath = arg["--path=".Length..];
            else if (arg.StartsWith("--out=", StringComparison.Ordinal))
                outPath = arg["--out=".Length..];
            else if (arg.StartsWith("--mode=", StringComparison.Ordinal))
                horizontal = string.Equals(arg["--mode=".Length..].Trim(), "horizontal", StringComparison.OrdinalIgnoreCase);
            else if (arg.StartsWith("--backdrop=", StringComparison.Ordinal))
                backdrop = arg["--backdrop=".Length..].Trim();
            else if (arg.StartsWith("--width=", StringComparison.Ordinal) &&
                     int.TryParse(arg["--width=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w > 0)
                width = w;
            else if (arg.StartsWith("--height=", StringComparison.Ordinal) &&
                     int.TryParse(arg["--height=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) && h > 0)
                height = h;
            else if (arg.StartsWith("--dpi=", StringComparison.Ordinal) &&
                     int.TryParse(arg["--dpi=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int d) && d >= 96)
                dpi = d;
            else if (arg.StartsWith("--time=", StringComparison.Ordinal) &&
                     double.TryParse(arg["--time=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out double t) && t >= 0)
                animTime = t;
            else if (arg == "--no-margin")
                includeMargin = false;
        }

        if (string.IsNullOrWhiteSpace(themePath) || string.IsNullOrWhiteSpace(outPath))
        {
            WriteJson(new
            {
                ok = false,
                command = "theme-render",
                error_code = "invalid_arguments",
                message = "需要提供 --path=<theme.json> 与 --out=<preview.png>。"
            });
            return 64;
        }

        if (!File.Exists(themePath))
        {
            WriteJson(new
            {
                ok = false,
                command = "theme-render",
                path = themePath,
                error_code = "file_not_found",
                message = "主题文件不存在。"
            });
            return 2;
        }

        // 确保语言包已加载以便 Mock 标题/指标可读
        try
        {
            LanguageManager.Load("en");
        }
        catch { }

        string rawJson = File.ReadAllText(themePath);
        Theme? theme = JsonSerializer.Deserialize<Theme>(rawJson, ThemeReadOptions);
        if (theme is null)
        {
            WriteJson(new
            {
                ok = false,
                command = "theme-render",
                path = themePath,
                error_code = "theme_parse_failed",
                message = "无法解析主题 JSON。"
            });
            return 1;
        }

        OffscreenThemeRenderResult result = OffscreenThemeRenderer.RenderToPng(new OffscreenThemeRenderRequest(
            Theme: theme,
            OutputPath: outPath,
            Horizontal: horizontal,
            WidthPx: width,
            HeightPx: height,
            Dpi: dpi,
            Backdrop: backdrop,
            AnimationSeconds: animTime,
            IncludeOuterMargin: includeMargin));

        WriteJson(new
        {
            ok = result.Success,
            command = "theme-render",
            path = Path.GetFullPath(themePath),
            output = result.OutputPath,
            mode = horizontal ? "horizontal" : "vertical",
            backdrop,
            family = result.Family,
            backdrop_mode = result.BackdropMode,
            elapsed_ms = result.ElapsedMilliseconds,
            error = result.Error,
            metrics = result.Metrics is null ? null : new
            {
                width = result.Metrics.Width,
                height = result.Metrics.Height,
                mean_luminance = Math.Round(result.Metrics.MeanLuminance, 4),
                center_luminance = Math.Round(result.Metrics.CenterLuminance, 4),
                opaque_ratio = Math.Round(result.Metrics.OpaquePixelRatio, 4),
                active_passes = result.Metrics.ActivePasses,
                gpu_pass_ms = result.Metrics.GpuPassMilliseconds is double ms ? Math.Round(ms, 4) : (double?)null,
                resource_count = result.Metrics.ResourceCount,
                resource_bytes = result.Metrics.ResourceBytes
            }
        });

        Console.Error.WriteLine(result.Success
            ? $"Rendered {result.Family} -> {result.OutputPath} ({result.Metrics?.ActivePasses}, {result.ElapsedMilliseconds}ms)"
            : $"Render failed: {result.Error}");

        return result.Success ? 0 : 1;
    }

    private static void WriteJson(object payload) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(payload, JsonOut));
}
