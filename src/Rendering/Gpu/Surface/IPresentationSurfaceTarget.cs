using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace LiteMonitor.Rendering.Gpu.Surface;

public enum SurfaceTargetKind
{
    /// <summary>传统窗口交换链（<c>CreateSwapChainForHwnd</c> + <c>AlphaMode.Ignore</c>），供子控件预览与测试 HWND 使用。</summary>
    HwndSwapChain = 0,

    /// <summary>DirectComposition 逐像素透明交换链（<c>CreateSwapChainForComposition</c> + <c>AlphaMode.Premultiplied</c>），供顶层主面板使用。</summary>
    DirectComposition = 1,

    /// <summary>零 HWND 纯离屏表面（供导出、预览缓存与 CLI 无头渲染使用）。</summary>
    Offscreen = 2
}

/// <summary>
/// GPU 呈现目标统一抽象：屏蔽顶层 DirectComposition、子控件 HwndSwapChain 与无头 Offscreen 差异，
/// 使三者共享 100% 同一多 Pass GPU Render Graph。
/// </summary>
public interface IPresentationSurfaceTarget : IDisposable
{
    SurfaceTargetKind Kind { get; }

    IntPtr WindowHandle { get; }

    int Width { get; }

    int Height { get; }

    /// <summary>目标表面是否接受预乘透明 Alpha（true = DirectComposition / 透明离屏；false = 不透明 Hwnd）。</summary>
    bool SupportsPremultipliedAlpha { get; }

    /// <summary>将最终输出纹理复制到目标表面并提交呈现（Offscreen 为无操作）。</summary>
    void PresentFrom(ID3D11DeviceContext context, ID3D11Texture2D outputTexture, uint syncInterval);

    /// <summary>安全调整表面物理尺寸（失败时保持旧尺寸有效）。</summary>
    void Resize(int physicalWidth, int physicalHeight);

    /// <summary>尝试获取合成器帧统计（Offscreen 返回 false，不抛出异常）。</summary>
    bool TryGetFrameStatistics(out FrameStatistics statistics);
}

internal sealed class HwndSwapChainTarget : IPresentationSurfaceTarget
{
    private readonly IDXGIFactory2 _factory;
    private readonly IDXGISwapChain1 _swapChain;
    private readonly GpuResourceLedger _ledger;
    private readonly GpuResourceLease _lease;
    private int _width;
    private int _height;
    private bool _disposed;

    public HwndSwapChainTarget(
        D3D11DeviceService deviceService,
        GpuResourceLedger ledger,
        IntPtr windowHandle,
        int width,
        int height,
        RenderGenerations generations)
    {
        _ledger = ledger;
        WindowHandle = windowHandle;
        _width = width;
        _height = height;

        using IDXGIDevice dxgiDevice = deviceService.Device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        _factory = adapter.GetParent<IDXGIFactory2>();

        SwapChainDescription1 desc = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Ignore,
            Flags = SwapChainFlags.None
        };

        _lease = ledger.Reserve(
            GpuResourceKind.SwapChain,
            bytes: (long)width * height * 4 * 2,
            "production-hwnd-swap-chain",
            generations);
        try
        {
            _swapChain = _factory.CreateSwapChainForHwnd(
                deviceService.Device,
                windowHandle,
                desc,
                null,
                null);
            _factory.MakeWindowAssociation(windowHandle, WindowAssociationFlags.IgnoreAltEnter);
        }
        catch
        {
            _lease.Dispose();
            _factory.Dispose();
            throw;
        }
    }

    public SurfaceTargetKind Kind => SurfaceTargetKind.HwndSwapChain;
    public IntPtr WindowHandle { get; }
    public int Width => _width;
    public int Height => _height;
    public bool SupportsPremultipliedAlpha => false;

    public void PresentFrom(ID3D11DeviceContext context, ID3D11Texture2D outputTexture, uint syncInterval)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        context.CopyResource(backBuffer, outputTexture);
        _swapChain.Present(syncInterval, PresentFlags.None).CheckError();
    }

    public void Resize(int physicalWidth, int physicalHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long oldBytes = _lease.Bytes;
        long newBytes = (long)physicalWidth * physicalHeight * 4 * 2;
        _ledger.ResizeLease(_lease, newBytes);
        try
        {
            _swapChain.ResizeBuffers(
                2,
                (uint)physicalWidth,
                (uint)physicalHeight,
                Format.B8G8R8A8_UNorm,
                SwapChainFlags.None).CheckError();
            _width = physicalWidth;
            _height = physicalHeight;
        }
        catch
        {
            _ledger.ResizeLease(_lease, oldBytes);
            throw;
        }
    }

    public bool TryGetFrameStatistics(out FrameStatistics statistics)
    {
        if (_disposed)
        {
            statistics = default;
            return false;
        }

        return _swapChain.GetFrameStatistics(out statistics).Success;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _swapChain.Dispose();
        _factory.Dispose();
        _lease.Dispose();
    }
}

