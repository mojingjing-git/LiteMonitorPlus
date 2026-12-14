using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;
using LiteMonitor.src.Core.Scenarios;
using LiteMonitor.Rendering.Power;
using LiteMonitor.src.Core;

namespace LiteMonitor.UI.Helpers
{
    public readonly record struct FullscreenActivityState(
        bool IsAnyMonitorFullscreen,
        bool CoversWindowMonitor);

    public interface IFullscreenActivityDetector
    {
        FullscreenActivityState Detect(IntPtr windowHandle);
    }

    public enum FullscreenEcoMode
    {
        Normal = 0,
        SecondaryMonitorEco = 1,
        OccludedPaused = 2
    }

    /// <summary>
    /// 基于 SHQueryUserNotificationState 与前台窗体 DWM 扩展边界的全屏应用/游戏检测器。
    /// 自动排除桌面壳窗体（Progman / WorkerW / Shell_TrayWnd）与本进程自身窗体。
    /// </summary>
    public sealed class Win32FullscreenActivityDetector : IFullscreenActivityDetector
    {
        public static readonly Win32FullscreenActivityDetector Instance = new();

        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

        public FullscreenActivityState Detect(IntPtr windowHandle)
        {
            bool coversOwn = IsWindowCoveredByFullscreen(windowHandle);
            if (coversOwn)
            {
                return new FullscreenActivityState(IsAnyMonitorFullscreen: true, CoversWindowMonitor: true);
            }

            bool anyFullscreen = IsForegroundWindowFullscreenOnAnyMonitor(windowHandle) ||
                                 IsShellNotificationFullscreen();
            return new FullscreenActivityState(IsAnyMonitorFullscreen: anyFullscreen, CoversWindowMonitor: false);
        }

