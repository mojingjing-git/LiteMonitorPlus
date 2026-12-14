using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Plugins;

namespace LiteMonitor.Cli;

/// <summary>
/// AI 友好主题设计 CLI 入口：
/// - 全部输出均为单行/规范 JSON（stdout）+ 人类可读摘要（stderr）；
/// - 零 WinForms/Drawing 依赖，与客户端共享同一份 <see cref="ThemeSchemaRegistry"/> /
///   <see cref="ThemeRenderingConfig"/> / <see cref="ThemeMarketValidator"/>；
/// - <c>theme-render</c> 自动调用同仓库无头 GPU 渲染宿主 <c>ThemeRenderHost.exe</c> 完成真 GPU 离屏出图与指标采样。
/// </summary>
internal static class Program
{
    private static readonly JsonSerializerOptions CompactJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    private static readonly JsonSerializerOptions ReadJson = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow
    };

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
                command = "unknown",
                error_code = "unhandled_exception",
                message = ex.Message
            });
            Console.Error.WriteLine($"未处理异常：{ex.Message}");
            return ExitCodes.UnhandledException;
        }
    }

    private static int Run(string[] args)
    {
        if (args.Length == 0)
        {
            return Usage("缺少命令。可用命令：theme-schema, theme-init, theme-validate, theme-inspect, theme-list, theme-render");
        }

        string command = args[0];
        return command switch
        {
            "theme-schema" => RunThemeSchema(args),
            "theme-init" => RunThemeInit(args),
            "theme-validate" => RunThemeValidate(args),
            "theme-inspect" => RunThemeInspect(args),
            "theme-list" => RunThemeList(args),
            "theme-render" => RunThemeRender(args),
            "help" or "--help" or "-h" => PrintHelp(),
            _ => Usage($"未知命令 '{command}'。可用命令：theme-schema, theme-init, theme-validate, theme-inspect, theme-list, theme-render")
        };
    }

    private static int PrintHelp()
    {
        Console.Error.WriteLine("用法：");
        Console.Error.WriteLine("  LiteMonitor.Cli theme-schema [--family=<id>]");
        Console.Error.WriteLine("  LiteMonitor.Cli theme-init --family=<id> --out=<file> [--name=<title>] [--backdrop=<mode>]");
        Console.Error.WriteLine("  LiteMonitor.Cli theme-validate --path=<file> [--route=gpu] [--material=auto|<id>] [--declared-size=<bytes>]");
        Console.Error.WriteLine("  LiteMonitor.Cli theme-inspect --path=<file>");
        Console.Error.WriteLine("  LiteMonitor.Cli theme-list [--dir=<themesDir>]");
        Console.Error.WriteLine("  LiteMonitor.Cli theme-render --path=<file> --out=<png> [--mode=vertical|horizontal] [--backdrop=vibrant|light|dark|wallpaper|procedural|transparent] [--width=<px>] [--height=<px>] [--dpi=96|120|144] [--time=<sec>] [--no-margin]");
        return ExitCodes.Success;
    }

    private static int RunThemeSchema(string[] args)
    {
        ShaderFamily? filter = null;
        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--family=", StringComparison.Ordinal))
            {
                string raw = arg["--family=".Length..];
                if (!ThemeSchemaRegistry.TryParseFamily(raw, out ShaderFamily parsed))
                {
                    return Usage($"未知着色器家族 '{raw}'。");
                }
                filter = parsed;
            }
            else if (arg.Equals("--format=json", StringComparison.OrdinalIgnoreCase))
            {
                // Always emits JSON; accept explicit flag for AI tool compatibility.
            }
            else
            {
                return Usage($"未知参数 '{arg}'");
            }
        }

        JsonObject schema = ThemeSchemaRegistry.BuildSchemaDocument(filter);
        JsonObject envelope = new()
        {
            ["ok"] = true,
            ["command"] = "theme-schema",
            ["schema"] = schema
        };
        Console.Out.WriteLine(envelope.ToJsonString(CompactJson));
        Console.Error.WriteLine($"已导出主题 Schema（families={schema["families"]?.AsArray().Count ?? 0}, parameters={schema["parameters"]?.AsArray().Count ?? 0}）。");
        return ExitCodes.Success;
    }

    private static int RunThemeInit(string[] args)
    {
        string? familyRaw = null;
        string? outPath = null;
        string? name = null;
        BackdropSourceMode? backdrop = null;

        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg.StartsWith("--family=", StringComparison.Ordinal))
                familyRaw = arg["--family=".Length..];
            else if (arg.StartsWith("--out=", StringComparison.Ordinal))
                outPath = arg["--out=".Length..];
            else if (arg.StartsWith("--name=", StringComparison.Ordinal))
                name = arg["--name=".Length..];
            else if (arg.StartsWith("--backdrop=", StringComparison.Ordinal))
            {
                string rawBg = arg["--backdrop=".Length..];
                if (!ThemeSchemaRegistry.TryParseBackdropMode(rawBg, out BackdropSourceMode parsedBg))
                {
                    return Usage($"无效 --backdrop '{rawBg}'（可选 none/procedural/wallpaper/live）。");
                }
                backdrop = parsedBg;
            }
            else if (arg.Equals("--format=json", StringComparison.OrdinalIgnoreCase))
            {
                // Always emits JSON; accept explicit flag for AI tool compatibility.
            }
            else
            {
                return Usage($"未知参数 '{arg}'");
            }
        }

        if (string.IsNullOrWhiteSpace(familyRaw) || !ThemeSchemaRegistry.TryParseFamily(familyRaw, out ShaderFamily family))
        {
            return Usage("缺少或无效 --family=<liquid_glass|cyber_hud|vapor_synth|nixie_brass|crt_terminal|frosted_minimal>");
        }

        if (string.IsNullOrWhiteSpace(outPath))
        {
            return Usage("缺少 --out=<file>");
        }

        JsonObject scaffold = ThemeSchemaRegistry.BuildScaffoldTheme(
            family,
            name ?? Path.GetFileNameWithoutExtension(outPath),
            backdrop);
        string text = scaffold.ToJsonString(PrettyJson) + "\n";

        string? dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        WriteJson(new
        {
            ok = true,
            command = "theme-init",
            family = ThemeSchemaRegistry.ToFamilyId(family),
            output = Path.GetFullPath(outPath),
            bytes = Encoding.UTF8.GetByteCount(text)
        });
        Console.Error.WriteLine($"已生成主题模板：{outPath}");
        return ExitCodes.Success;
    }

    private static int RunThemeValidate(string[] args)
    {
        string? path = null;
        string route = "gpu";
        string material = "auto";
        int? declaredSize = null;

        for (int i = 1; i < args.Length; i++)
        {
            string argument = args[i];
            if (argument.StartsWith("--path=", StringComparison.Ordinal))
                path = argument["--path=".Length..];
            else if (argument.StartsWith("--route=", StringComparison.Ordinal))
                route = argument["--route=".Length..];
            else if (argument.StartsWith("--material=", StringComparison.Ordinal))
                material = argument["--material=".Length..];
            else if (argument.StartsWith("--declared-size=", StringComparison.Ordinal))
            {
                if (!int.TryParse(argument["--declared-size=".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    return Usage($"--declared-size 需要整数，收到 '{argument}'");
                }
                declaredSize = parsed;
            }
            else
            {
                return Usage($"未知参数 '{argument}'");
            }
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            return Usage("缺少 --path=<file>");
        }

        if (!File.Exists(path))
        {
            WriteJson(new
            {
                ok = false,
                command = "theme-validate",
                path,
                error_code = "file_not_found",
                message = "主题文件不存在"
            });
            Console.Error.WriteLine($"主题文件不存在：{path}");
            return ExitCodes.EnvironmentUnavailable;
        }

        ThemeMarketValidationResult result = ThemeMarketValidator.ValidateFile(path, route, material, declaredSize);

        string? resolvedFamily = null;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
            if (doc.RootElement.TryGetProperty("rendering", out JsonElement rendEl))
            {
                ThemeRenderingConfig? cfg = JsonSerializer.Deserialize<ThemeRenderingConfig>(rendEl.GetRawText(), ReadJson);
                if (cfg is not null && ThemeSchemaRegistry.TryResolveFamily(cfg, out ShaderFamily fam))
                {
                    resolvedFamily = ThemeSchemaRegistry.ToFamilyId(fam);
                }
            }
        }
        catch { }

        WriteJson(new
        {
            ok = result.IsValid,
            command = "theme-validate",
            path,
            route,
            material,
            family = resolvedFamily,
            error_code = result.ErrorCode,
            message = result.Message
        });

        Console.Error.WriteLine(result.IsValid
            ? $"主题校验通过：{path}（family={resolvedFamily ?? "?"}）"
            : $"主题校验失败（{result.ErrorCode}）：{path}");

        return result.IsValid ? ExitCodes.Success : ExitCodes.ValidationFailed;
    }

    private static int RunThemeInspect(string[] args)
    {
        string? path = null;
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith("--path=", StringComparison.Ordinal))
                path = args[i]["--path=".Length..];
            else
                return Usage($"未知参数 '{args[i]}'");
        }

        if (string.IsNullOrWhiteSpace(path)) return Usage("缺少 --path=<file>");
        if (!File.Exists(path))
        {
            WriteJson(new { ok = false, command = "theme-inspect", path, error_code = "file_not_found", message = "主题文件不存在" });
            return ExitCodes.EnvironmentUnavailable;
        }

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement root = doc.RootElement;
        string themeName = root.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
            ? n.GetString() ?? Path.GetFileNameWithoutExtension(path)
            : Path.GetFileNameWithoutExtension(path);

        ThemeRenderingConfig? cfg = root.TryGetProperty("rendering", out JsonElement r)
            ? JsonSerializer.Deserialize<ThemeRenderingConfig>(r.GetRawText(), ReadJson)
            : null;
        if (cfg is null)
        {
            WriteJson(new { ok = false, command = "theme-inspect", path, error_code = "theme_rendering_required", message = "缺少 rendering 对象" });
            return ExitCodes.ValidationFailed;
        }

        IReadOnlyList<string> errors = cfg.Validate();
        ShaderFamily family = cfg.ResolveFamily();
        BackdropSourceMode backdrop = cfg.ResolveBackdropMode();
        double blurRadius = ReadDoubleParam(cfg.Parameters, "blurRadius", family == ShaderFamily.LiquidGlass ? 12.0 : 0.0);
        double bloomIntensity = ReadDoubleParam(cfg.Parameters, "bloomIntensity", ThemeSchemaRegistry.GetFamilySpec(family).DefaultUsesBloom ? 0.65 : 0.0);
        bool motionEnabled = ReadBoolParam(cfg.Motion, "motionEnabled", ThemeSchemaRegistry.GetFamilySpec(family).DefaultHasContinuousMotion);

        List<string> passes = [];
        if (backdrop != BackdropSourceMode.None) passes.Add("Prep");
        if (backdrop != BackdropSourceMode.None && blurRadius > 0.5 && family is ShaderFamily.LiquidGlass or ShaderFamily.FrostedMinimal) passes.Add("Blur");
        passes.Add("Mat");
        if (bloomIntensity > 0.01) passes.Add("Bloom");
        passes.Add("Post");

        string perfTier = backdrop == BackdropSourceMode.Live
            ? "live-passthrough"
            : (motionEnabled && (backdrop == BackdropSourceMode.Procedural || ReadDoubleParam(cfg.Motion, "scannerPeriodMs", 0) > 0 || family == ShaderFamily.VaporSynth)
                ? "animated-local"
                : "ultra-low-idle");

        WriteJson(new
        {
            ok = errors.Count == 0,
            command = "theme-inspect",
            path = Path.GetFullPath(path),
            name = themeName,
            family = ThemeSchemaRegistry.ToFamilyId(family),
            legacy_material = cfg.EffectiveLegacyMaterial(),
            backdrop_mode = ThemeSchemaRegistry.ToBackdropModeId(backdrop),
            active_passes = string.Join("+", passes),
            performance_profile = perfTier,
            validation_errors = errors
        });
        Console.Error.WriteLine($"{themeName}: family={ThemeSchemaRegistry.ToFamilyId(family)}, backdrop={ThemeSchemaRegistry.ToBackdropModeId(backdrop)}, passes={string.Join("+", passes)}, profile={perfTier}");
        return errors.Count == 0 ? ExitCodes.Success : ExitCodes.ValidationFailed;
    }

    private static int RunThemeList(string[] args)
    {
        string dir = Path.Combine(AppContext.BaseDirectory, "resources", "themes");
        if (!Directory.Exists(dir))
        {
            string repoFallback = Path.Combine(Directory.GetCurrentDirectory(), "resources", "themes");
            if (Directory.Exists(repoFallback)) dir = repoFallback;
        }

        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith("--dir=", StringComparison.Ordinal))
                dir = args[i]["--dir=".Length..];
            else
                return Usage($"未知参数 '{args[i]}'");
        }

        if (!Directory.Exists(dir))
        {
            WriteJson(new { ok = false, command = "theme-list", dir, error_code = "directory_not_found", message = "主题目录不存在" });
            return ExitCodes.EnvironmentUnavailable;
        }

        List<object> items = [];
        foreach (string file in Directory.EnumerateFiles(dir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(file));
                JsonElement root = doc.RootElement;
                string name = root.TryGetProperty("name", out JsonElement n) && n.ValueKind == JsonValueKind.String
                    ? n.GetString() ?? Path.GetFileNameWithoutExtension(file)
                    : Path.GetFileNameWithoutExtension(file);
                ThemeRenderingConfig? cfg = root.TryGetProperty("rendering", out JsonElement r)
                    ? JsonSerializer.Deserialize<ThemeRenderingConfig>(r.GetRawText(), ReadJson)
                    : null;
                string fam = cfg is not null ? ThemeSchemaRegistry.ToFamilyId(cfg.ResolveFamily()) : "invalid";
                string bg = cfg is not null ? ThemeSchemaRegistry.ToBackdropModeId(cfg.ResolveBackdropMode()) : "none";
                bool valid = cfg is not null && cfg.Validate().Count == 0;
                items.Add(new { file = Path.GetFileName(file), name, family = fam, backdrop_mode = bg, valid });
            }
            catch (Exception ex)
            {
                items.Add(new { file = Path.GetFileName(file), name = Path.GetFileNameWithoutExtension(file), family = "error", backdrop_mode = "none", valid = false, error = ex.Message });
            }
        }

        WriteJson(new { ok = true, command = "theme-list", dir = Path.GetFullPath(dir), count = items.Count, themes = items });
        Console.Error.WriteLine($"共发现 {items.Count} 套主题（{dir}）。");
        return ExitCodes.Success;
    }

    private static int RunThemeRender(string[] args)
    {
        string? hostExe = ResolveThemeRenderHostPath();
        if (string.IsNullOrWhiteSpace(hostExe) || !File.Exists(hostExe))
        {
            WriteJson(new
            {
                ok = false,
                command = "theme-render",
                error_code = "render_host_missing",
                message = "未找到 ThemeRenderHost.exe，请先构建 tools/ThemeRenderHost/ThemeRenderHost.csproj。"
            });
            Console.Error.WriteLine("ThemeRenderHost.exe 未构建。");
            return ExitCodes.EnvironmentUnavailable;
        }

        ProcessStartInfo psi = new()
        {
            FileName = hostExe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(hostExe) ?? Environment.CurrentDirectory
        };
        for (int i = 1; i < args.Length; i++)
        {
            psi.ArgumentList.Add(args[i]);
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            WriteJson(new { ok = false, command = "theme-render", error_code = "render_host_launch_failed", message = "无法启动 ThemeRenderHost。" });
            return ExitCodes.EnvironmentUnavailable;
        }

        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (!string.IsNullOrWhiteSpace(stdout))
            Console.Out.Write(stdout);
        if (!string.IsNullOrWhiteSpace(stderr))
            Console.Error.Write(stderr);

        return proc.ExitCode;
    }

    private static string? ResolveThemeRenderHostPath()
    {
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "ThemeRenderHost.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "ThemeRenderHost", "bin", "Release", "net8.0-windows", "ThemeRenderHost.exe"),
            Path.Combine(Directory.GetCurrentDirectory(), "tools", "ThemeRenderHost", "bin", "Debug", "net8.0-windows", "ThemeRenderHost.exe"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "ThemeRenderHost", "bin", "Release", "net8.0-windows", "ThemeRenderHost.exe")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "tools", "ThemeRenderHost", "bin", "Debug", "net8.0-windows", "ThemeRenderHost.exe"))
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static double ReadDoubleParam(Dictionary<string, JsonElement>? bag, string key, double fallback) =>
        bag is not null && bag.TryGetValue(key, out JsonElement val) && val.ValueKind == JsonValueKind.Number && val.TryGetDouble(out double d)
            ? d
            : fallback;

    private static bool ReadBoolParam(Dictionary<string, JsonElement>? bag, string key, bool fallback) =>
        bag is not null && bag.TryGetValue(key, out JsonElement val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? val.GetBoolean()
            : fallback;

    private static int Usage(string message)
    {
        WriteJson(new
        {
            ok = false,
            command = "usage",
            error_code = "invalid_arguments",
            message
        });
        Console.Error.WriteLine(message);
        return ExitCodes.InvalidArguments;
    }

    private static void WriteJson(object payload) =>
        Console.Out.WriteLine(JsonSerializer.Serialize(payload, CompactJson));
}

internal static class ExitCodes
{
    public const int Success = 0;
    public const int ValidationFailed = 1;
    public const int EnvironmentUnavailable = 2;
    public const int InvalidArguments = 64;
    public const int UnhandledException = 70;
}
