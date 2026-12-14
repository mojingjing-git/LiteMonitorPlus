using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace LiteMonitor.UI.Helpers
{
    /// <summary>
    /// Windows 11/10 原生窗口框架 DWM 与滚动条明暗适配器：
    /// 同步沉浸式暗色标题栏、Win11 圆角边框、标题栏配色，以及 Win32 原生控件滚动条深浅主题。
    /// 不支持对应属性的系统版本或无句柄状态均安全降级为空操作。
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

        private const int PreferredAppModeAllowDark = 1;
        private const int WmThemeChanged = 0x031A;
        private const uint SwpNoMove = 0x0002;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoZOrder = 0x0004;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpFrameChanged = 0x0020;

        private sealed class ScrollBarThemeSubscription
        {
            public bool IsDark;
        }

        private static int s_preferredAppModeInitialized;
        private static readonly ConditionalWeakTable<Control, ScrollBarThemeSubscription> s_subscriptions = new();

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int pvAttribute, int cbAttribute);

        [DllImport("uxtheme.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string? pszSubAppName, string? pszSubIdList);

        [DllImport("uxtheme.dll", EntryPoint = "#133", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowDarkModeForWindow(IntPtr hWnd, [MarshalAs(UnmanagedType.Bool)] bool allow);

        [DllImport("uxtheme.dll", EntryPoint = "#135", SetLastError = true)]
        private static extern int SetPreferredAppMode(int appMode);

        [DllImport("uxtheme.dll", EntryPoint = "#136", SetLastError = true)]
        private static extern void FlushMenuThemes();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(
            IntPtr hWnd,
            IntPtr hWndInsertAfter,
            int x,
            int y,
            int cx,
            int cy,
            uint uFlags);

        /// <summary>
        /// 是否运行在支持圆角与标题栏着色的 Windows 11（Build >= 22000）上。
        /// </summary>
        internal static bool IsWindows11OrGreater =>
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

        /// <summary>
        /// 是否运行在支持深色滚动条与 AllowDark 的 Windows 10 1903+（Build >= 18362）上。
        /// </summary>
        internal static bool SupportsDarkScrollBars =>
            OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);

        /// <summary>
        /// 将 <see cref="Color"/> 转为 Win32 COLORREF（<c>0x00BBGGRR</c>）。
        /// </summary>
        internal static int ToColorRef(Color color) =>
            color.R | (color.G << 8) | (color.B << 16);

        private static void EnsureDarkThemeSupport()
        {
            if (!SupportsDarkScrollBars) return;
            if (Interlocked.Exchange(ref s_preferredAppModeInitialized, 1) != 0) return;
            try
            {
                _ = SetPreferredAppMode(PreferredAppModeAllowDark);
                FlushMenuThemes();
            }
            catch
            {
                // 旧版系统或受限会话不支持未公开序数时静默退回。
            }
        }

        private static bool ShouldApplyScrollBarTheme(Control control) =>
            control is ScrollableControl
                or ListBox
                or ComboBox
                or TreeView
                or ListView
                or TextBoxBase
                or DataGridView;

        private static void ApplyScrollBarThemeToHandle(IntPtr hwnd, bool isDark, bool isComboBox = false)
        {
            if (hwnd == IntPtr.Zero || !SupportsDarkScrollBars) return;
            try
            {
                EnsureDarkThemeSupport();
                _ = AllowDarkModeForWindow(hwnd, isDark);
                string themeName = isDark
                    ? (isComboBox ? "DarkMode_CFD" : "DarkMode_Explorer")
                    : "Explorer";
                _ = SetWindowTheme(hwnd, themeName, null);
                _ = SendMessage(hwnd, WmThemeChanged, IntPtr.Zero, IntPtr.Zero);
                _ = SetWindowPos(
                    hwnd,
                    IntPtr.Zero,
                    0, 0, 0, 0,
                    SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | SwpFrameChanged);
            }
            catch
            {
                // 静默降级，不中断控件显示。
            }
        }

        /// <summary>
        /// 为控件树中所有带原生滚动条的控件同步 Windows 深/浅色滚动条主题；
        /// 尚未创建句柄或后续重建句柄的控件会在 HandleCreated 时自动补应用。
        /// </summary>
        internal static void ApplyControlTreeScrollBarTheme(Control? root, bool isDark)
        {
            if (root == null || root.IsDisposed || !SupportsDarkScrollBars)
            {
                return;
            }

            EnsureDarkThemeSupport();
            ApplyRecursive(root, isDark);
        }

        private static void ApplyRecursive(Control control, bool isDark)
        {
            if (control.IsDisposed) return;

            if (ShouldApplyScrollBarTheme(control))
            {
                if (!s_subscriptions.TryGetValue(control, out ScrollBarThemeSubscription? state))
                {
                    state = new ScrollBarThemeSubscription { IsDark = isDark };
                    s_subscriptions.Add(control, state);
                    control.HandleCreated += (sender, _) =>
                    {
                        if (sender is Control ctrl && !ctrl.IsDisposed && ctrl.IsHandleCreated &&
                            s_subscriptions.TryGetValue(ctrl, out ScrollBarThemeSubscription? current))
                        {
                            ApplyScrollBarThemeToHandle(ctrl.Handle, current.IsDark, ctrl is ComboBox);
                        }
                    };
                }
                else
                {
                    state.IsDark = isDark;
                }

                if (control.IsHandleCreated)
                {
                    ApplyScrollBarThemeToHandle(control.Handle, isDark, control is ComboBox);
                }
            }

            foreach (Control child in control.Controls)
            {
                ApplyRecursive(child, isDark);
            }
        }

        /// <summary>
        /// 为已创建句柄的顶层窗体应用原生暗色标题栏、Win11 圆角、可选标题栏/边框着色与控件树滚动条明暗主题。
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
                EnsureDarkThemeSupport();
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

            ApplyControlTreeScrollBarTheme(form, isDark);
        }
    }
}
