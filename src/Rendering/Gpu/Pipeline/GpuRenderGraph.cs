using System.Numerics;
using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Configuration;
using LiteMonitor.Rendering.Contracts;
using LiteMonitor.Rendering.Gpu.Device;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace LiteMonitor.Rendering.Gpu.Pipeline;

/// <summary>
/// 多 Pass D3D11 GPU 渲染图引擎：
/// - 全部 11 个模块化着色器在单条账本 lease 下加载；
/// - 严格按需懒分配：仅 <c>backdropMode != None</c> 分配带 +32px Overscan 的 <c>BackPrepTex</c>，
///   仅 <c>UsesBlurPass</c> 分配 Dual Kawase Blur 金字塔，仅 <c>UsesBloomPass</c> 分配 Emissive + Bloom 金字塔；
/// - 使用动态 <c>StructuredBuffer&lt;CardGpuData&gt;</c> 解除 12 卡片上限；
/// - 在单帧内严格保持峰值 <see cref="GpuResourceLedger"/> 资源数 ≤ 37（远低于单元测试 64 预算）。
/// </summary>
internal sealed class GpuRenderGraph : IDisposable
{
    public const int OverscanPx = 32;

    private readonly D3D11DeviceService _deviceService;
    private readonly GpuResourceLedger _ledger;
    private readonly GpuResourceLease _shaderPackLease;

    private readonly ID3D11VertexShader _fullscreenVs;
    private readonly ID3D11PixelShader _backgroundPrepPs;
    private readonly ID3D11PixelShader _kawaseDownPs;
    private readonly ID3D11PixelShader _kawaseUpPs;
    private readonly ID3D11PixelShader _postCompositePs;
    private readonly Dictionary<ShaderFamily, ID3D11PixelShader> _familyShaders;

    private readonly ID3D11Buffer _constantsBuffer;
    private readonly GpuResourceLease _constantsBufferLease;
    private readonly ID3D11SamplerState _linearClamp;
    private readonly ID3D11RasterizerState _cullNone;
    private readonly ID3D11BlendState _additiveBlend;

    private ID3D11Buffer? _cardBuffer;
    private GpuResourceLease? _cardBufferLease;
    private GpuOwnedResource<ID3D11ShaderResourceView>? _cardBufferSrv;
    private int _cardCapacity;

    // 必需核心纹理（每个尺寸常驻）
    private RenderTargetSlot? _materialColor;
    private RenderTargetSlot? _outputTarget;

    // 懒分配：带 +32px Overscan 的背景预处理纹理
    private RenderTargetSlot? _backPrep;
    private int _prepWidth;
    private int _prepHeight;
    private int _prepOverscan;

    // 懒分配：Dual Kawase 背景模糊金字塔（1/2, 1/4, 1/8）
    private RenderTargetSlot? _blurHalf;
    private RenderTargetSlot? _blurQuarter;
    private RenderTargetSlot? _blurEighth;
    private RenderTargetSlot? _blurHalfUp;

    // 懒分配：Emissive + Dual Kawase Bloom 金字塔
    private RenderTargetSlot? _materialEmissive;
    private RenderTargetSlot? _bloomHalf;
    private RenderTargetSlot? _bloomQuarter;
    private RenderTargetSlot? _bloomEighth;
    private RenderTargetSlot? _bloomHalfUp;

    private int _width;
    private int _height;
    private RenderGenerations _generations;
    private bool _disposed;

