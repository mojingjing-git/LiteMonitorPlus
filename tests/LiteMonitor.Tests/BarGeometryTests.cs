using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Foreground;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class BarGeometryTests
{
    [Fact]
    public void FullProgressFillMatchesTheAlignedTrack()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(10.2f, 20.4f, 100.3f, 9.2f),
            1f,
            BarPaintSettings.Default);

        Assert.Equal(10f, result.Track.X);
        Assert.Equal(20f, result.Track.Y);
        Assert.Equal(101f, result.Track.Width);
        Assert.Equal(10f, result.Track.Height);
        Assert.True(result.HasFill);
        Assert.Equal(result.Track, result.Fill);
    }

    [Fact]
    public void ZeroProgressDrawsOnlyTheTrack()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0f,
            BarPaintSettings.Default);

        Assert.False(result.HasFill);
        Assert.Equal(0f, result.Fill.Width);
        Assert.Equal(4.5f, result.Radius);
    }

    [Fact]
    public void LowProgressKeepsTheMinimumFillWidth()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.01f,
            BarPaintSettings.Default);

        Assert.True(result.HasFill);
        Assert.Equal(9f, result.Fill.Width);
        Assert.Equal(4.5f, result.FillRadius);
    }

    [Fact]
    public void FillRightEdgeSnapsToWholePixels()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.333f,
            BarPaintSettings.Default);

        Assert.True(result.HasFill);
        Assert.Equal(33f, result.Fill.Width);
    }

    [Fact]
    public void SquareShapeRemovesTheRadius()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.5f,
            BarPaintSettings.Default with { Shape = ForegroundBarShape.Square });

        Assert.Equal(0f, result.Radius);
        Assert.Equal(0f, result.FillRadius);
    }

    [Fact]
    public void ChamferShapeRemovesTheRadius()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.5f,
            BarPaintSettings.Default with { Shape = ForegroundBarShape.Chamfer });

        Assert.Equal(0f, result.Radius);
        Assert.Equal(0f, result.FillRadius);
    }

    [Fact]
    public void NonFiniteProgressDrawsNothing()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            float.NaN,
            BarPaintSettings.Default);

        Assert.False(result.HasFill);
    }

    [Fact]
    public void HeightScaleCentersTheBarWithinTheTrack()
    {
        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 20, 100, 10),
            1f,
            BarPaintSettings.Default with { HeightScale = 1.35f });

        Assert.Equal(18f, result.Track.Y);
        Assert.Equal(14f, result.Track.Height);
        Assert.Equal(7f, result.Radius);
        Assert.Equal(14f, result.Fill.Height);
    }

    [Fact]
    public void SegmentedBarClampsAndMapsProgress()
    {
        BarPaintSettings settings = BarPaintSettings.Default with
        {
            Segments = 4,
            SegmentGapDip = 2
        };

        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.5f,
            settings,
            1f);

        Assert.Equal(4, result.Segments.Length);
        Assert.Equal(2, result.FillSegments.Length);
        Assert.Equal(50f, result.FillSegments[1].Right);
        Assert.Equal(100f, result.Segments[3].Right);
        Assert.True(result.HasFill);
    }

    [Fact]
    public void SegmentedBarClampsTooManySegments()
    {
        BarPaintSettings settings = BarPaintSettings.Default with
        {
            Segments = 64,
            SegmentGapDip = 2
        };

        BarGeometryResult result = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.5f,
            settings,
            1f);

        Assert.InRange(result.Segments.Length, 2, 25);
        Assert.All(
            result.Segments,
            segment => Assert.True(segment.Width >= 1));
    }

    [Fact]
    public void SegmentGapScalesWithDpi()
    {
        BarPaintSettings settings = BarPaintSettings.Default with
        {
            Segments = 4,
            SegmentGapDip = 2
        };

        BarGeometryResult oneHundredPercent = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.5f,
            settings,
            1f);
        BarGeometryResult twoHundredPercent = BarGeometry.Resolve(
            new PixelRect(0, 0, 100, 9),
            0.5f,
            settings,
            2f);

        Assert.True(
            twoHundredPercent.Segments[0].Width <
            oneHundredPercent.Segments[0].Width);
    }
}
