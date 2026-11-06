using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Gpu.Foreground;

/// <summary>
/// Pure color and texture math shared by the GPU bar painter. The classic
/// GDI+ route keeps its own implementation; parity tests pin the two together.
/// </summary>
public static class BarPaintMath
{
    public const float GradientLightenRatio = 0.30f;
    public const int TextureTileMin = 4;
    public const int TextureTileHeightFactor = 2;

    public static RgbaColor Lighten(RgbaColor color, float ratio)
    {
        float amount = Math.Clamp(ratio, 0, 1);
        return new RgbaColor(
            LightenChannel(color.R, amount),
            LightenChannel(color.G, amount),
            LightenChannel(color.B, amount),
            color.A);
    }

    public static int GetTextureThickness(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        return Math.Max(2, Math.Min(width, height) / 8);
    }

    public static int GetTexturePeriod(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        int divisor = GreatestCommonDivisor(width, height);
        int target = GetTextureThickness(width, height) * 4;
        int best = 1;
        int bestDifference = int.MaxValue;
        for (int candidate = 1; candidate <= divisor; candidate++)
        {
            if (divisor % candidate != 0)
            {
                continue;
            }

            int difference = Math.Abs(candidate - target);
            if (difference < bestDifference ||
                (difference == bestDifference && candidate > best))
            {
                best = candidate;
                bestDifference = difference;
            }
        }

        return best;
    }

    private static float LightenChannel(float channel, float amount)
    {
        float value = Math.Clamp(channel, 0, 1) * 255f;
        int result = (int)MathF.Round(
            value + (255f - value) * amount,
            MidpointRounding.AwayFromZero);
        return Math.Clamp(result, 0, 255) / 255f;
    }

    private static int GreatestCommonDivisor(int left, int right)
    {
        left = Math.Abs(left);
        right = Math.Abs(right);
        while (right != 0)
        {
            int remainder = left % right;
            left = right;
            right = remainder;
        }

        return left;
    }
}
