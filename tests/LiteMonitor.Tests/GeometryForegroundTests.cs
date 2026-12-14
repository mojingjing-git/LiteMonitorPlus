using System.Collections.Immutable;
using System.Linq;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.Rendering.Scene;
using LiteMonitor;
using LiteMonitor.src.Core;
using Xunit;

namespace LiteMonitor.Tests;

/// <summary>
/// GPU 前景必须按布局引擎算出的行矩形绘制：均分估算会让行位置随行号线性漂移。
/// </summary>
public sealed class GeometryForegroundTests
{
    private static SceneMetric Metric(string key, MetricRowGeometry? geometry,
        MetricRowPresentationStyle style = MetricRowPresentationStyle.StandardBar,
        bool missing = false) =>
        new(key, "CPU", "18.2", "%", 0.5, MetricStatus.Normal, missing, ImmutableArray<double>.Empty)
        {
            PresentationStyle = style,
            Geometry = geometry
        };

    private static SceneSourceMetric SourceMetric(string key, MetricRowGeometry? geometry) =>
        new(key, "CPU", "18.2", "%", 0.5, MetricStatus.Normal, false, ImmutableArray<double>.Empty)
        {
            PresentationStyle = MetricRowPresentationStyle.StandardBar,
            Geometry = geometry
        };

    private static SceneSnapshot Scene(params SceneMetric[] metrics) => Scene(0, metrics);

    private static SceneSnapshot Scene(double y, params SceneMetric[] metrics) =>
        new(RenderingContractVersion.Core, default, 240, 420, 96,
            ImmutableArray.Create(new SceneGroup("g", "CPU", metrics.ToImmutableArray(),
                new LogicalRect(0, y, 240, 220), 0)
            { TitleOffset = 6 }),
            ImmutableArray<SceneNotice>.Empty);

    private static MetricRowGeometry Row(double rowY, double barY = -1, double barHeight = 9) =>
        new(0, rowY, 240, 40,
            10, rowY, 120, 17,
            130, rowY, 100, 20,
            0, barY, 240, barHeight);

    private static ForegroundCommand Command(ForegroundDrawList list, string id) =>
        list.Commands.Single(command => command.StableId == id);

    [Fact]
    public void VerticalRowsFollowExactGeometryWithoutDrift()
    {
        // 40px 行 + 6px 间隔的真实布局：均分估算会以约 7px/行的速度累积偏差。
        SceneSnapshot scene = Scene(
            Metric("a", Row(8, 36)),
            Metric("b", Row(54, 82)),
            Metric("c", Row(100, 128)),
            Metric("d", Row(146, 174)));

        ForegroundDrawList list = ForegroundDrawListBuilder.Build(scene);

        for (int index = 0; index < 4; index++)
        {
            string key = "abcd"[index].ToString();
            double expected = 8 + index * 46;
            Assert.Equal((float)expected, Command(list, key + ":label").Bounds.Y, 3);
            Assert.Equal((float)expected, Command(list, key + ":value").Bounds.Y, 3);
            Assert.Equal((float)(expected + 28), Command(list, key + ":bar-track").Bounds.Y, 3);
            Assert.Equal(9f, Command(list, key + ":bar-track").Bounds.Height, 3);
        }
    }

    [Fact]
    public void BuilderConvertsSourcePixelsToLogicalUnits()
    {
        var group = new SceneSourceGroup("gpu", "GPU",
            new LogicalRect(0, 0, 240, 120),
            [SourceMetric("a", Row(30, 50))]);
        SceneSnapshot scene = SceneSnapshotBuilder.Build(default, 360, 600, 144, [group]);

        SceneMetric metric = scene.Groups[0].Metrics[0];
        Assert.NotNull(metric.Geometry);
        Assert.Equal(20, metric.Geometry!.RowY, 3);   // 30 / (144/96)
        Assert.Equal(160, metric.Geometry.BarWidth, 3); // 240 / 1.5
    }

