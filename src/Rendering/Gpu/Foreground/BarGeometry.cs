using System.Collections.Immutable;
using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Gpu.Foreground;

public readonly record struct BarGeometryResult(
    PixelRect Track,
    PixelRect Fill,
    float Radius,
    float FillRadius,
    bool HasFill,
    ImmutableArray<PixelRect> Segments,
    ImmutableArray<PixelRect> FillSegments);

/// <summary>
/// Pure progress-bar geometry for the Direct2D foreground painter. Bounds are
/// physical pixels; the result is snapped to whole pixels so anti-aliasing does
/// not blur the pill edges.
/// </summary>
public static class BarGeometry
{
    public static BarGeometryResult Resolve(
        PixelRect track,
        float progress,
        BarPaintSettings settings,
        float dpiScale = 1f)
    {
        ArgumentNullException.ThrowIfNull(settings);

        float left = Snap(track.X);
        float scale = float.IsFinite(settings.HeightScale)
            ? Math.Clamp(settings.HeightScale, 0.75f, 1.35f)
            : 1f;
        float scaledHeight = MathF.Max(0, track.Height * scale);
        float scaledTop = track.Y + (track.Height - scaledHeight) * 0.5f;
        float top = Snap(scaledTop);
        float right = Snap(track.X + track.Width);
        float bottom = Snap(scaledTop + scaledHeight);
        float width = MathF.Max(0, right - left);
        float height = MathF.Max(0, bottom - top);
        PixelRect alignedTrack = new(left, top, width, height);

        float normalized =
            float.IsFinite(progress) ? Math.Clamp(progress, 0, 1) : 0;
        bool hasFill = normalized > 0 && width > 0 && height > 0;
        float fillWidth = 0;
        if (hasFill)
        {
            fillWidth = width * normalized;
            if (normalized < 1)
            {
                fillWidth = MathF.Max(fillWidth, MathF.Min(height, width));
            }

            fillWidth = MathF.Min(width, MathF.Max(1, Snap(fillWidth)));
            if (normalized >= 1)
            {
                fillWidth = width;
            }
        }

        PixelRect fill = new(left, top, fillWidth, height);
        float radius = RadiusFor(settings.Shape, height);
        float fillRadius = 0;
        if (hasFill)
        {
            fillRadius = RadiusFor(settings.Shape, fillWidth);
            if (settings.Shape == ForegroundBarShape.Round)
            {
                fillRadius = MathF.Min(fillRadius, height * 0.5f);
            }
        }

        ImmutableArray<PixelRect> segments = ImmutableArray<PixelRect>.Empty;
        ImmutableArray<PixelRect> fillSegments = ImmutableArray<PixelRect>.Empty;
        int requested = Math.Clamp(settings.Segments, 0, 64);
        if (requested > 1 && width > 0 && height > 0)
        {
            float gap = MathF.Max(
                0,
                Snap(settings.SegmentGapDip * MathF.Max(1, dpiScale)));
            gap = MathF.Min(gap, width);
            int maxSegments = Math.Max(
                1,
                (int)MathF.Floor(width / (2f + gap)));
            int count = Math.Min(requested, maxSegments);
            if (count > 1)
            {
                float usable = width - (count - 1) * gap;
                if (usable >= count)
                {
                    float segmentWidth = usable / count;
                    var trackBuilder =
                        ImmutableArray.CreateBuilder<PixelRect>(count);
                    var fillBuilder = ImmutableArray.CreateBuilder<PixelRect>();
                    for (int index = 0; index < count; index++)
                    {
                        float segmentLeft =
                            Snap(left + index * (segmentWidth + gap));
                        float segmentRight = index == count - 1
                            ? alignedTrack.Right
                            : Snap(segmentLeft + segmentWidth);
                        segmentRight = MathF.Min(
                            segmentRight,
                            alignedTrack.Right);
                        if (segmentRight - segmentLeft < 1)
                        {
                            continue;
                        }

                        PixelRect segment = new(
                            segmentLeft,
                            top,
                            segmentRight - segmentLeft,
                            height);
                        trackBuilder.Add(segment);
                        if (hasFill && segment.X < fill.Right)
                        {
                            float filledWidth = MathF.Min(
                                segment.Width,
                                fill.Right - segment.X);
                            if (filledWidth > 0)
                            {
                                fillBuilder.Add(new PixelRect(
                                    segment.X,
                                    top,
                                    filledWidth,
                                    height));
                            }
                        }
                    }

                    if (trackBuilder.Count > 1)
                    {
                        segments = trackBuilder.ToImmutable();
                        fillSegments = fillBuilder.ToImmutable();
                        hasFill = fillSegments.Length > 0;
                    }
                }
            }
        }

        return new BarGeometryResult(
            alignedTrack,
            fill,
            radius,
            fillRadius,
            hasFill,
            segments,
            fillSegments);
    }

    private static float RadiusFor(ForegroundBarShape shape, float extent) =>
        shape == ForegroundBarShape.Round ? extent * 0.5f : 0;

    private static float Snap(float value) =>
        float.IsFinite(value)
            ? MathF.Round(value, MidpointRounding.AwayFromZero)
            : 0;
}