        public static bool IsWindowCoveredByFullscreen(IntPtr ourHandle)
        {
            if (ourHandle == IntPtr.Zero) return false;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (!IsExternalAppWindow(fg, ourHandle)) return false;
                if (!TryGetWindowBounds(fg, out Rectangle fgRect)) return false;

                Screen? ourScreen = Screen.FromHandle(ourHandle);
                if (ourScreen == null) return false;
                return RectCoversBounds(fgRect, ourScreen.Bounds);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsForegroundWindowFullscreenOnAnyMonitor(IntPtr ourHandle)
        {
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (!IsExternalAppWindow(fg, ourHandle)) return false;
                if (!TryGetWindowBounds(fg, out Rectangle fgRect)) return false;

                Screen? fgScreen = Screen.FromHandle(fg);
                if (fgScreen == null) return false;
                return RectCoversBounds(fgRect, fgScreen.Bounds);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsShellNotificationFullscreen()
        {
            try
            {
                if (SHQueryUserNotificationState(out int state) != 0) return false;
                // 2 = QUNS_BUSY, 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 4 = QUNS_PRESENTATION_MODE
                return state is 2 or 3 or 4;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsExternalAppWindow(IntPtr hwnd, IntPtr ourHandle)
        {
            if (hwnd == IntPtr.Zero || hwnd == ourHandle) return false;
            if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return false;

            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0 || pid == CurrentProcessId) return false;

            var cls = new StringBuilder(64);
            int len = GetClassName(hwnd, cls, cls.Capacity);
            if (len > 0)
            {
                string className = cls.ToString();
                if (string.Equals(className, "Progman", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(className, "WorkerW", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(className, "Shell_TrayWnd", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(className, "Shell_SecondaryTrayWnd", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryGetWindowBounds(IntPtr hwnd, out Rectangle bounds)
        {
            if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0 &&
                dwmRect.Right > dwmRect.Left && dwmRect.Bottom > dwmRect.Top)
            {
                bounds = Rectangle.FromLTRB(dwmRect.Left, dwmRect.Top, dwmRect.Right, dwmRect.Bottom);
                return true;
            }

            if (GetWindowRect(hwnd, out RECT rc) && rc.Right > rc.Left && rc.Bottom > rc.Top)
            {
                bounds = Rectangle.FromLTRB(rc.Left, rc.Top, rc.Right, rc.Bottom);
                return true;
            }

            bounds = Rectangle.Empty;
            return false;
        }

        private static bool RectCoversBounds(Rectangle rect, Rectangle monitorBounds) =>
            rect.Left <= monitorBounds.Left + 2 &&
            rect.Top <= monitorBounds.Top + 2 &&
            rect.Right >= monitorBounds.Right - 2 &&
            rect.Bottom >= monitorBounds.Bottom - 2;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
        [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int pquns);
    }

    /// <summary>
    /// 全屏游戏自动省电/临时情景协调器（纯迟滞状态机 + 防落盘护栏）。
    /// - 进入全屏需连续满足 2.0s，退出需连续满足 2.5s，消除 Alt-Tab / 加载画面抖动；
    /// - 同屏被全屏遮挡 -> OccludedPaused（暂停实时捕获与 GPU 帧定时器）；
    /// - 副屏可见 -> SecondaryMonitorEco（自动降档 Eco 帧率 + 可选纯内存临时情景）；
    /// - 任何后台 Settings.Save 通过 TransientSaveSanitizer 自动剥离临时情景覆写，绝不污染 settings.json。
    /// </summary>
    public sealed class FullscreenEcoCoordinator
    {
        private readonly IFullscreenActivityDetector _detector;
        private readonly TimeProvider _time;
        private readonly TimeSpan _enterDelay;
        private readonly TimeSpan _exitDelay;

        private FullscreenEcoMode _activeMode = FullscreenEcoMode.Normal;
        private FullscreenEcoMode _pendingMode = FullscreenEcoMode.Normal;
        private DateTimeOffset? _pendingSince;

        private ScenarioSettingsProjection? _savedBaselineProjection;
        private Settings? _boundSettings;

        public FullscreenEcoCoordinator(
            IFullscreenActivityDetector? detector = null,
            TimeProvider? timeProvider = null,
            TimeSpan? enterDelay = null,
            TimeSpan? exitDelay = null)
        {
            _detector = detector ?? Win32FullscreenActivityDetector.Instance;
            _time = timeProvider ?? TimeProvider.System;
            _enterDelay = enterDelay ?? TimeSpan.FromSeconds(2.0);
            _exitDelay = exitDelay ?? TimeSpan.FromSeconds(2.5);
        }

        public FullscreenEcoMode ActiveMode => _activeMode;

        public bool HasActiveTransientScenario => _savedBaselineProjection is not null;

        public static PowerMode ParsePowerMode(string? raw)
        {
            if (string.Equals(raw, "Off", StringComparison.OrdinalIgnoreCase)) return PowerMode.Off;
            if (string.Equals(raw, "Eco", StringComparison.OrdinalIgnoreCase)) return PowerMode.Eco;
            return PowerMode.Auto;
        }

        public PowerMode ResolveEffectivePowerMode(Settings cfg)
        {
            PowerMode configured = ParsePowerMode(cfg.PowerMode);
            if (_activeMode != FullscreenEcoMode.Normal)
            {
                return PowerMode.Eco;
            }

            return configured;
        }

        public bool Step(IntPtr windowHandle, bool autoEcoEnabled, out FullscreenEcoMode previousMode, out FullscreenEcoMode newMode)
        {
            previousMode = _activeMode;
            newMode = _activeMode;

            FullscreenEcoMode rawTarget = FullscreenEcoMode.Normal;
            if (autoEcoEnabled && windowHandle != IntPtr.Zero)
            {
                FullscreenActivityState state = _detector.Detect(windowHandle);
                if (state.CoversWindowMonitor)
                {
                    rawTarget = FullscreenEcoMode.OccludedPaused;
                }
                else if (state.IsAnyMonitorFullscreen)
                {
                    rawTarget = FullscreenEcoMode.SecondaryMonitorEco;
                }
            }

            if (rawTarget == _activeMode)
            {
                _pendingMode = _activeMode;
                _pendingSince = null;
                return false;
            }

            DateTimeOffset now = _time.GetUtcNow();
            if (rawTarget != _pendingMode)
            {
                _pendingMode = rawTarget;
                _pendingSince = now;
                return false;
            }

            TimeSpan requiredDelay = rawTarget == FullscreenEcoMode.Normal ? _exitDelay : _enterDelay;
            if (_pendingSince.HasValue && (now - _pendingSince.Value) >= requiredDelay)
            {
                _activeMode = rawTarget;
                _pendingSince = null;
                newMode = _activeMode;
                return true;
            }

            return false;
        }

        public void BeginTransientScenario(Settings cfg, ScenarioSettingsProjection targetProjection)
        {
            ArgumentNullException.ThrowIfNull(cfg);
            ArgumentNullException.ThrowIfNull(targetProjection);

            if (_savedBaselineProjection is null)
            {
                _savedBaselineProjection = ScenarioProjection.Capture(cfg);
                _boundSettings = cfg;
                SettingsHelper.TransientSaveSanitizer = SanitizeForDiskSave;
            }

            ScenarioProjection.ApplyTo(cfg, targetProjection);
        }

        public bool RestoreTransientScenario(Settings cfg)
        {
            ScenarioSettingsProjection? baseline = _savedBaselineProjection;
            if (baseline is null)
            {
                return false;
            }

            _savedBaselineProjection = null;
            _boundSettings = null;
            if (SettingsHelper.TransientSaveSanitizer == (Func<Settings, Settings>)SanitizeForDiskSave)
            {
                SettingsHelper.TransientSaveSanitizer = null;
            }

            ScenarioProjection.ApplyTo(cfg, baseline);
            return true;
        }

        /// <summary>用户主动编辑设置或手动切主题时取消待还原基线，确保用户意图优先。</summary>
        public void CancelPendingRestoreOnUserEdit()
        {
            _savedBaselineProjection = null;
            _boundSettings = null;
            if (SettingsHelper.TransientSaveSanitizer == (Func<Settings, Settings>)SanitizeForDiskSave)
            {
                SettingsHelper.TransientSaveSanitizer = null;
            }
        }

        private Settings SanitizeForDiskSave(Settings candidate)
        {
            ScenarioSettingsProjection? baseline = _savedBaselineProjection;
            if (baseline is null || !ReferenceEquals(candidate, _boundSettings))
            {
                return candidate;
            }

            Settings sanitized = candidate.DeepClone();
            ScenarioProjection.ApplyTo(sanitized, baseline);
            return sanitized;
        }
    }
}
