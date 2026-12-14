using System.Text.Json;
using System.Text.Json.Nodes;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Gpu.Device;
using LiteMonitor.src.Core;
using Xunit;

namespace LiteMonitor.Tests;

public class ThemeKindClassifierTests
{
    private static JsonNode Json(string json) => JsonNode.Parse(json)!;

    private static Theme Deserialize(string json) =>
        JsonSerializer.Deserialize<Theme>(json, ThemeManager.CreateSerializerOptions(writeIndented: false))!;

    [Fact]
    public void JsonWithoutRenderingBlockClassifiesAsUnsupported()
    {
        JsonNode root = Json("""{"name":"t","version":3}""");
        Assert.Equal(ThemeKind.Unsupported, ThemeKindClassifier.FromJsonNode(root));
    }

    [Theory]
    [InlineData("""{"rendering":null}""")]
    [InlineData("""{"rendering":{"backend":"legacy","material":"legacy"}}""")]
    [InlineData("""{"rendering":{"material":"liquid_glass"}}""")]
    [InlineData("""{"rendering":{"backend":"gup","material":"liquid_glass"}}""")]
    public void NonGpuBackendsClassifyAsUnsupported(string json)
    {
        Assert.Equal(ThemeKind.Unsupported, ThemeKindClassifier.FromJsonNode(Json(json)));
    }

    [Theory]
    [InlineData("""{"rendering":{"backend":"gpu","material":"liquid_glass"}}""")]
    [InlineData("""{"rendering":{"backend":"GPU","material":"liquid_glass"}}""")]
    [InlineData("""{"rendering":{"backend":" gpu ","material":"liquid_glass"}}""")]
    public void GpuBackendClassifiesAsGpu(string json)
    {
        Assert.Equal(ThemeKind.Gpu, ThemeKindClassifier.FromJsonNode(Json(json)));
    }

    [Fact]
    public void JsonClassificationMatchesDeserializedClassification()
    {
        // 同一规则的两个入口（JSON 原文 / 反序列化对象）必须一致——大小写不敏感由
        // ThemeRenderingConfig.IsGpuRequested 决定，分类器与其对齐。
        string gpuJson = """{"name":"t","version":3,"rendering":{"version":1,"backend":"GPU","material":"liquid_glass"}}""";
        Assert.Equal(
            ThemeKindClassifier.FromTheme(Deserialize(gpuJson)),
            ThemeKindClassifier.FromJsonNode(JsonNode.Parse(gpuJson)));

        string classicJson = """{"name":"t","version":3,"rendering":{"version":1,"backend":"legacy","material":"legacy"}}""";
        Assert.Equal(
            ThemeKindClassifier.FromTheme(Deserialize(classicJson)),
            ThemeKindClassifier.FromJsonNode(JsonNode.Parse(classicJson)));
    }

    [Fact]
    public void ThemeWithoutRenderingIsUnsupported()
    {
        Theme theme = new();
        Assert.Null(theme.Rendering);
        Assert.Equal(ThemeKind.Unsupported, ThemeKindClassifier.FromTheme(theme));
    }
    [Theory]
    [InlineData("\"Rendering\":{\"Backend\":\"gpu\",\"material\":\"liquid_glass\"}")]
    [InlineData("\"RENDERING\":{\"BACKEND\":\"GPU\",\"MATERIAL\":\"liquid_glass\"}")]
    [InlineData("\"rendering\":{\"Backend\":\" gpu \",\"material\":\"liquid_glass\"}")]
    public void KeyCaseAndWhitespaceVariantsClassifyConsistently(string renderingMember)
    {
        // 解析器用 PropertyNameCaseInsensitive=true：键的大小写不能造成两个分类入口分叉。
        string themeJson = "{\"name\":\"t\",\"version\":3," + renderingMember + "}";

        Assert.Equal(
            ThemeKindClassifier.FromTheme(Deserialize(themeJson)),
            ThemeKindClassifier.FromJsonNode(JsonNode.Parse(themeJson)));
        Assert.Equal(ThemeKind.Gpu, ThemeKindClassifier.FromJsonNode(JsonNode.Parse(themeJson)));
    }
}

public class GpuCapabilityProbeTests
{
    [Fact]
    public void ProbeResultIsCachedUntilInvalidated()
    {
        GpuCapabilityProbe.ResetForTesting();
        try
        {
            int probeCount = 0;
            GpuCapabilityProbe.ProbeCoreOverrideForTesting = () =>
            {
                probeCount++;
                return new GpuCapabilityProbeResult(GpuAvailability.Available, null);
            };

            Assert.Equal(GpuAvailability.Available, GpuCapabilityProbe.Probe().Availability);
            Assert.Equal(GpuAvailability.Available, GpuCapabilityProbe.Probe().Availability);
            Assert.Equal(1, probeCount); // 命中缓存

            GpuCapabilityProbe.ClearCachedResult();
            GpuCapabilityProbe.ProbeCoreOverrideForTesting = () =>
            {
                probeCount++;
                return new GpuCapabilityProbeResult(GpuAvailability.Unavailable, "gpu_adapter_absent");
            };

            Assert.Equal(GpuAvailability.Unavailable, GpuCapabilityProbe.Probe().Availability);
            Assert.Equal(2, probeCount); // 缓存已被清除
        }
        finally
        {
            GpuCapabilityProbe.ResetForTesting();
        }
    }

    [Fact]
    public void UnknownResultIsNotCached()
    {
        GpuCapabilityProbe.ResetForTesting();
        try
        {
            int probeCount = 0;
            GpuCapabilityProbe.ProbeCoreOverrideForTesting = () =>
            {
                probeCount++;
                return new GpuCapabilityProbeResult(GpuAvailability.Unknown, "gpu_guard_conservative");
            };

            _ = GpuCapabilityProbe.Probe();
            _ = GpuCapabilityProbe.Probe();
            Assert.Equal(2, probeCount); // Unknown 不缓存，条件变化后重试
        }
        finally
        {
            GpuCapabilityProbe.ResetForTesting();
        }
    }

    [Fact]
    public void ForcedUnavailableOverridesEverything()
    {
        GpuCapabilityProbe.ResetForTesting();
        try
        {
            GpuCapabilityProbe.ProbeCoreOverrideForTesting = () =>
                new GpuCapabilityProbeResult(GpuAvailability.Available, null);
            GpuCapabilityProbe.ForceUnavailableForTesting();

            GpuCapabilityProbeResult result = GpuCapabilityProbe.Probe();
            Assert.Equal(GpuAvailability.Unavailable, result.Availability);
            Assert.Equal("test_forced_unavailable", result.ReasonCode);
        }
        finally
        {
            GpuCapabilityProbe.ResetForTesting();
        }
    }
}
