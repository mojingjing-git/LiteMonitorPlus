using System;
using System.Collections.Generic;
using System.Linq;
using LiteMonitor.src.Core;
using LiteMonitor.ThemeEditor;
using Xunit;

namespace LiteMonitor.Tests;

public sealed class ThemeOrderingTests
{
    [Fact]
    public void AvailableThemesGroupGpuBeforeClassic()
    {
        List<string> names = ThemeManager.GetAvailableThemes().ToList();

        Assert.NotEmpty(names);
        Assert.Contains("LiquidGlass_GPU", names);
        Assert.Contains("CyberPunk_GPU", names);

        List<string> gpu = names.Where(ThemeManager.IsGpuTheme).ToList();
        List<string> classic = names.Where(name => !ThemeManager.IsGpuTheme(name)).ToList();
        Assert.NotEmpty(gpu);
        Assert.NotEmpty(classic);

        Assert.Equal(gpu, names.Take(gpu.Count));
        Assert.Equal(gpu.OrderBy(name => name, StringComparer.Ordinal), gpu);
        Assert.Equal(classic.OrderBy(name => name, StringComparer.Ordinal), classic);
    }

    [Fact]
    public void StudioThemeListUsesTheSameRouteGrouping()
    {
        List<string> names = ThemeFileService.ListThemes();

        Assert.NotEmpty(names);
        List<string> gpu = names.Where(ThemeManager.IsGpuTheme).ToList();
        List<string> classic = names.Where(name => !ThemeManager.IsGpuTheme(name)).ToList();
        Assert.NotEmpty(gpu);
        Assert.NotEmpty(classic);

        Assert.Equal(gpu, names.Take(gpu.Count));
        Assert.Equal(gpu.OrderBy(name => name, StringComparer.Ordinal), gpu);
        Assert.Equal(classic.OrderBy(name => name, StringComparer.Ordinal), classic);
    }
}