    public GpuRenderGraph(
        D3D11DeviceService deviceService,
        GpuResourceLedger ledger,
        int width,
        int height,
        RenderGenerations generations)
    {
        _deviceService = deviceService;
        _ledger = ledger;
        _width = width;
        _height = height;
        _generations = generations;

        string shaderRoot = Path.Combine(AppContext.BaseDirectory, "resources", "shaders");
        byte[] vsBytes = LoadShader(shaderRoot, "FullscreenVS.cso");
        byte[] prepBytes = LoadShader(shaderRoot, "BackgroundPrepPS.cso");
        byte[] downBytes = LoadShader(shaderRoot, "KawaseDownPS.cso");
        byte[] upBytes = LoadShader(shaderRoot, "KawaseUpPS.cso");
        byte[] postBytes = LoadShader(shaderRoot, "PostCompositePS.cso");
        byte[] lgBytes = LoadShader(shaderRoot, "MaterialLiquidGlassPS.cso");
        byte[] chBytes = LoadShader(shaderRoot, "MaterialCyberHudPS.cso");
        byte[] vsynBytes = LoadShader(shaderRoot, "MaterialVaporSynthPS.cso");
        byte[] nbBytes = LoadShader(shaderRoot, "MaterialNixieBrassPS.cso");
        byte[] crtBytes = LoadShader(shaderRoot, "MaterialCrtTerminalPS.cso");
        byte[] fmBytes = LoadShader(shaderRoot, "MaterialFrostedMinimalPS.cso");
        long shaderBytes = vsBytes.Length + prepBytes.Length + downBytes.Length + upBytes.Length + postBytes.Length
            + lgBytes.Length + chBytes.Length + vsynBytes.Length + nbBytes.Length + crtBytes.Length + fmBytes.Length;

        _shaderPackLease = ledger.Reserve(
            GpuResourceKind.Shader,
            bytes: shaderBytes,
            "render-graph-shader-pack",
            generations);

        try
        {
            _fullscreenVs = deviceService.Device.CreateVertexShader(vsBytes);
            _backgroundPrepPs = deviceService.Device.CreatePixelShader(prepBytes);
            _kawaseDownPs = deviceService.Device.CreatePixelShader(downBytes);
            _kawaseUpPs = deviceService.Device.CreatePixelShader(upBytes);
            _postCompositePs = deviceService.Device.CreatePixelShader(postBytes);

            _familyShaders = new Dictionary<ShaderFamily, ID3D11PixelShader>
            {
                [ShaderFamily.LiquidGlass] = deviceService.Device.CreatePixelShader(lgBytes),
                [ShaderFamily.CyberHud] = deviceService.Device.CreatePixelShader(chBytes),
                [ShaderFamily.VaporSynth] = deviceService.Device.CreatePixelShader(vsynBytes),
                [ShaderFamily.NixieBrass] = deviceService.Device.CreatePixelShader(nbBytes),
                [ShaderFamily.CrtTerminal] = deviceService.Device.CreatePixelShader(crtBytes),
                [ShaderFamily.FrostedMinimal] = deviceService.Device.CreatePixelShader(fmBytes)
            };

            int cbSize = (Marshal.SizeOf<RenderGraphFrameConstants>() + 15) & ~15;
            _constantsBufferLease = ledger.Reserve(GpuResourceKind.Buffer, cbSize, "rg-frame-constants-buffer", generations);
            _constantsBuffer = deviceService.Device.CreateBuffer((uint)cbSize, BindFlags.ConstantBuffer);
            _linearClamp = deviceService.Device.CreateSamplerState(SamplerDescription.LinearClamp);
            _cullNone = deviceService.Device.CreateRasterizerState(RasterizerDescription.CullNone);
            _additiveBlend = CreateAdditiveBlendState(deviceService.Device);

            EnsureCardBufferCapacity(16);
            CreateCoreTargets();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public ID3D11Texture2D OutputTexture => _outputTarget!.Texture.Value;

    public string LastActivePasses { get; private set; } = "Mat+Post";

    public int CurrentPrepWidth => _prepWidth > 0 ? _prepWidth : _width;
    public int CurrentPrepHeight => _prepHeight > 0 ? _prepHeight : _height;
    public int CurrentPrepOverscan => _prepOverscan;

    public void Resize(int width, int height, RenderGenerations generations)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _width = width;
        _height = height;
        _generations = generations;
        ReleaseSizeDependentTargets();
        CreateCoreTargets();
    }

    /// <summary>按当前主题所需通道精准配置/释放可选纹理，零多余显存占用。</summary>
    public void EnsurePassTargets(bool needsBackdropPrep, bool needsBlur, bool needsBloom, bool needsOverscan)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int desiredOverscan = (needsBackdropPrep && needsOverscan) ? OverscanPx : 0;
        int desiredPrepW = _width + desiredOverscan * 2;
        int desiredPrepH = _height + desiredOverscan * 2;

        if (needsBackdropPrep)
        {
            if (_backPrep is null || _prepWidth != desiredPrepW || _prepHeight != desiredPrepH)
            {
                ReleaseBlurTargets();
                _backPrep?.Dispose();
                _backPrep = CreateSlot("rg-back-prep", desiredPrepW, desiredPrepH, Format.R16G16B16A16_Float);
                _prepWidth = desiredPrepW;
                _prepHeight = desiredPrepH;
                _prepOverscan = desiredOverscan;
            }
        }
        else if (_backPrep is not null)
        {
            ReleaseBlurTargets();
            _backPrep.Dispose();
            _backPrep = null;
            _prepWidth = _width;
            _prepHeight = _height;
            _prepOverscan = 0;
        }

        if (needsBlur && _backPrep is not null)
        {
            if (_blurHalf is null)
            {
                int w2 = Math.Max(1, _prepWidth / 2);
                int h2 = Math.Max(1, _prepHeight / 2);
                int w4 = Math.Max(1, _prepWidth / 4);
                int h4 = Math.Max(1, _prepHeight / 4);
                int w8 = Math.Max(1, _prepWidth / 8);
                int h8 = Math.Max(1, _prepHeight / 8);

                _blurHalf = CreateSlot("rg-blur-half", w2, h2, Format.R16G16B16A16_Float);
                _blurQuarter = CreateSlot("rg-blur-quarter", w4, h4, Format.R16G16B16A16_Float);
                _blurEighth = CreateSlot("rg-blur-eighth", w8, h8, Format.R16G16B16A16_Float);
                _blurHalfUp = CreateSlot("rg-blur-half-up", w2, h2, Format.R16G16B16A16_Float);
            }
        }
        else
        {
            ReleaseBlurTargets();
        }

        if (needsBloom)
        {
            if (_materialEmissive is null)
            {
                int w2 = Math.Max(1, _width / 2);
                int h2 = Math.Max(1, _height / 2);
                int w4 = Math.Max(1, _width / 4);
                int h4 = Math.Max(1, _height / 4);
                int w8 = Math.Max(1, _width / 8);
                int h8 = Math.Max(1, _height / 8);

                _materialEmissive = CreateSlot("rg-mat-emissive", _width, _height, Format.R16G16B16A16_Float);
                _bloomHalf = CreateSlot("rg-bloom-half", w2, h2, Format.R16G16B16A16_Float);
                _bloomQuarter = CreateSlot("rg-bloom-quarter", w4, h4, Format.R16G16B16A16_Float);
                _bloomEighth = CreateSlot("rg-bloom-eighth", w8, h8, Format.R16G16B16A16_Float);
                _bloomHalfUp = CreateSlot("rg-bloom-half-up", w2, h2, Format.R16G16B16A16_Float);
            }
        }
        else
        {
            ReleaseBloomTargets();
        }
    }

