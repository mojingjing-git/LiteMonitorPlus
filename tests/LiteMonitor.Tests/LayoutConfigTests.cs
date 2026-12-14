using System.Reflection;
using System.Text.Json;
using LiteMonitor.src.Core;
using Xunit;

namespace LiteMonitor.Tests;

/// <summary>
/// Theme.Layout 深拷贝、扩展字段保留与预览一次性缩放契约测试。
/// </summary>
public class LayoutConfigTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static Theme Load(string json) => JsonSerializer.Deserialize<Theme>(json, JsonOpts)!;

    [Fact]
    public void LayoutClone_复制全部属性与扩展数据_且不共享字典()
    {
        var theme = Load("""{"version":5,"layout":{"rowHeight":44,"frameStyle":2,"frameWidth":3,"customThing":{"a":1}}}""");
        var src = theme.Layout;

        var clone = src.Clone();

        foreach (var p in typeof(LayoutConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.Name == nameof(LayoutConfig.ExtensionData)) continue;
            Assert.Equal(p.GetValue(src), p.GetValue(clone));
        }

        Assert.Equal(44, clone.RowHeight);
        Assert.Equal(2, clone.FrameStyle);
        Assert.Equal(3, clone.FrameWidth);
        Assert.True(clone.ExtensionData.ContainsKey("customThing"));
        Assert.NotSame(src.ExtensionData, clone.ExtensionData);

        clone.RowHeight = 99;
        clone.FrameWidth = 8;
        clone.ExtensionData["added"] = clone.ExtensionData["customThing"];

        Assert.Equal(44, src.RowHeight);
        Assert.Equal(3, src.FrameWidth);
        Assert.False(src.ExtensionData.ContainsKey("added"));
    }

    [Fact]
    public void LayoutClone_全部字段也被复制()
    {
        var src = new LayoutConfig
        {
            FrameStyle = 3,
            FrameWidth = 5,
            FrameLength = 7,
            Scanline = 11,
            Glow = 13,
            Grid = 17,
            BarStyle = 1
        };

        var clone = src.Clone();

        Assert.Equal(3, clone.FrameStyle);
        Assert.Equal(5, clone.FrameWidth);
        Assert.Equal(7, clone.FrameLength);
        Assert.Equal(11, clone.Scanline);
        Assert.Equal(13, clone.Glow);
        Assert.Equal(17, clone.Grid);
        Assert.Equal(1, clone.BarStyle);
    }

    [Fact]
    public void 预览副本_只缩放一次_不累计()
    {
        var src = new LayoutConfig { RowHeight = 40, FrameWidth = 4 };

        var copy1 = src.CreatePreviewCopy(2.0f);
        Assert.Equal(80, copy1.RowHeight);
        Assert.Equal(2.0f, copy1.LayoutScale);
        Assert.Equal(4, copy1.FrameWidth);

        var copy2 = src.CreatePreviewCopy(2.0f);
        Assert.Equal(80, copy2.RowHeight);
        Assert.Equal(2.0f, copy2.LayoutScale);

        Assert.Equal(40, src.RowHeight);
        Assert.Equal(1.0f, src.LayoutScale);
    }

    [Fact]
    public void 预览副本_源已缩放过时不再重复缩放()
    {
        var src = new LayoutConfig { RowHeight = 40 };
        var scaled = src.CreatePreviewCopy(2.0f);
        Assert.Equal(80, scaled.RowHeight);

        var again = scaled.CreatePreviewCopy(2.0f);
        Assert.Equal(80, again.RowHeight);
    }

    [Fact]
    public void 预览副本_复制扩展数据()
    {
        var theme = Load("""{"version":5,"layout":{"customThing":{"a":1}}}""");
        var copy = theme.Layout.CreatePreviewCopy(1.0f);
        Assert.True(copy.ExtensionData.ContainsKey("customThing"));
        Assert.NotSame(theme.Layout.ExtensionData, copy.ExtensionData);
    }
}
