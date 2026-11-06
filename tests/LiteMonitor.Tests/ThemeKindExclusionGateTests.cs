using System.Text.Json;
using System.Text.Json.Nodes;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests;

/// <summary>
/// 主题类型互斥闸（方案二）：rendering 块存在 ⇒ backend 必须为 gpu。
/// <para>窄口径容错：仅存量 legacy/legacy 形态按经典加载并在保存时剥离该段
/// （剥离会删除段内未知键——这是未知键保留规则的显式例外，由往返测试锁定）；
/// 其余非法形态拒绝打开且不改写磁盘数据。</para>
/// </summary>
public sealed class ThemeKindExclusionGateTests : IDisposable
{
    private readonly string _dir;

    public ThemeKindExclusionGateTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "litemonitor-kindgate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        ThemeDocumentStore.SetThemeDirForTests(_dir);
    }

    public void Dispose()
    {
        ThemeDocumentStore.SetThemeDirForTests(null);
        ThemeDocumentStore.ResetRecoveryDir();
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private ThemeDocumentSession Open(string name, string json)
    {
        string path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        return ThemeDocumentSession.FromSourceBytes(name, path, File.ReadAllBytes(path));
    }

    private const string LegacyBlockJson = """
        {
          "version": 3,
          "name": "存量带块",
          "layout": { "rowHeight": 40 },
          "color": { "background": "#3C3C3C", "futureKey": { "nested": [1, 2] } },
          "x-unknown": { "deep": true },
          "rendering": {
            "version": 1,
            "backend": "legacy",
            "material": "legacy",
            "note-inside-block": "kept-until-strip"
          }
        }
        """;

    [Fact]
    public void LegacyBlockIsToleratedAsClassicAndStrippedOnSave()
    {
        ThemeDocumentSession session = Open("存量带块", LegacyBlockJson);

        Assert.True(session.HasClassicRenderingStrip);

        var result = session.Save();
        Assert.True(result.Success, result.Error);
        Assert.Contains(
            ThemeDocumentSession.ClassicRenderingBlockDiagnostic,
            result.Diagnostics);

        using JsonDocument saved = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(_dir, "存量带块.json")));

        // 容错段被剥离……
        Assert.False(saved.RootElement.TryGetProperty("rendering", out _));
        // ……而主题其它位置的未知键原样保留（剥离是唯一例外）。
        Assert.True(saved.RootElement.TryGetProperty("x-unknown", out _));
        Assert.True(saved.RootElement.GetProperty("color").TryGetProperty("futureKey", out _));
    }

    [Theory]
    [InlineData("""{"version":3,"name":"拼写错误","rendering":{"version":1,"backend":"gup","material":"cyber_punk","parameters":{"primaryCut":14}}}""")]
    [InlineData("""{"version":3,"name":"缺字段","rendering":{"version":1,"material":"cyber_punk"}}""")]
    [InlineData("""{"version":3,"name":"类型错误","rendering":{"version":1,"backend":7,"material":"cyber_punk"}}""")]
    public void NonLegacyNonGpuBackendIsRejectedWithoutTouchingDisk(string json)
    {
        string name = "非法块";
        string path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, json, new System.Text.UTF8Encoding(false));
        string before = File.ReadAllText(path);

        Assert.Throws<System.IO.InvalidDataException>(
            () => ThemeDocumentSession.FromSourceBytes(name, path, File.ReadAllBytes(path)));

        // 拒绝打开不得改写用户数据。
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public void GpuThemeOpensWithoutStripAndKeepsUnknownRenderingKeys()
    {
        const string json = """
            {
              "version": 3,
              "name": "GPU主题",
              "rendering": {
                "version": 1,
                "backend": "gpu",
                "material": "cyber_punk",
                "parameters": { "primaryCut": 14 },
                "fallback": { "backend": "legacy", "material": "legacy" },
                "fallbackStyle": { "background": "#0A1017" }
              }
            }
            """;

        ThemeDocumentSession session = Open("GPU主题", json);

        Assert.False(session.HasClassicRenderingStrip);

        Assert.True(session.Save().Success);
        using JsonDocument saved = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(_dir, "GPU主题.json")));
        JsonElement rendering = saved.RootElement.GetProperty("rendering");

        // 已退出模型的历史字段作为未知扩展键保留（旧主题零迁移）。
        Assert.True(rendering.TryGetProperty("fallback", out _));
        Assert.True(rendering.TryGetProperty("fallbackStyle", out _));
    }

    [Fact]
    public void RenderingNullIsTreatedAsClassic()
    {
        const string json = """{ "version": 3, "name": "空块", "rendering": null }""";

        ThemeDocumentSession session = Open("空块", json);

        Assert.False(session.HasClassicRenderingStrip);
        Assert.Equal(
            LiteMonitor.Rendering.Configuration.ThemeKind.Classic,
            LiteMonitor.Rendering.Configuration.ThemeKindClassifier.FromJsonNode(JsonNode.Parse(json)));
    }

    [Fact]
    public void SaveAsValidatesRenderingWithSameStrengthAsSave()
    {
        const string json = """
            {
              "version": 3,
              "name": "越界GPU",
              "rendering": {
                "version": 1,
                "backend": "gpu",
                "material": "liquid_glass",
                "parameters": { "liveBackground": false, "cornerRadius": 999 }
              }
            }
            """;

        ThemeDocumentSession session = Open("越界GPU", json);

        var save = session.Save();
        var saveAs = session.SaveAs("越界GPU副本");

        Assert.False(save.Success);
        Assert.False(saveAs.Success);
        Assert.Contains("cornerRadius", save.Error, StringComparison.Ordinal);
        Assert.Contains("cornerRadius", saveAs.Error, StringComparison.Ordinal);
        string exportPath = Path.Combine(_dir, "越界GPU-export.json");
        var export = ThemeExportService.ExportJson(session, exportPath);
        Assert.False(export.Success);
        Assert.Contains("cornerRadius", export.Error, StringComparison.Ordinal);
        Assert.False(File.Exists(exportPath));
    }

    [Fact]
    public void CleanRestoreAlsoPassesTheRenderingGate()
    {
        ThemeDocumentSession session = Open("存量带块", LegacyBlockJson);
        ThemeDraftSnapshot snapshot = session.CaptureSnapshot();

        var (restored, conflict) = ThemeDocumentSession.Restore(snapshot);

        Assert.False(conflict);
        Assert.True(restored.HasClassicRenderingStrip);
    }

    [Fact]
    public void ConflictCopyRestoreAlsoPassesTheRenderingGate()
    {
        ThemeDocumentSession session = Open("存量带块", LegacyBlockJson);
        ThemeDraftSnapshot snapshot = session.CaptureSnapshot();

        // 源文件被外部改成不同摘要 ⇒ 走冲突副本分支（草稿成为新源）。
        File.WriteAllText(
            Path.Combine(_dir, "存量带块.json"),
            LegacyBlockJson.Replace("#3C3C3C", "#4C4C4C"),
            new System.Text.UTF8Encoding(false));

        var (copy, conflict) = ThemeDocumentSession.Restore(snapshot);

        Assert.True(conflict);
        Assert.True(copy.IsRecoveredCopy);
        Assert.True(copy.HasClassicRenderingStrip);
    }

    [Fact]
    public void ToleratedLegacyBlockSavesEvenWhenMaterialIsInconsistent()
    {
        // 存量最脏形态：backend=legacy 但 material 不是 legacy。
        // 该段整块不落盘，因此不得因为"即将被删掉的内容"而打死保存。
        const string json = """
        {
          "version": 3,
          "name": "存量错配",
          "layout": { "rowHeight": 40 },
          "color": { "background": "#3C3C3C" },
          "rendering": { "version": 1, "backend": "legacy", "material": "liquid_glass" }
        }
        """;

        ThemeDocumentSession session = Open("存量错配", json);
        Assert.True(session.HasClassicRenderingStrip);

        var result = session.Save();
        Assert.True(result.Success, result.Error);

        using JsonDocument saved = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(_dir, "存量错配.json")));
        Assert.False(saved.RootElement.TryGetProperty("rendering", out _));
    }

}
