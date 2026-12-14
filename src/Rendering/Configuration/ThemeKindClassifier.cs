using System.Text.Json.Nodes;
using LiteMonitor.src.Core;

namespace LiteMonitor.Rendering.Configuration;

public enum ThemeKind
{
    Unsupported = 0,
    Gpu = 1
}

/// <summary>
/// 主题类型的唯一判定入口：JSON 含 <c>rendering</c> 块且 <c>backend == "gpu"</c> 为 GPU 主题，
/// 否则为不支持的主题。菜单、工作室、导出与市场校验都调用本类。
/// <para>JSON 原文分类（<see cref="FromJsonNode"/>）与反序列化后分类（<see cref="FromTheme"/>）
/// 必须一致。</para>
/// </summary>
public static class ThemeKindClassifier
{
    public static bool IsGpu(JsonNode? root) => FromJsonNode(root) == ThemeKind.Gpu;

    public static bool IsGpu(Theme theme) => FromTheme(theme) == ThemeKind.Gpu;

    public static ThemeKind FromJsonNode(JsonNode? root)
    {
        if (!TryGetProperty(root as JsonObject, "rendering", out JsonNode? renderingNode) ||
            renderingNode is not JsonObject rendering)
        {
            return ThemeKind.Unsupported;
        }

        if (!TryGetProperty(rendering, "backend", out JsonNode? backendNode) ||
            backendNode is not JsonValue backendValue ||
            backendValue.GetValueKind() != System.Text.Json.JsonValueKind.String ||
            backendValue.TryGetValue<string>(out string? backend) is false)
        {
            return ThemeKind.Unsupported;
        }

        return string.Equals(
            backend?.Trim(),
            ThemeRenderingConfig.GpuBackend,
            StringComparison.OrdinalIgnoreCase)
            ? ThemeKind.Gpu
            : ThemeKind.Unsupported;
    }

    /// <summary>大小写不敏感取属性（与主题解析器口径一致）。</summary>
    public static bool TryGetProperty(JsonObject? obj, string name, out JsonNode? value)
    {
        foreach (KeyValuePair<string, JsonNode?> pair in obj ?? new JsonObject())
        {
            if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                value = pair.Value;
                return true;
            }
        }

        value = null;
        return false;
    }

    public static ThemeKind FromTheme(Theme theme)
    {
        ArgumentNullException.ThrowIfNull(theme);
        return theme.Rendering is { } rendering && rendering.IsGpuRequested
            ? ThemeKind.Gpu
            : ThemeKind.Unsupported;
    }
}
