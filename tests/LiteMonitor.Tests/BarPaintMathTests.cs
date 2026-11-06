using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Foreground;
using LiteMonitor.src.UI.Decor;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class BarPaintMathTests
{
    [Theory]
    [InlineData(4, 4)]
    [InlineData(9, 9)]
    [InlineData(18, 18)]
    [InlineData(36, 36)]
    [InlineData(100, 9)]
    [InlineData(200, 18)]
    public void TextureParametersMatchTheClassicRoute(int width, int height)
    {
        Assert.Equal(
            DecorTextureFactory.GetBarTextureThickness(width, height),
            BarPaintMath.GetTextureThickness(width, height));
        Assert.Equal(
            DecorTextureFactory.GetBarTexturePeriod(width, height),
            BarPaintMath.GetTexturePeriod(width, height));
    }

    [Fact]
    public void LightenUsesTheClassicChannelFormula()
    {
        RgbaColor light = BarPaintMath.Lighten(
            new RgbaColor(0.2f, 0.4f, 0.6f, 1f),
            0.30f);

        Assert.Equal(112 / 255f, light.R, 5);
        Assert.Equal(148 / 255f, light.G, 5);
        Assert.Equal(184 / 255f, light.B, 5);
        Assert.Equal(1f, light.A);
    }

    [Fact]
    public void InvalidTextureSizeProducesZero()
    {
        Assert.Equal(0, BarPaintMath.GetTextureThickness(0, 9));
        Assert.Equal(0, BarPaintMath.GetTexturePeriod(0, 9));
    }
}
