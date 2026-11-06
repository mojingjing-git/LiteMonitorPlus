using System.Collections.Immutable;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Foreground;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class ForegroundPainterSignatureTests
{
    [Fact]
    public void SignatureCoversCommandsBeyondTheOldTruncationPoint()
    {
        var commands = ImmutableArray.CreateBuilder<ForegroundCommand>();
        for (int index = 0; index < 60; index++)
        {
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"metric.{index}:value",
                new PixelRect(0, index * 20, 240, 20),
                new string('x', 32),
                ForegroundTextRole.Body,
                ForegroundTone.Primary,
                StrokeWidth: 0,
                Progress: 0));
        }

        ForegroundDrawList before = new(
            96,
            1,
            new PixelRect(0, 0, 240, 420),
            commands.ToImmutable());

        ForegroundCommand last = commands[commands.Count - 1] with { Progress = 0.75f };
        ForegroundDrawList after = before with
        {
            Commands = commands.ToImmutable().SetItem(commands.Count - 1, last)
        };

        Assert.NotEqual(
            Direct2DForegroundPainter.BuildSignature(before),
            Direct2DForegroundPainter.BuildSignature(after));
    }
}