    public void Execute(
        ref RenderGraphFrameConstants constants,
        IReadOnlyList<CardGpuData> cards,
        ShaderFamily family,
        ID3D11ShaderResourceView rawBackdropSrv,
        ID3D11ShaderResourceView foregroundColorSrv,
        ID3D11ShaderResourceView? foregroundEmissiveSrv,
        ID3D11ShaderResourceView emptySrv,
        bool runBackdropPrep,
        bool runBlur,
        bool runBloom)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ID3D11DeviceContext ctx = _deviceService.Context;

        UploadCards(cards);

        ctx.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
        ctx.RSSetState(_cullNone);
        ctx.VSSetShader(_fullscreenVs);
        ctx.VSSetConstantBuffer(0, _constantsBuffer);
        ctx.PSSetConstantBuffer(0, _constantsBuffer);
        ctx.PSSetSampler(0, _linearClamp);
        ctx.OMSetBlendState(null);

        List<string> passes = new(5);

        // === Pass 1: BackgroundPrep (Crop + Rotate + Overscan + Linear Decode / Procedural) ===
        if (runBackdropPrep && _backPrep is not null)
        {
            passes.Add("Prep");
            ctx.UpdateSubresource(in constants, _constantsBuffer);
            ctx.OMSetRenderTargets(_backPrep.Rtv);
            ctx.RSSetViewport(0, 0, _backPrep.Width, _backPrep.Height);
            ctx.PSSetShader(_backgroundPrepPs);
            ctx.PSSetShaderResource(0, rawBackdropSrv);
            ctx.Draw(3, 0);
            ctx.PSSetShaderResource(0, null!);
        }

