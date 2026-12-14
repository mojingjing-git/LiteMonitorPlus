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
    public void AvailableThemesOnlyReturnValidGpuThemesInOrdinalOrder()
    {
        List<string> names = ThemeManager.GetAvailableThemes().ToList();

        Assert.NotEmpty(names);
        Assert.Contains("LiquidGlass_GPU", names);
        Assert.Contains("CyberPunk_GPU", names);
        Assert.All(names, name => Assert.True(ThemeManager.IsGpuTheme(name), $"非 GPU 主题不应出现在可用主题列表中：{name}"));
        Assert.Equal(names.OrderBy(name => name, StringComparer.Ordinal), names);
    }

    [Fact]
    public void StudioThemeListUsesTheSameGpuOrdering()
    {
        List<string> names = ThemeFileService.ListThemes();

        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.True(ThemeManager.IsGpuTheme(name), $"非 GPU 主题不应出现在工作室主题列表中：{name}"));
        Assert.Equal(names.OrderBy(name => name, StringComparer.Ordinal), names);
        Assert.Equal(ThemeManager.GetAvailableThemes(), names);
    }
}
