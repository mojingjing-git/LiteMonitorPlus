using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace LiteMonitor.src.WebServer
{
    public static class WebPageContent
    {
        /// <summary>
        /// 主题 CSS 变量块的占位符（兼容历史引用）。
        /// </summary>
        public const string ThemeCssPlaceholder = "{{THEME_CSS}}";

        private static readonly Lazy<string> _indexHtml = new(() => LoadEmbeddedText("LiteMonitor.Web.index.html"));
        private static readonly Lazy<string> _appCss = new(() => LoadEmbeddedText("LiteMonitor.Web.app.css"));
        private static readonly Lazy<string> _appJs = new(() => LoadEmbeddedText("LiteMonitor.Web.app.js"));

        public static string IndexHtml => _indexHtml.Value;
        public static string AppCss => _appCss.Value;
        public static string AppJs => _appJs.Value;

        public static string GetAppIconBase64()
        {
            if (_cachedFaviconBase64 != null) return _cachedFaviconBase64;
            try
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath);
                if (icon != null)
                {
                    using var ms = new MemoryStream();
                    icon.ToBitmap().Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                    string encoded = Convert.ToBase64String(ms.ToArray());
                    _cachedFaviconBase64 = encoded;
                    return encoded;
                }
            }
            catch { }
            return "";
        }

        private static string? _cachedFaviconBase64;

        private static string LoadEmbeddedText(string resourceName)
        {
            Assembly asm = typeof(WebPageContent).Assembly;
            using Stream? stream = asm.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                throw new InvalidOperationException($"Missing embedded web asset: {resourceName}");
            }

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }
}
