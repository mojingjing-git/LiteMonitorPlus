using System.Diagnostics;
using System.Text.Json.Nodes;

namespace LiteMonitor.PerformanceProbe;

/// <summary>
/// 单设备 Update 成本微基准：定位到具体硬件对象的更新开销。
/// </summary>
internal static class MicroBenchmarks
{
    public static JsonArray RunDeviceUpdateBench(ProbeEnvironment env, int callsPerDevice)
    {
        var results = new JsonArray();
        var hardware = env.Monitor.ComputerInstance.Hardware;
        using var process = Process.GetCurrentProcess();

        foreach (var hw in hardware)
        {
            MeasureDevice(env, process, results, hw, hw.Name, hw.HardwareType.ToString(), callsPerDevice);
            foreach (var sub in hw.SubHardware)
                MeasureDevice(env, process, results, sub, $"{hw.Name} / {sub.Name}", sub.HardwareType.ToString(), callsPerDevice);
        }
        return results;
    }

    private static void MeasureDevice(ProbeEnvironment env, Process process, JsonArray results,
        LibreHardwareMonitor.Hardware.IHardware hw, string name, string type, int calls)
    {
        try
        {
            for (int i = 0; i < 3; i++) hw.Update();  // 预热

            double cpuBefore = process.TotalProcessorTime.TotalMilliseconds;
            var clock = Stopwatch.StartNew();
            for (int i = 0; i < calls; i++) hw.Update();
            clock.Stop();
            process.Refresh();
            double cpuAfter = process.TotalProcessorTime.TotalMilliseconds;

            results.Add(new JsonObject
            {
                ["kind"] = "device_update_cost",
                ["device"] = name,
                ["type"] = type,
                ["calls"] = calls,
                ["wallMsPerUpdate"] = Math.Round(clock.Elapsed.TotalMilliseconds / calls, 3),
                ["cpuMsPerUpdate"] = Math.Round((cpuAfter - cpuBefore) / calls, 3),
            });
        }
        catch (Exception ex)
        {
            results.Add(new JsonObject
            {
                ["kind"] = "device_update_cost",
                ["device"] = name,
                ["type"] = type,
                ["error"] = $"{ex.GetType().Name}: {ex.Message}",
            });
        }
    }
}
