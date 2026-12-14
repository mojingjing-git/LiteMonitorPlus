using System.Runtime.InteropServices;
using Vortice.DXGI;

namespace LiteMonitor.Rendering.Gpu.Surface;

/// <summary>
/// 零新增 NuGet 依赖的 DirectComposition 原生 COM 桥接（严格按本机 Windows SDK dcomp.h 虚表槽位）。
/// 用于将 <see cref="AlphaMode.Premultiplied"/> 的合成交换链挂载至带 <c>WS_EX_NOREDIRECTIONBITMAP</c>
/// 样式的顶层 HWND，实现真 8-bit 逐像素透明边缘、外部柔阴影与外部霓虹辉光。
/// </summary>
internal sealed class DirectCompositionBridge : IDisposable
{
    private static readonly Guid IidIDCompositionDevice = new("C37EA93A-E7AA-450D-B16F-9746CB0407F3");

    private IntPtr _devicePtr;
    private IntPtr _targetPtr;
    private IntPtr _visualPtr;
    private bool _disposed;

    private DirectCompositionBridge(IntPtr devicePtr, IntPtr targetPtr, IntPtr visualPtr)
    {
        _devicePtr = devicePtr;
        _targetPtr = targetPtr;
        _visualPtr = visualPtr;
    }

    public static DirectCompositionBridge CreateAndBind(
        IDXGIDevice dxgiDevice,
        IntPtr hwnd,
        IDXGISwapChain1 swapChain)
    {
        ArgumentNullException.ThrowIfNull(dxgiDevice);
        ArgumentNullException.ThrowIfNull(swapChain);
        if (hwnd == IntPtr.Zero)
        {
            throw new ArgumentException("DirectComposition requires a valid top-level HWND.", nameof(hwnd));
        }

        IntPtr devicePtr = IntPtr.Zero;
        IntPtr targetPtr = IntPtr.Zero;
        IntPtr visualPtr = IntPtr.Zero;
        try
        {
            Guid iid = IidIDCompositionDevice;
            ThrowIfFailed(
                DCompositionCreateDevice(dxgiDevice.NativePointer, ref iid, out devicePtr),
                "DCompositionCreateDevice");

            // IDCompositionDevice::CreateTargetForHwnd (slot 6)
            var createTarget = GetVtableDelegate<CreateTargetForHwndDelegate>(devicePtr, 6);
            ThrowIfFailed(
                createTarget(devicePtr, hwnd, topmost: 1, out targetPtr),
                "IDCompositionDevice.CreateTargetForHwnd");

            // IDCompositionDevice::CreateVisual (slot 7)
            var createVisual = GetVtableDelegate<CreateVisualDelegate>(devicePtr, 7);
            ThrowIfFailed(
                createVisual(devicePtr, out visualPtr),
                "IDCompositionDevice.CreateVisual");

            // IDCompositionVisual::SetContent (slot 15)
            var setContent = GetVtableDelegate<SetContentDelegate>(visualPtr, 15);
            ThrowIfFailed(
                setContent(visualPtr, swapChain.NativePointer),
                "IDCompositionVisual.SetContent");

            // IDCompositionTarget::SetRoot (slot 3)
            var setRoot = GetVtableDelegate<SetRootDelegate>(targetPtr, 3);
            ThrowIfFailed(
                setRoot(targetPtr, visualPtr),
                "IDCompositionTarget.SetRoot");

            // IDCompositionDevice::Commit (slot 3)
            var commit = GetVtableDelegate<CommitDelegate>(devicePtr, 3);
            ThrowIfFailed(commit(devicePtr), "IDCompositionDevice.Commit");

            DirectCompositionBridge bridge = new(devicePtr, targetPtr, visualPtr);
            devicePtr = IntPtr.Zero;
            targetPtr = IntPtr.Zero;
            visualPtr = IntPtr.Zero;
            return bridge;
        }
        finally
        {
            ReleaseCom(ref visualPtr);
            ReleaseCom(ref targetPtr);
            ReleaseCom(ref devicePtr);
        }
    }

    public void Commit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var commit = GetVtableDelegate<CommitDelegate>(_devicePtr, 3);
        ThrowIfFailed(commit(_devicePtr), "IDCompositionDevice.Commit");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (_visualPtr != IntPtr.Zero)
            {
                var setContent = GetVtableDelegate<SetContentDelegate>(_visualPtr, 15);
                setContent(_visualPtr, IntPtr.Zero);
            }
            if (_targetPtr != IntPtr.Zero)
            {
                var setRoot = GetVtableDelegate<SetRootDelegate>(_targetPtr, 3);
                setRoot(_targetPtr, IntPtr.Zero);
            }
            if (_devicePtr != IntPtr.Zero)
            {
                var commit = GetVtableDelegate<CommitDelegate>(_devicePtr, 3);
                commit(_devicePtr);
            }
        }
        catch
        {
            // 退出或设备丢失路径不得抛出二次异常
        }
        finally
        {
            ReleaseCom(ref _visualPtr);
            ReleaseCom(ref _targetPtr);
            ReleaseCom(ref _devicePtr);
        }
    }

    private static TDelegate GetVtableDelegate<TDelegate>(IntPtr comPtr, int slotIndex)
        where TDelegate : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(fnPtr);
    }

    private static void ReleaseCom(ref IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
        {
            Marshal.Release(ptr);
            ptr = IntPtr.Zero;
        }
    }

    private static void ThrowIfFailed(int hr, string callName)
    {
        if (hr < 0)
        {
            Marshal.ThrowExceptionForHR(hr);
            throw new COMException($"{callName} failed with HRESULT 0x{hr:X8}.", hr);
        }
    }

    [DllImport("dcomp.dll", ExactSpelling = true)]
    private static extern int DCompositionCreateDevice(
        IntPtr dxgiDevice,
        ref Guid iid,
        out IntPtr dcompositionDevice);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CommitDelegate(IntPtr device);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateTargetForHwndDelegate(IntPtr device, IntPtr hwnd, int topmost, out IntPtr target);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int CreateVisualDelegate(IntPtr device, out IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetRootDelegate(IntPtr target, IntPtr visual);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int SetContentDelegate(IntPtr visual, IntPtr content);
}