        // === Pass 2: Dual Kawase Background Blur Pyramid (Linear Space, Zero Ghosting) ===
        if (runBlur && _backPrep is not null && _blurHalf is not null && _blurQuarter is not null && _blurEighth is not null && _blurHalfUp is not null)
        {
            passes.Add("Blur");
            float blurScale = Math.Clamp(constants.OpticsB.X / MathF.Max(10f * constants.SurfaceInfo.Z, 1f), 0.5f, 2.2f);
            RunKawaseDown(ctx, ref constants, _backPrep.Srv!.Value, _backPrep.Width, _backPrep.Height, _blurHalf, offsetScale: 0.75f * blurScale, threshold: 0f);
            RunKawaseDown(ctx, ref constants, _blurHalf.Srv!.Value, _blurHalf.Width, _blurHalf.Height, _blurQuarter, offsetScale: 1.0f * blurScale, threshold: 0f);
            RunKawaseDown(ctx, ref constants, _blurQuarter.Srv!.Value, _blurQuarter.Width, _blurQuarter.Height, _blurEighth, offsetScale: 1.25f * blurScale, threshold: 0f);
            RunKawaseUp(ctx, ref constants, _blurEighth.Srv!.Value, _blurEighth.Width, _blurEighth.Height, _blurQuarter, offsetScale: 1.15f * blurScale);
            RunKawaseUp(ctx, ref constants, _blurQuarter.Srv!.Value, _blurQuarter.Width, _blurQuarter.Height, _blurHalfUp, offsetScale: 0.90f * blurScale);
        }

        // === Pass 3: Dedicated Modular Family Material Shader (Optional MRT Emissive) ===
        passes.Add("Mat");
        constants.KawaseParams = Vector4.Zero;
        ctx.UpdateSubresource(in constants, _constantsBuffer);
        ctx.RSSetViewport(0, 0, _width, _height);

        if (runBloom && _materialEmissive is not null)
        {
            ctx.ClearRenderTargetView(_materialEmissive.Rtv, new Color4(0, 0, 0, 0));
            ctx.OMSetRenderTargets([_materialColor!.Rtv, _materialEmissive.Rtv]);
        }
        else
        {
            ctx.OMSetRenderTargets(_materialColor!.Rtv);
        }

        ID3D11ShaderResourceView backPrepSrv = _backPrep?.Srv?.Value ?? emptySrv;
        ID3D11ShaderResourceView blurMidSrv = _blurHalfUp?.Srv?.Value ?? backPrepSrv;
        ID3D11ShaderResourceView blurFineSrv = _blurQuarter?.Srv?.Value ?? backPrepSrv;
        ID3D11ShaderResourceView blurCoarseSrv = _blurEighth?.Srv?.Value ?? backPrepSrv;

        ctx.PSSetShader(_familyShaders[family]);
        ctx.PSSetShaderResource(0, backPrepSrv);
        ctx.PSSetShaderResource(1, blurMidSrv);
        ctx.PSSetShaderResource(2, blurFineSrv);
        ctx.PSSetShaderResource(3, blurCoarseSrv);
        ctx.PSSetShaderResource(4, _cardBufferSrv!.Value);
        ctx.Draw(3, 0);

        UnbindSrvs(ctx, 5);

