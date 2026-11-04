using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Configuration;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using SharpGen.Runtime;

namespace LiteMonitor.Rendering.Gpu.Device;

public enum GpuAvailability
{
    /// <summary>未探测或探测被安全模式/守卫跳过：能力未知，路由以宿主启动事实为准。</summary>
    Unknown,

    /// <summary>存在非软件适配器且设备创建成功。</summary>
    Available,

    /// <summary>设备创建失败（整机级），主题列表可据此标注"本机不可用"。</summary>
    Unavailable
}

public sealed record GpuCapabilityProbeResult(
    GpuAvailability Availability,
    string? ReasonCode);

/// <summary>
/// 本机 GPU 渲染能力的启动期轻量预探测（进程级缓存）。
/// <para>仅用于主题列表"本机不可用"标注与占位预判，**路由决策仍以宿主启动事实为准**；
/// 结论区分整机级（设备创建失败）与显示器级（宿主呈现/捕获失败，不由本探测覆盖）。</para>
/// <para>前置门：SafeMode 之下不探测（直接不可用）；GpuStartupGuard 保守态之下不探测
/// （返回 Unknown，沿用宿主守卫事实，避免绕过崩溃循环防护）。负缓存由显式重试
/// （<see cref="ClearCachedResult"/>）或宿主成功启动后清除。</para>
/// </summary>
public static class GpuCapabilityProbe
{
    private static readonly object Gate = new();
    private static GpuCapabilityProbeResult? _cached;
    private static bool _forcedUnavailableForTesting;

    /// <summary>
    /// 测试注入：替换探测核心（避免 Tier2 测试真实创建 D3D11 设备）。
    /// 生产代码不得设置。
    /// </summary>
    internal static Func<GpuCapabilityProbeResult>? ProbeCoreOverrideForTesting { get; set; }

    /// <summary>测试注入：强制本机判定为"无 GPU"。生产代码不得调用。</summary>
    internal static void ForceUnavailableForTesting()
    {
        lock (Gate)
        {
            _forcedUnavailableForTesting = true;
            _cached = null;
        }
    }

    /// <summary>测试注入：清除全部缓存、强制状态与核心替换。生产代码不得调用。</summary>
    internal static void ResetForTesting()
    {
        lock (Gate)
        {
            _forcedUnavailableForTesting = false;
            _cached = null;
            ProbeCoreOverrideForTesting = null;
        }
    }

    /// <summary>
    /// 清除进程级缓存结论：宿主成功启动（证明能力可用）或用户显式重试时调用。
    /// </summary>
    public static void ClearCachedResult()
    {
        lock (Gate)
        {
            _cached = null;
        }
    }

    public static GpuCapabilityProbeResult Probe()
    {
        lock (Gate)
        {
            if (_forcedUnavailableForTesting)
            {
                return new GpuCapabilityProbeResult(GpuAvailability.Unavailable, "test_forced_unavailable");
            }

            if (_cached is { } cached)
            {
                return cached;
            }

            GpuCapabilityProbeResult result =
                ProbeCoreOverrideForTesting?.Invoke() ?? ProbeCore();
            // 仅缓存确定性结论；Unknown（被守卫/安全模式跳过）不缓存，条件变化后重试。
            if (result.Availability != GpuAvailability.Unknown)
            {
                _cached = result;
            }

            return result;
        }
    }

    private static GpuCapabilityProbeResult ProbeCore()
    {
        if (Program.SafeMode)
        {
            return new GpuCapabilityProbeResult(GpuAvailability.Unavailable, "safe_mode");
        }

        // 崩溃循环防护保守态：不主动创建设备，能力判定交还宿主启动事实。
        if (GpuStartupGuard.Shared.ConservativeForThisProcess)
        {
            return new GpuCapabilityProbeResult(GpuAvailability.Unknown, "gpu_guard_conservative");
        }

        try
        {
            using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
            bool hasHardwareAdapter = false;
            string? lastFailure = null;
            for (uint index = 0; ; index++)
            {
                Result enumerated = factory.EnumAdapters1(index, out IDXGIAdapter1? adapter);
                if (enumerated.Failure || adapter is null)
                {
                    break;
                }

                using (adapter)
                {
                    if ((adapter.Description1.Flags & AdapterFlags.Software) != 0)
                    {
                        continue;
                    }

                    // 逐台硬件适配器冒烟：混合显卡机器上默认适配器可能恰好是坏的那块，
                    // 只测默认适配器会把整机误判为"不可用"。
                    hasHardwareAdapter = true;
                    if (TryCreateDeviceSmoke(adapter, out lastFailure))
                    {
                        return new GpuCapabilityProbeResult(GpuAvailability.Available, null);
                    }
                }
            }

            // 全部硬件适配器都失败才算整机级不可用。
            return new GpuCapabilityProbeResult(
                GpuAvailability.Unavailable,
                hasHardwareAdapter
                    ? lastFailure ?? "gpu_device_initialization_failed"
                    : "gpu_adapter_absent");
        }
        catch (SharpGenException exception)
        {
            // DXGI 工厂创建本身失败（驱动环境异常）：按整机级不可用上报，原因取系统码。
            return new GpuCapabilityProbeResult(
                GpuAvailability.Unavailable,
                $"gpu_device_initialization_failed:{exception.ResultCode.Code}");
        }
        catch (COMException exception)
        {
            return new GpuCapabilityProbeResult(
                GpuAvailability.Unavailable,
                $"gpu_device_initialization_failed:{exception.HResult}");
        }
    }

    private static bool TryCreateDeviceSmoke(IDXGIAdapter? adapter, out string? failure)
    {
        failure = null;
        try
        {
            FeatureLevel[] levels =
            [
                FeatureLevel.Level_11_1,
                FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1,
                FeatureLevel.Level_10_0
            ];
            // ★ 传显式适配器时 DriverType 必须是 Unknown（与生产设备创建同口径）。
            D3D11.D3D11CreateDevice(
                adapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport,
                levels,
                out ID3D11Device? device,
                out ID3D11DeviceContext? _);
            if (device is null)
            {
                failure = "gpu_device_initialization_failed";
                return false;
            }

            device.Dispose();
            return true;
        }
        catch (SharpGenException exception)
        {
            failure = $"gpu_device_initialization_failed:{exception.ResultCode.Code}";
            return false;
        }
        catch (COMException exception)
        {
            failure = $"gpu_device_initialization_failed:{exception.HResult}";
            return false;
        }
    }
}