    [Fact]
    public void InvalidGeometryFallsBackToEstimator()
    {
        SceneSnapshot withInvalid = Scene(Metric("a", Row(0, 0)) with
        {
            Geometry = new MetricRowGeometry(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
        });
        SceneSnapshot withoutGeometry = Scene(Metric("a", null));

        ForegroundDrawList fallback = ForegroundDrawListBuilder.Build(withInvalid);
        ForegroundDrawList estimated = ForegroundDrawListBuilder.Build(withoutGeometry);

        // ImmutableArray 的默认相等是底层数组引用，必须比较元素序列。
        Assert.Equal(estimated.Commands.ToList(), fallback.Commands.ToList());
        Assert.Contains(fallback.Commands, command => command.Kind == ForegroundCommandKind.ProgressTrack);
    }

    [Fact]
    public void TwoColumnRowsShareTheStandardRowInnerPadding()
    {
        Theme theme = new() { Layout = new LayoutConfig() };
        var items = new List<MetricItem>
        {
            new MetricItem { Key = "DISK.Read", Label = "读取" },
            new MetricItem { Key = "DISK.Write", Label = "写入" }
        };
        var groups = new List<GroupLayoutInfo> { new("DISK", items) };

        int height = new UILayout(theme).Build(groups);

        Assert.True(height > 0);
        MetricItem first = items[0];
        Assert.True(first.Bounds.Width > 0);
        // 两列行的文字矩形必须与标准行一样内缩 innerPad，不能压在卡片边框上
        Assert.Equal(first.Bounds.X + 10, first.LabelRect.X);
        Assert.Equal(first.Bounds.X + 10, first.ValueRect.X);

        SceneSnapshot snapshot = UiSceneSnapshotAdapter.Build(
            groups, default, new System.Drawing.Rectangle(0, 0, theme.Layout.Width, height), 96);
        ForegroundDrawList drawList = ForegroundDrawListBuilder.Build(snapshot);
        ForegroundCommand status = Command(drawList, "DISK.Read:status");
        ForegroundCommand readLabel = Command(drawList, "DISK.Read:label");
        ForegroundCommand readValue = Command(drawList, "DISK.Read:value");
        ForegroundCommand writeValue = Command(drawList, "DISK.Write:value");
        Assert.True(status.Bounds.X >= groups[0].Bounds.X + 10);
        Assert.True(readLabel.Bounds.X > status.Bounds.Right);
        Assert.Equal(readLabel.Bounds.X, readValue.Bounds.X, 3);
        Assert.False(readValue.AlignRight);
        Assert.True(writeValue.Bounds.Right <= groups[0].Bounds.Right - 10);
    }

    [Fact]
    public void TitleSitsAboveTheCardWithBottomAlignedBaseline()
    {
        ForegroundDrawList list = ForegroundDrawListBuilder.Build(Scene(60, Metric("a", Row(68, 96))));
        ForegroundCommand title = Command(list, "g:title");

        Assert.Equal(54f, title.Bounds.Y + title.Bounds.Height, 3); // bounds.Y - TitleOffset
        Assert.Equal(32f, title.Bounds.Y, 3);                        // 54 - 22*scale
        Assert.Equal(8f, title.Bounds.X, 3);                         // GroupPadding
        Assert.Equal(224f, title.Bounds.Width, 3);                   // 240 - 2*8
        Assert.DoesNotContain(list.Commands, command => command.StableId == "g:rule");
    }

    [Fact]
    public void TitleIsClampedAtTheTopEdgeForTheFirstGroup()
    {
        ForegroundDrawList list = ForegroundDrawListBuilder.Build(Scene(10, Metric("a", Row(18, 46))));
        ForegroundCommand title = Command(list, "g:title");

        Assert.Equal(0f, title.Bounds.Y, 3);
        Assert.True(title.Bounds.Height >= 1);
    }

    [Fact]
    public void FallbackEstimatorAlsoKeepsTitleOutsideAndEmitsNoRule()
    {
        ForegroundDrawList list = ForegroundDrawListBuilder.Build(Scene(60, Metric("a", null)));
        ForegroundCommand title = Command(list, "g:title");

        Assert.Equal(54f, title.Bounds.Y + title.Bounds.Height, 3);
        Assert.DoesNotContain(list.Commands, command => command.StableId == "g:rule");
    }

    [Fact]
    public void TitleOffsetIsConvertedFromSourcePixelsToLogicalUnits()
    {
        var group = new SceneSourceGroup("gpu", "GPU",
            new LogicalRect(0, 90, 240, 120),
            [SourceMetric("a", Row(98, 126))])
        {
            TitleOffset = 9
        };
        SceneSnapshot scene = SceneSnapshotBuilder.Build(default, 360, 600, 144, [group]);
        var layoutGroup = new GroupLayoutInfo("GPU", [new MetricItem { Key = "GPU.Load", Label = "Load", Value = 50f, DisplayValue = 50f, Bounds = new System.Drawing.Rectangle(12, 98, 216, 28) }]) { Bounds = new System.Drawing.Rectangle(0, 90, 240, 120) };
        SceneSnapshot adapted = UiSceneSnapshotAdapter.Build([layoutGroup], default, new System.Drawing.Rectangle(0, 0, 360, 600), 144, groupTitleOffset: 9);

        Assert.Equal(6, scene.Groups[0].TitleOffset, 3);
        Assert.Equal(6, adapted.Groups[0].TitleOffset, 3); // 9 / (144/96)
    }

    [Fact]
    public void EmptyBarRectEmitsNoProgressCommands()
    {
        SceneSnapshot scene = Scene(Metric("a", Row(8, barY: 0, barHeight: 0)));
        ForegroundDrawList list = ForegroundDrawListBuilder.Build(scene);

        Assert.DoesNotContain(list.Commands, command => command.StableId == "a:bar-track");
        Assert.DoesNotContain(list.Commands, command => command.StableId == "a:bar-fill");
    }

    [Fact]
    public void HorizontalRowsFollowExactColumnRects()
    {
        SceneSnapshot scene = Scene(
            Metric("t", Row(0)),
            Metric("b", Row(20)));
        ForegroundDrawList list = ForegroundDrawListBuilder.Build(scene, horizontalLayout: true);

        ForegroundCommand status = Command(list, "t:status");
        ForegroundCommand topLabel = Command(list, "t:label");
        ForegroundCommand topValue = Command(list, "t:value");
        ForegroundCommand bottomLabel = Command(list, "b:label");

        Assert.Equal(0f, status.Bounds.X, 3);
        Assert.Equal(0f, topLabel.Bounds.Y, 3);
        Assert.Equal(20f, bottomLabel.Bounds.Y, 3);
        Assert.True(status.Bounds.Right < topLabel.Bounds.X);
        Assert.True(topLabel.Bounds.Width > 0f);
        Assert.True(topValue.Bounds.Width > 0f);
        Assert.True(topLabel.Bounds.Right < topValue.Bounds.X);
        Assert.Equal(240f, topValue.Bounds.Right, 3);
        Assert.True(topLabel.VerticalCenter);
        Assert.True(topValue.VerticalCenter);
        Assert.True(topValue.AlignRight);
        Assert.DoesNotContain(list.Commands, c => c.Kind is ForegroundCommandKind.ProgressTrack or ForegroundCommandKind.ProgressFill);
    }
}