internal sealed class CompositionSwapChainTarget : IPresentationSurfaceTarget
{
    private readonly IDXGIFactory2 _factory;
    private readonly IDXGISwapChain1 _swapChain;
    private readonly DirectCompositionBridge _bridge;
    private readonly GpuResourceLedger _ledger;
    private readonly GpuResourceLease _lease;
    private int _width;
    private int _height;
    private bool _disposed;

    public CompositionSwapChainTarget(
        D3D11DeviceService deviceService,
        GpuResourceLedger ledger,
        IntPtr windowHandle,
        int width,
        int height,
        RenderGenerations generations)
    {
        _ledger = ledger;
        WindowHandle = windowHandle;
        _width = width;
        _height = height;

        using IDXGIDevice dxgiDevice = deviceService.Device.QueryInterface<IDXGIDevice>();
        using IDXGIAdapter adapter = dxgiDevice.GetAdapter();
        _factory = adapter.GetParent<IDXGIFactory2>();

        SwapChainDescription1 desc = new()
        {
            Width = (uint)width,
            Height = (uint)height,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied,
            Flags = SwapChainFlags.None
        };

        _lease = ledger.Reserve(
            GpuResourceKind.SwapChain,
            bytes: (long)width * height * 4 * 2,
            "production-dcomp-swap-chain",
            generations);
        try
        {
            _swapChain = _factory.CreateSwapChainForComposition(
                deviceService.Device,
                desc,
                null);
            _bridge = DirectCompositionBridge.CreateAndBind(dxgiDevice, windowHandle, _swapChain);
        }
        catch
        {
            _swapChain?.Dispose();
            _lease.Dispose();
            _factory.Dispose();
            throw;
        }
    }

    public SurfaceTargetKind Kind => SurfaceTargetKind.DirectComposition;
    public IntPtr WindowHandle { get; }
    public int Width => _width;
    public int Height => _height;
    public bool SupportsPremultipliedAlpha => true;

    public void PresentFrom(ID3D11DeviceContext context, ID3D11Texture2D outputTexture, uint syncInterval)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        using ID3D11Texture2D backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        context.CopyResource(backBuffer, outputTexture);
        _swapChain.Present(syncInterval, PresentFlags.None).CheckError();
        _bridge.Commit();
    }

    public void Resize(int physicalWidth, int physicalHeight)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        long oldBytes = _lease.Bytes;
        long newBytes = (long)physicalWidth * physicalHeight * 4 * 2;
        _ledger.ResizeLease(_lease, newBytes);
        try
        {
            _swapChain.ResizeBuffers(
                2,
                (uint)physicalWidth,
                (uint)physicalHeight,
                Format.B8G8R8A8_UNorm,
                SwapChainFlags.None).CheckError();
            _bridge.Commit();
            _width = physicalWidth;
            _height = physicalHeight;
        }
        catch
        {
            _ledger.ResizeLease(_lease, oldBytes);
            throw;
        }
    }

    public bool TryGetFrameStatistics(out FrameStatistics statistics)
    {
        if (_disposed)
        {
            statistics = default;
            return false;
        }

        return _swapChain.GetFrameStatistics(out statistics).Success;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bridge.Dispose();
        _swapChain.Dispose();
        _factory.Dispose();
        _lease.Dispose();
    }
}

internal sealed class OffscreenSurfaceTarget : IPresentationSurfaceTarget
{
    private int _width;
    private int _height;

    public OffscreenSurfaceTarget(int width, int height, bool transparentAlpha = true)
    {
        _width = width;
        _height = height;
        SupportsPremultipliedAlpha = transparentAlpha;
    }

    public SurfaceTargetKind Kind => SurfaceTargetKind.Offscreen;
    public IntPtr WindowHandle => IntPtr.Zero;
    public int Width => _width;
    public int Height => _height;
    public bool SupportsPremultipliedAlpha { get; }

    public void PresentFrom(ID3D11DeviceContext context, ID3D11Texture2D outputTexture, uint syncInterval)
    {
        // 纯离屏表面无需提交至 DWM，输出直接保留在渲染图的 OutputTex 中供回读。
        context.Flush();
    }

    public void Resize(int physicalWidth, int physicalHeight)
    {
        _width = physicalWidth;
        _height = physicalHeight;
    }

    public bool TryGetFrameStatistics(out FrameStatistics statistics)
    {
        statistics = default;
        return false;
    }

    public void Dispose()
    {
    }
}