        // === Pass 4: HDR Dual Kawase Bloom Pyramid (Material Emissive + Foreground Emissive) ===
        ID3D11ShaderResourceView bloomResultSrv = emptySrv;
        if (runBloom && _materialEmissive is not null && _bloomHalf is not null && _bloomQuarter is not null && _bloomEighth is not null && _bloomHalfUp is not null)
        {
            passes.Add("Bloom");

            // 如果前景有自发光纹理，先用硬件 Additive Blend 叠加到 _materialEmissive，然后统一下采样做 Bloom！
            if (foregroundEmissiveSrv is not null)
            {
                ctx.OMSetRenderTargets(_materialEmissive.Rtv);
                ctx.RSSetViewport(0, 0, _width, _height);
                ctx.OMSetBlendState(_additiveBlend);
                constants.KawaseParams = new Vector4(1f / _width, 1f / _height, 0.5f, 0f);
                ctx.UpdateSubresource(in constants, _constantsBuffer);
                ctx.PSSetShader(_kawaseDownPs);
                ctx.PSSetShaderResource(0, foregroundEmissiveSrv);
                ctx.Draw(3, 0);
                ctx.PSSetShaderResource(0, null!);
                ctx.OMSetBlendState(null);
            }

            float bloomStep = Math.Clamp(constants.ShadowBloom.W / MathF.Max(8f * constants.SurfaceInfo.Z, 1f), 0.65f, 2.2f);
            float threshold = constants.ShadowBloom.Z;
            RunKawaseDown(ctx, ref constants, _materialEmissive.Srv!.Value, _width, _height, _bloomHalf, offsetScale: 0.85f * bloomStep, threshold: threshold);
            RunKawaseDown(ctx, ref constants, _bloomHalf.Srv!.Value, _bloomHalf.Width, _bloomHalf.Height, _bloomQuarter, offsetScale: 1.10f * bloomStep, threshold: 0f);
            RunKawaseDown(ctx, ref constants, _bloomQuarter.Srv!.Value, _bloomQuarter.Width, _bloomQuarter.Height, _bloomEighth, offsetScale: 1.35f * bloomStep, threshold: 0f);
            RunKawaseUp(ctx, ref constants, _bloomEighth.Srv!.Value, _bloomEighth.Width, _bloomEighth.Height, _bloomQuarter, offsetScale: 1.25f * bloomStep);
            RunKawaseUp(ctx, ref constants, _bloomQuarter.Srv!.Value, _bloomQuarter.Width, _bloomQuarter.Height, _bloomHalfUp, offsetScale: 1.0f * bloomStep);
            bloomResultSrv = _bloomHalfUp.Srv!.Value;
        }

        // === Pass 5: PostComposite (Material + Foreground + Bloom + CRT/Nixie Post + Opacity + Premul) ===
        passes.Add("Post");
        constants.KawaseParams = Vector4.Zero;
        ctx.UpdateSubresource(in constants, _constantsBuffer);
        ctx.OMSetRenderTargets(_outputTarget!.Rtv);
        ctx.RSSetViewport(0, 0, _width, _height);
        ctx.PSSetShader(_postCompositePs);
        ctx.PSSetShaderResource(0, _materialColor!.Srv!.Value);
        ctx.PSSetShaderResource(1, foregroundColorSrv);
        ctx.PSSetShaderResource(2, bloomResultSrv);
        ctx.PSSetShaderResource(3, blurCoarseSrv);
        ctx.PSSetShaderResource(4, _cardBufferSrv!.Value);
        ctx.PSSetShaderResource(5, backPrepSrv);
        ctx.Draw(3, 0);

        UnbindSrvs(ctx, 6);
        ctx.OMSetRenderTargets(0, Array.Empty<ID3D11RenderTargetView>(), null);

