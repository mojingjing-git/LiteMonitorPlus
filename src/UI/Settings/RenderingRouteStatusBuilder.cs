using System.Collections.Generic;

namespace LiteMonitor.src.UI.SettingsPage
{
    /// <summary>
    /// 「渲染路线」页状态行的种类。每类对应可本地化文案键（<c>Menu.RouteStatus.*</c>）；
    /// <see cref="RenderingRouteStatusLine.Detail"/> 携带原样原因码/诊断码，供排障追加显示。
    /// </summary>
    public enum RenderingRouteStatusKind
    {
        /// <summary>GPU 呈现运行中。</summary>
        GpuRunning,

        /// <summary>实时桌面背景运行中（WDA 排除生效）。</summary>
        LiveBackgroundOn,

        /// <summary>GPU 运行中但使用固定背景（实时背景未开启）。</summary>
        LiveBackgroundOff,

        /// <summary>实时背景已开启但暂不可用（捕获失败/回退），Detail = 原因码。</summary>
        LiveBackgroundUnavailable,

        /// <summary>GPU 呈现未运行。Detail = 原因码（safe_mode / 运行失败码等），可为 null。</summary>
        NotStarted,

        /// <summary>GPU 启动守卫处于保守状态，需要用户显式重试。Detail = 守卫原因码。</summary>
        GpuGuardConservative,

        /// <summary>GPU 渲染在本机不可用（安全模式 / 配置非法 / 设备创建失败）：面板显示占位。Detail = 原因码。</summary>
        GpuThemeUnavailable,

        /// <summary>GPU 渲染暂不可用且启动重试已安排（延迟重试窗口内）。Detail = 原因码。</summary>
        GpuThemeRetrying,

        /// <summary>当前窗口为分层窗口（WS_EX_LAYERED）——不影响实时背景，仅诊断展示。</summary>
        LayeredDiagnostic
    }

    public sealed record RenderingRouteStatusLine(RenderingRouteStatusKind Kind, string? Detail);

    /// <summary>构建状态行所需的纯数据快照（无 WinForms 依赖）。</summary>
    public sealed record RenderingRouteStatusSnapshot(
        bool ThemeUsesGpuMaterial,
        bool PresentationActive,
        bool LiveBackgroundActive,
        bool LiveBackgroundRequested,
        string? RuntimeFailure,
        string? FallbackCode,
        bool WindowIsLayered,
        bool GpuGuardConservative = false,
        string? GpuGuardStatusCode = null,
        bool ThemeUnavailable = false,
        bool GpuRetryPending = false)
    {
        public string? FailureOrFallbackCode => RuntimeFailure ?? FallbackCode;
    }

    /// <summary>「渲染路线」页路线总览卡的状态行聚合器（纯函数）。</summary>
    public static class RenderingRouteStatusBuilder
    {
        public static IReadOnlyList<RenderingRouteStatusLine> Build(RenderingRouteStatusSnapshot s)
        {
            var lines = new List<RenderingRouteStatusLine>();

            if (!s.ThemeUsesGpuMaterial)
            {
                lines.Add(new(
                    RenderingRouteStatusKind.GpuThemeUnavailable,
                    s.FailureOrFallbackCode ?? "rendering_configuration_invalid"));
                if (s.GpuGuardConservative)
                {
                    lines.Add(new(
                        RenderingRouteStatusKind.GpuGuardConservative,
                        s.GpuGuardStatusCode ?? "gpu_startup_guard_previous_attempt_unclean"));
                }
                if (s.WindowIsLayered)
                {
                    lines.Add(new(RenderingRouteStatusKind.LayeredDiagnostic, null));
                }
                return lines;
            }

            if (s.ThemeUnavailable)
            {
                lines.Add(new(
                    s.GpuRetryPending
                        ? RenderingRouteStatusKind.GpuThemeRetrying
                        : RenderingRouteStatusKind.GpuThemeUnavailable,
                    s.FailureOrFallbackCode));
                if (s.GpuGuardConservative)
                {
                    lines.Add(new(
                        RenderingRouteStatusKind.GpuGuardConservative,
                        s.GpuGuardStatusCode ?? "gpu_startup_guard_previous_attempt_unclean"));
                }
            }
            else if (!s.PresentationActive)
            {
                lines.Add(new(RenderingRouteStatusKind.NotStarted, s.FailureOrFallbackCode));
                if (s.GpuGuardConservative)
                {
                    lines.Add(new(
                        RenderingRouteStatusKind.GpuGuardConservative,
                        s.GpuGuardStatusCode ?? "gpu_startup_guard_previous_attempt_unclean"));
                }
            }
            else
            {
                lines.Add(new(RenderingRouteStatusKind.GpuRunning, null));
                if (s.LiveBackgroundActive)
                {
                    lines.Add(new(RenderingRouteStatusKind.LiveBackgroundOn, null));
                }
                else if (s.LiveBackgroundRequested)
                {
                    lines.Add(new(
                        RenderingRouteStatusKind.LiveBackgroundUnavailable,
                        s.FailureOrFallbackCode));
                }
                else
                {
                    lines.Add(new(RenderingRouteStatusKind.LiveBackgroundOff, null));
                }
            }

            if (s.WindowIsLayered)
            {
                lines.Add(new(RenderingRouteStatusKind.LayeredDiagnostic, null));
            }

            return lines;
        }
    }
}
