using System;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.src.Core;

namespace LiteMonitor.UI.Helpers
{
    /// <summary>
    /// 切换显式声明 <c>backdropMode="live"</c> 的实时穿透主题时，按需触发一次性 WDA 捕获隐私确认。
    /// </summary>
    internal static class ThemeLiveCaptureConsentHelper
    {
        public static bool ThemeExplicitlyRequestsLiveBackdrop(string? themeName)
        {
            if (string.IsNullOrWhiteSpace(themeName))
            {
                return false;
            }

            string path = Path.Combine(ThemeManager.ThemeDir, $"{themeName}.json");
            if (!File.Exists(path))
            {
                return false;
            }

            var inspected = ThemeManager.Inspect(path, themeName);
            ThemeRenderingConfig? rendering = inspected.Theme?.Rendering;
            if (rendering?.Parameters is not { } parameters ||
                !parameters.TryGetValue("backdropMode", out JsonElement raw) ||
                raw.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            return string.Equals(raw.GetString()?.Trim(), "live", StringComparison.OrdinalIgnoreCase);
        }

        public static bool EnsureConsentForLiveTheme(IWin32Window? owner, Settings cfg, string? themeName)
        {
            if (cfg is null || !ThemeExplicitlyRequestsLiveBackdrop(themeName))
            {
                return false;
            }

            if (cfg.GpuWdaCapturePolicyAccepted)
            {
                return true;
            }

            DialogResult accepted = MessageBox.Show(
                owner,
                LanguageManager.T("Menu.LiveBackgroundConsentBody"),
                LanguageManager.T("Menu.LiveBackgroundConsentTitle"),
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Warning);

            if (accepted != DialogResult.OK)
            {
                return false;
            }

            cfg.GpuWdaCapturePolicyAccepted = true;
            return true;
        }
    }
}
