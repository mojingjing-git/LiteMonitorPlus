using System;
using System.Collections.Generic;
using System.Drawing;

namespace LiteMonitor.src.Core
{
    /// <summary>
    /// LiteMonitor++ UI 工具类：字符串驻留、DPI 缩放、共享字体缓存与状态颜色查询。
    /// </summary>
    public static class UIUtils
    {
        // ============================================================
        // 1. String Interning (Memory Optimization)
        // ============================================================
        private static readonly Dictionary<string, string> _stringPool = new(StringComparer.Ordinal);
        private static readonly object _poolLock = new object();
        private const int MaxStringPoolSize = 4096;

        public static string Intern(string str)
        {
            if (string.IsNullOrEmpty(str)) return string.Empty;
            lock (_poolLock)
            {
                if (_stringPool.TryGetValue(str, out var pooled)) return pooled;
                if (_stringPool.Count >= MaxStringPoolSize) return str;
                _stringPool[str] = str;
                return str;
            }
        }

        public static void ClearStringPool()
        {
            lock (_poolLock) _stringPool.Clear();
        }

        // ============================================================
        // 2. DPI Scaling
        // ============================================================
        public static float ScaleFactor { get; set; } = 1.0f;

        public static int S(int px) => (int)(px * ScaleFactor);
        public static float S(float px) => px * ScaleFactor;
        public static Size S(Size size) => new Size(S(size.Width), S(size.Height));
        public static Padding S(Padding p) => new Padding(S(p.Left), S(p.Top), S(p.Right), S(p.Bottom));

        // ============================================================
        // 3. Shared Font Cache (Taskbar / Tooltip)
        // ============================================================
        private static readonly Dictionary<(string Family, float Size, bool Bold), Font> _fontCache = new(16);
        private static readonly object _fontLock = new object();

        /// <summary>
        /// 取字体缓存里的共享实例（供任务栏与悬浮提示复用）。
        /// 调用方不得 Dispose 返回值；生命周期由 <see cref="ClearFontCache"/> 统一管理。
        /// </summary>
        public static Font GetFont(string familyName, float size, bool bold)
        {
            var key = (familyName ?? "", size, bold);
            lock (_fontLock)
            {
                if (!_fontCache.TryGetValue(key, out var font))
                {
                    try
                    {
                        var style = bold ? FontStyle.Bold : FontStyle.Regular;
                        font = new Font(familyName ?? "", size, style);
                    }
                    catch
                    {
                        font = new Font(SystemFonts.DefaultFont.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular);
                    }
                    _fontCache[key] = font;
                }
                return font;
            }
        }

        /// <summary>释放并清空共享字体缓存。</summary>
        public static void ClearFontCache()
        {
            lock (_fontLock)
            {
                foreach (var f in _fontCache.Values) f.Dispose();
                _fontCache.Clear();
            }
        }

        // ============================================================
        // 4. Theme Helpers
        // ============================================================
        public static Color GetStateColor(int state, Theme t, bool isValueText = true)
        {
            if (state == MetricUtils.STATE_CRIT) return ThemeManager.ParseColor(isValueText ? t.Color.ValueCrit : t.Color.BarHigh);
            if (state == MetricUtils.STATE_WARN) return ThemeManager.ParseColor(isValueText ? t.Color.ValueWarn : t.Color.BarMid);
            return ThemeManager.ParseColor(t.Color.ValueSafe);
        }
    }
}
