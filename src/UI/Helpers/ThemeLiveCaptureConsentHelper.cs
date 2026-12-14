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
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime MtimeUtc, long Length, bool RequestsLive)> s_liveBackdropCache =
            new(StringComparer.OrdinalIgnoreCase);

        public static bool ThemeExplicitlyRequestsLiveBackdrop(string? themeName)
        {
            if (string.IsNullOrWhiteSpace(themeName))
            {
                return false;
            }

            string path = Path.Combine(ThemeManager.ThemeDir, $"{themeName}.json");
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                return false;
            }

            DateTime mtime = info.LastWriteTimeUtc;
            long length = info.Length;
            if (s_liveBackdropCache.TryGetValue(path, out var cached) &&
                cached.MtimeUtc == mtime &&
                cached.Length == length)
            {
                return cached.RequestsLive;
            }

            var inspected = ThemeManager.Inspect(path, themeName, buildFonts: false);
            ThemeRenderingConfig? rendering = inspected.Theme?.Rendering;
            bool requestsLive = rendering?.Parameters is { } parameters &&
                parameters.TryGetValue("backdropMode", out JsonElement raw) &&
                raw.ValueKind == JsonValueKind.String &&
                string.Equals(raw.GetString()?.Trim(), "live", StringComparison.OrdinalIgnoreCase);

            s_liveBackdropCache[path] = (mtime, length, requestsLive);
            return requestsLive;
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
