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
    public void LegacyBlockIsRejectedWithoutTouchingDisk()
    {
        string name = "存量带块";
        string path = Path.Combine(_dir, name + ".json");
        File.WriteAllText(path, LegacyBlockJson, new System.Text.UTF8Encoding(false));
        string before = File.ReadAllText(path);

        Assert.Throws<System.IO.InvalidDataException>(
            () => ThemeDocumentSession.FromSourceBytes(name, path, File.ReadAllBytes(path)));

        Assert.Equal(before, File.ReadAllText(path));
    }

    [Theory]
    [InlineData("""{"version":3,"name":"缺块","layout":{"rowHeight":40}}""")]
    [InlineData("""{"version":3,"name":"拼写错误","rendering":{"version":1,"backend":"gup","material":"cyber_punk","parameters":{"primaryCut":14}}}""")]
    [InlineData("""{"version":3,"name":"缺字段","rendering":{"version":1,"material":"cyber_punk"}}""")]
    [InlineData("""{"version":3,"name":"类型错误","rendering":{"version":1,"backend":7,"material":"cyber_punk"}}""")]
    [InlineData("""{"version":3,"name":"存量错配","rendering":{"version":1,"backend":"legacy","material":"liquid_glass"}}""")]
    public void NonGpuThemeIsRejectedWithoutTouchingDisk(string json)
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
    public void GpuThemeOpensAndKeepsUnknownRenderingKeys()
    {
        const string json = """
            {
              "version": 5,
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

        Assert.True(session.Save().Success);
        using JsonDocument saved = JsonDocument.Parse(
            File.ReadAllText(Path.Combine(_dir, "GPU主题.json")));
        JsonElement rendering = saved.RootElement.GetProperty("rendering");

        // 历史扩展键原样保留。
        Assert.True(rendering.TryGetProperty("fallback", out _));
        Assert.True(rendering.TryGetProperty("fallbackStyle", out _));
    }

    [Fact]
    public void RenderingNullClassifiesAsUnsupportedAndIsRejected()
    {
        const string json = """{ "version": 3, "name": "空块", "rendering": null }""";

        Assert.Equal(
            LiteMonitor.Rendering.Configuration.ThemeKind.Unsupported,
            LiteMonitor.Rendering.Configuration.ThemeKindClassifier.FromJsonNode(JsonNode.Parse(json)));
        Assert.Throws<System.IO.InvalidDataException>(() => Open("空块", json));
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
    public void CleanRestorePassesTheGpuGate()
    {
        const string gpuJson = """
            {
              "version": 5,
              "name": "恢复GPU",
              "color": { "background": "#101820" },
              "rendering": {
                "version": 1,
                "backend": "gpu",
                "material": "liquid_glass",
                "parameters": { "liveBackground": false }
              }
            }
            """;
        ThemeDocumentSession session = Open("恢复GPU", gpuJson);
        ThemeDraftSnapshot snapshot = session.CaptureSnapshot();

        var (restored, conflict) = ThemeDocumentSession.Restore(snapshot);

        Assert.False(conflict);
        Assert.True(restored.Draft.Rendering?.IsGpuRequested);
    }

    [Fact]
    public void ConflictCopyRestorePassesTheGpuGate()
    {
        const string gpuJson = """
            {
              "version": 5,
              "name": "冲突GPU",
              "color": { "background": "#101820" },
              "rendering": {
                "version": 1,
                "backend": "gpu",
                "material": "liquid_glass",
                "parameters": { "liveBackground": false }
              }
            }
            """;
        ThemeDocumentSession session = Open("冲突GPU", gpuJson);
        ThemeDraftSnapshot snapshot = session.CaptureSnapshot();

        File.WriteAllText(
            Path.Combine(_dir, "冲突GPU.json"),
            gpuJson.Replace("#101820", "#203040"),
            new System.Text.UTF8Encoding(false));

        var (copy, conflict) = ThemeDocumentSession.Restore(snapshot);

        Assert.True(conflict);
        Assert.True(copy.IsRecoveredCopy);
        Assert.True(copy.Draft.Rendering?.IsGpuRequested);
    }

    [Fact]
    public void RestoreRejectsNonGpuRecoverySnapshot()
    {
        string path = Path.Combine(_dir, "旧草稿.json");
        File.WriteAllText(path, LegacyBlockJson, new System.Text.UTF8Encoding(false));
        byte[] sourceBytes = File.ReadAllBytes(path);
        var snapshot = new ThemeDraftSnapshot
        {
            ThemeName = "旧草稿",
            SourcePath = path,
            SourceSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sourceBytes)).ToLowerInvariant(),
            Revision = 2,
            SavedRevision = 1,
            DraftConfig = new LiteMonitor.src.Core.Theme { Name = "旧草稿" }
        };

        Assert.Throws<System.IO.InvalidDataException>(() => ThemeDocumentSession.Restore(snapshot));
    }

}
