using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace LiteMonitor.UI.Helpers
{
    /// <summary>
    /// Windows 11/10 原生窗口框架 DWM 属性适配器：同步沉浸式暗色标题栏、圆角边框与标题栏配色。
    /// 不支持对应 DWM 属性的系统版本或无句柄状态均安全降级为空操作。
    /// </summary>
    internal static class DwmWindowChromeHelper
    {
        private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwaBorderColor = 34;
        private const int DwmwaCaptionColor = 35;
        private const int DwmwaTextColor = 36;
        private const int DwmwcpRound = 2;

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);

        /// <summary>
        /// 是否运行在支持圆角与标题栏着色的 Windows 11（Build >= 22000）上。
        /// </summary>
        internal static bool IsWindows11OrGreater =>
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

        /// <summary>
        /// 将 <see cref="Color"/> 转为 Win32 COLORREF（<c>0x00BBGGRR</c>）。
        /// </summary>
        internal static int ToColorRef(Color color) =>
            color.R | (color.G << 8) | (color.B << 16);

        /// <summary>
        /// 为已创建句柄的顶层窗体应用原生暗色标题栏、Win11 圆角与可选标题栏/边框着色。
        /// </summary>
        internal static void ApplyToForm(
            Form? form,
            bool isDark,
            Color? captionColor = null,
            Color? borderColor = null,
            Color? captionTextColor = null)
        {
            if (form == null || form.IsDisposed || !form.IsHandleCreated || !OperatingSystem.IsWindows())
            {
                return;
            }

            IntPtr hwnd = form.Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            try
            {
                int darkValue = isDark ? 1 : 0;
                int hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkValue, sizeof(int));
                if (hr != 0)
                {
                    _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref darkValue, sizeof(int));
                }

                if (IsWindows11OrGreater)
                {
                    int corner = DwmwcpRound;
                    _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corner, sizeof(int));

                    if (captionColor.HasValue)
                    {
                        int captionRef = ToColorRef(captionColor.Value);
                        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionRef, sizeof(int));
                    }

                    if (borderColor.HasValue)
                    {
                        int borderRef = ToColorRef(borderColor.Value);
                        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref borderRef, sizeof(int));
                    }

                    if (captionTextColor.HasValue)
                    {
                        int textRef = ToColorRef(captionTextColor.Value);
                        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textRef, sizeof(int));
                    }
                }
            }
            catch
            {
                // 旧版系统或受限会话不支持部分 DWM 属性时静默退回默认窗口边框。
            }
        }
    }
}
