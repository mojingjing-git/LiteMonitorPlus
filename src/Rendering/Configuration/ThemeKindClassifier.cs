using System.Text.Json.Nodes;
using LiteMonitor.src.Core;

namespace LiteMonitor.Rendering.Configuration;

public enum ThemeKind
{
    Classic,
    Gpu
}

/// <summary>
/// 主题类型的唯一判定入口：JSON 含 <c>rendering</c> 块且 <c>backend == "gpu"</c> 为 GPU 主题，
/// 否则为经典主题。工作室副标题、菜单后缀、导出判据与市场快照判据都调用本类，不各自判断。
/// <para>JSON 原文分类（<see cref="FromJsonNode"/>）与反序列化后分类（<see cref="FromTheme"/>）
/// 必须一致——一致性由测试锁定。</para>
/// </summary>
public static class ThemeKindClassifier
{
    public static ThemeKind FromJsonNode(JsonNode? root)
    {
        // 键定位大小写不敏感：解析器用 PropertyNameCaseInsensitive=true，
        // 若这里按 Ordinal 取键，"Rendering"/"Backend" 写法会让两种分类入口分叉。
        if (!TryGetProperty(root as JsonObject, "rendering", out JsonNode? renderingNode) ||
            renderingNode is not JsonObject rendering)
        {
            return ThemeKind.Classic;
        }

        // rendering 为 null 或非对象时按经典处理；backend 与 IsGpuRequested 同为
        // 大小写不敏感精确匹配（trim 后），保证 JSON 分类与反序列化分类一致。
        if (!TryGetProperty(rendering, "backend", out JsonNode? backendNode) ||
            backendNode is not JsonValue backendValue ||
            backendValue.GetValueKind() != System.Text.Json.JsonValueKind.String ||
            backendValue.TryGetValue<string>(out string? backend) is false)
        {
            return ThemeKind.Classic;
        }

        return string.Equals(
            backend?.Trim(),
            ThemeRenderingConfig.GpuBackend,
            StringComparison.OrdinalIgnoreCase)
            ? ThemeKind.Gpu
            : ThemeKind.Classic;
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
            : ThemeKind.Classic;
    }
}