        LastActivePasses = string.Join("+", passes);
    }

    private void RunKawaseDown(
        ID3D11DeviceContext ctx,
        ref RenderGraphFrameConstants constants,
        ID3D11ShaderResourceView srcSrv,
        int srcW,
        int srcH,
        RenderTargetSlot dst,
        float offsetScale,
        float threshold)
    {
        constants.KawaseParams = new Vector4(1f / Math.Max(1, srcW), 1f / Math.Max(1, srcH), offsetScale, threshold);
        ctx.UpdateSubresource(in constants, _constantsBuffer);
        ctx.OMSetRenderTargets(dst.Rtv);
        ctx.RSSetViewport(0, 0, dst.Width, dst.Height);
        ctx.PSSetShader(_kawaseDownPs);
        ctx.PSSetShaderResource(0, srcSrv);
        ctx.Draw(3, 0);
        ctx.PSSetShaderResource(0, null!);
    }

    private void RunKawaseUp(
        ID3D11DeviceContext ctx,
        ref RenderGraphFrameConstants constants,
        ID3D11ShaderResourceView srcSrv,
        int srcW,
        int srcH,
        RenderTargetSlot dst,
        float offsetScale)
    {
        constants.KawaseParams = new Vector4(1f / Math.Max(1, srcW), 1f / Math.Max(1, srcH), offsetScale, 0f);
        ctx.UpdateSubresource(in constants, _constantsBuffer);
        ctx.OMSetRenderTargets(dst.Rtv);
        ctx.RSSetViewport(0, 0, dst.Width, dst.Height);
        ctx.PSSetShader(_kawaseUpPs);
        ctx.PSSetShaderResource(0, srcSrv);
        ctx.Draw(3, 0);
        ctx.PSSetShaderResource(0, null!);
    }

    private void UploadCards(IReadOnlyList<CardGpuData> cards)
    {
        int needed = Math.Max(16, cards.Count);
        if (needed > _cardCapacity)
        {
            EnsureCardBufferCapacity(Math.Max(needed, _cardCapacity * 2));
        }

        MappedSubresource mapped = _deviceService.Context.Map(
            _cardBuffer!,
            0,
            MapMode.WriteDiscard,
            Vortice.Direct3D11.MapFlags.None);
        try
        {
            int stride = Marshal.SizeOf<CardGpuData>();
            for (int i = 0; i < cards.Count; i++)
            {
                CardGpuData item = cards[i];
                Marshal.StructureToPtr(item, IntPtr.Add(mapped.DataPointer, i * stride), false);
            }
        }
        finally
        {
            _deviceService.Context.Unmap(_cardBuffer!, 0);
        }
    }

    private void EnsureCardBufferCapacity(int capacity)
    {
        int count = Math.Max(16, capacity);
        int stride = Marshal.SizeOf<CardGpuData>();
        int totalBytes = checked(count * stride);

        _cardBufferSrv?.Dispose();
        _cardBufferSrv = null;
        _cardBuffer?.Dispose();
        _cardBuffer = null;
        _cardBufferLease?.Dispose();
        _cardBufferLease = null;

        _cardBufferLease = _ledger.Reserve(GpuResourceKind.Buffer, totalBytes, "rg-card-structured-buffer", _generations);
        try
        {
            _cardBuffer = _deviceService.Device.CreateBuffer(new BufferDescription
            {
                ByteWidth = (uint)totalBytes,
                Usage = ResourceUsage.Dynamic,
                BindFlags = BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.Write,
                MiscFlags = ResourceOptionFlags.BufferStructured,
                StructureByteStride = (uint)stride
            });

            GpuResourceLease srvLease = _ledger.Reserve(GpuResourceKind.Buffer, 0, "rg-card-structured-srv", _generations);
            try
            {
                ID3D11ShaderResourceView srv = _deviceService.Device.CreateShaderResourceView(
                    _cardBuffer,
                    new ShaderResourceViewDescription
                    {
                        Format = Format.Unknown,
                        ViewDimension = ShaderResourceViewDimension.Buffer,
                        Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)count }
                    });
                _cardBufferSrv = new GpuOwnedResource<ID3D11ShaderResourceView>(srv, srvLease);
            }
            catch
            {
                srvLease.Dispose();
                throw;
            }
            _cardCapacity = count;
        }
        catch
        {
            _cardBuffer?.Dispose();
            _cardBuffer = null;
            _cardBufferLease?.Dispose();
            _cardBufferLease = null;
            throw;
        }
    }

    private void CreateCoreTargets()
    {
        _materialColor = CreateSlot("rg-material-color", _width, _height, Format.R16G16B16A16_Float);
        _outputTarget = CreateSlot("rg-final-output", _width, _height, Format.B8G8R8A8_UNorm, createSrv: false);
        _prepWidth = _width;
        _prepHeight = _height;
        _prepOverscan = 0;
    }

    private void ReleaseSizeDependentTargets()
    {
        ReleaseBloomTargets();
        ReleaseBlurTargets();
        _backPrep?.Dispose();
        _backPrep = null;
        _materialColor?.Dispose();
        _materialColor = null;
        _outputTarget?.Dispose();
        _outputTarget = null;
    }

    private void ReleaseBlurTargets()
    {
        _blurHalfUp?.Dispose();
        _blurHalfUp = null;
        _blurEighth?.Dispose();
        _blurEighth = null;
        _blurQuarter?.Dispose();
        _blurQuarter = null;
        _blurHalf?.Dispose();
        _blurHalf = null;
    }

    private void ReleaseBloomTargets()
    {
        _bloomHalfUp?.Dispose();
        _bloomHalfUp = null;
        _bloomEighth?.Dispose();
        _bloomEighth = null;
        _bloomQuarter?.Dispose();
        _bloomQuarter = null;
        _bloomHalf?.Dispose();
        _bloomHalf = null;
        _materialEmissive?.Dispose();
        _materialEmissive = null;
    }

    private RenderTargetSlot CreateSlot(string label, int width, int height, Format format, bool createSrv = true)
    {
        uint w = (uint)Math.Max(1, width);
        uint h = (uint)Math.Max(1, height);
        BindFlags bindFlags = createSrv
            ? BindFlags.RenderTarget | BindFlags.ShaderResource
            : BindFlags.RenderTarget;

        GpuOwnedResource<ID3D11Texture2D> tex = _deviceService.CreateTexture(
            label,
            w,
            h,
            format,
            bindFlags,
            ResourceUsage.Default,
            CpuAccessFlags.None,
            _generations);
        ID3D11RenderTargetView? rtv = null;
        GpuOwnedResource<ID3D11ShaderResourceView>? srv = null;
        try
        {
            rtv = _deviceService.Device.CreateRenderTargetView(tex.Value);
            if (createSrv)
            {
                srv = _deviceService.CreateShaderResourceView(label + "-srv", tex.Value, _generations);
            }
            return new RenderTargetSlot(tex, rtv, srv, (int)w, (int)h);
        }
        catch
        {
            srv?.Dispose();
            rtv?.Dispose();
            tex.Dispose();
            throw;
        }
    }

    private static void UnbindSrvs(ID3D11DeviceContext ctx, int count)
    {
        for (uint i = 0; i < (uint)count; i++)
        {
            ctx.PSSetShaderResource(i, null!);
        }
    }

    private static ID3D11BlendState CreateAdditiveBlendState(ID3D11Device device)
    {
        BlendDescription desc = new()
        {
            AlphaToCoverageEnable = false,
            IndependentBlendEnable = false
        };
        desc.RenderTarget[0] = new RenderTargetBlendDescription
        {
            BlendEnable = true,
            SourceBlend = Blend.One,
            DestinationBlend = Blend.One,
            BlendOperation = BlendOperation.Add,
            SourceBlendAlpha = Blend.One,
            DestinationBlendAlpha = Blend.One,
            BlendOperationAlpha = BlendOperation.Add,
            RenderTargetWriteMask = ColorWriteEnable.All
        };
        return device.CreateBlendState(desc);
    }

    private static byte[] LoadShader(string root, string fileName) =>
        File.ReadAllBytes(Path.Combine(root, fileName));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ReleaseSizeDependentTargets();
        _cardBufferSrv?.Dispose();
        _cardBuffer?.Dispose();
        _cardBufferLease?.Dispose();
        _additiveBlend?.Dispose();
        _cullNone?.Dispose();
        _linearClamp?.Dispose();
        _constantsBuffer?.Dispose();
        _constantsBufferLease?.Dispose();
        if (_familyShaders is not null)
        {
            foreach (ID3D11PixelShader ps in _familyShaders.Values) ps.Dispose();
        }
        _postCompositePs?.Dispose();
        _kawaseUpPs?.Dispose();
        _kawaseDownPs?.Dispose();
        _backgroundPrepPs?.Dispose();
        _fullscreenVs?.Dispose();
        _shaderPackLease.Dispose();
    }

    private sealed class RenderTargetSlot : IDisposable
    {
        public RenderTargetSlot(
            GpuOwnedResource<ID3D11Texture2D> texture,
            ID3D11RenderTargetView rtv,
            GpuOwnedResource<ID3D11ShaderResourceView>? srv,
            int width,
            int height)
        {
            Texture = texture;
            Rtv = rtv;
            Srv = srv;
            Width = width;
            Height = height;
        }

        public GpuOwnedResource<ID3D11Texture2D> Texture { get; }
        public ID3D11RenderTargetView Rtv { get; }
        public GpuOwnedResource<ID3D11ShaderResourceView>? Srv { get; }
        public int Width { get; }
        public int Height { get; }

        public void Dispose()
        {
            Srv?.Dispose();
            Rtv.Dispose();
            Texture.Dispose();
        }
    }
}
