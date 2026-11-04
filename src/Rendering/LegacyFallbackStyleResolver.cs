namespace LiteMonitor.Rendering;

/// <summary>
/// GPU 主题"本机不可用"占位呈现的中性配色常量（无主题色相，
/// 正文对比度 ≥ 4.5、次要文字 ≥ 3.0）。占位面板、窗口底色与 Web 快照共用。
/// </summary>
public static class LegacyFallbackStyleResolver
{
    public const string DefaultBackground = "#1E2228";
    public const string DefaultPanelBackground = "#282D35";
    public const string DefaultBorder = "#3C444F";
    public const string DefaultText = "#F2F4F7";
    public const string DefaultMutedText = "#B4BBC4";
    public const string DefaultAccent = "#8FB4D9";
}
