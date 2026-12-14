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

    [Fact]
    public void CommandsEquivalentDetectsIdenticalAndModifiedTrailingCommandsOrDpi()
    {
        var commands = ImmutableArray.CreateBuilder<ForegroundCommand>();
        for (int index = 0; index < 8; index++)
        {
            commands.Add(new ForegroundCommand(
                ForegroundCommandKind.Text,
                $"metric.{index}:value",
                new PixelRect(0, index * 20, 240, 20),
                $"value-{index}",
                ForegroundTextRole.Body,
                ForegroundTone.Primary,
                StrokeWidth: 0,
                Progress: 0.25f));
        }

        ForegroundDrawList baseline = new(
            96,
            1.0f,
            new PixelRect(0, 0, 240, 200),
            commands.ToImmutable());
        ForegroundCommand[] cached = baseline.Commands.ToArray();

        Assert.False(Direct2DForegroundPainter.CommandsEquivalent(null, 1.0f, baseline));
        Assert.True(Direct2DForegroundPainter.CommandsEquivalent(cached, 1.0f, baseline));

        ForegroundCommand progressChanged = commands[commands.Count - 1] with { Progress = 0.75f };
        ForegroundDrawList afterProgress = baseline with
        {
            Commands = commands.ToImmutable().SetItem(commands.Count - 1, progressChanged)
        };
        Assert.False(Direct2DForegroundPainter.CommandsEquivalent(cached, 1.0f, afterProgress));

        ForegroundCommand textChanged = commands[commands.Count - 1] with { Text = "changed" };
        ForegroundDrawList afterText = baseline with
        {
            Commands = commands.ToImmutable().SetItem(commands.Count - 1, textChanged)
        };
        Assert.False(Direct2DForegroundPainter.CommandsEquivalent(cached, 1.0f, afterText));

        ForegroundDrawList afterDpi = baseline with { DpiScale = 1.25f };
        Assert.False(Direct2DForegroundPainter.CommandsEquivalent(cached, 1.0f, afterDpi));
    }
}
