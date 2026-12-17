using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using LiteMonitor.Rendering.Contracts;

namespace LiteMonitor.Rendering.Capture;

/// <summary>
/// 零 WDA、零桌面捕获的多屏壁纸光学透镜服务：
/// - 经由原生 <c>IDesktopWallpaper</c> COM（独立 STA 线程 + 有界超时）读取当前显示器壁纸路径、
///   缩放模式（Fill / Fit / Stretch / Tile / Center / Span）与多屏物理坐标（支持负坐标）；
/// - 后台线程解码并按目标显示器物理尺寸合成，单显示器仅缓存一份 GPU 上传数据，
///   在 <c>WM_SETTINGCHANGE</c> / <c>WM_DISPLAYCHANGE</c> 时自动失效重建；
/// - 原图失效或 Windows 聚焦无后缀图自动回退 <c>TranscodedWallpaper</c> 或纯色背景。
/// </summary>
public sealed class WallpaperBackdropService : IDisposable
{
    private static readonly Guid ClsidDesktopWallpaper = new("C2CF3110-460E-4FC1-B9D0-8A1C0C9CC4BD");
    private static readonly Guid IidDesktopWallpaper = new("B92B56A9-8B55-4E14-9A89-0199BBB6F93B");
    private const uint ClsctxLocalServer = 0x4;
    private const int ComQueryTimeoutMs = 1500;

    private readonly object _gate = new();
    private readonly Dictionary<IntPtr, CachedMonitorWallpaper> _cache = new();
    private readonly HashSet<IntPtr> _inFlight = new();
    private int _version = 1;
    private bool _disposed;

    public event Action? WallpaperReady;

    public sealed record MonitorWallpaperSurface(
        Rectangle MonitorBounds,
        FixedBackgroundInput Input);

    private sealed record CachedMonitorWallpaper(
        int Version,
        Rectangle MonitorBounds,
        FixedBackgroundInput Input);

    private sealed record WallpaperDescriptor(
        Rectangle MonitorBounds,
        Rectangle VirtualDesktopBounds,
        string? WallpaperPath,
        Color BackgroundColor,
        DesktopWallpaperPosition Position);

    private enum DesktopWallpaperPosition
    {
        Center = 0,
        Tile = 1,
        Stretch = 2,
        Fit = 3,
        Fill = 4,
        Span = 5
    }

    /// <summary>
    /// 同步获取已缓存的显示器壁纸（零拷贝复用缓存实例，仅在显示器或版本变化时上传一次 GPU 纹理）；
    /// 未命中则在后台异步解码并在完成后触发 <see cref="WallpaperReady"/>。
    /// </summary>
    public bool TryGetForWindow(
        IntPtr hwnd,
        out FixedBackgroundInput? input,
        out Rectangle monitorBounds)
    {
        input = null;
        monitorBounds = Rectangle.Empty;
        if (_disposed || hwnd == IntPtr.Zero)
        {
            return false;
        }

        IntPtr monitor = MonitorFromWindow(hwnd, 2);
        if (monitor == IntPtr.Zero)
        {
            return false;
        }

        CachedMonitorWallpaper? hit;
        bool shouldFetch = false;
        int currentVersion;
        lock (_gate)
        {
            currentVersion = _version;
            if (_cache.TryGetValue(monitor, out hit) && hit.Version == currentVersion)
            {
                monitorBounds = hit.MonitorBounds;
                input = hit.Input;
                return true;
            }

            if (_inFlight.Add(monitor))
            {
                shouldFetch = true;
            }
        }

        if (shouldFetch)
        {
            _ = Task.Run(() => FetchMonitorWallpaperAsync(monitor, currentVersion));
        }

        return false;
    }

    /// <summary>同步加载当前主屏/指定窗体壁纸（供无头 CLI / 工具导出按需使用）。</summary>
    public static FixedBackgroundInput? LoadSynchronouslyForMonitor(
        IntPtr monitor,
        out Rectangle monitorBounds)
    {
        monitorBounds = Rectangle.Empty;
        WallpaperDescriptor? desc = QueryDescriptorOnStaWithTimeout(monitor, ComQueryTimeoutMs);
        if (desc is null || desc.MonitorBounds.Width <= 0 || desc.MonitorBounds.Height <= 0)
        {
            return null;
        }

        monitorBounds = desc.MonitorBounds;
        return ComposeMonitorInput(desc, versionTag: "sync");
    }

    public void InvalidateCache()
    {
        lock (_gate)
        {
            _version++;
            _cache.Clear();
            _inFlight.Clear();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        InvalidateCache();
    }

    private void FetchMonitorWallpaperAsync(IntPtr monitor, int version)
    {
        try
        {
            if (_disposed) return;
            WallpaperDescriptor? desc = QueryDescriptorOnStaWithTimeout(monitor, ComQueryTimeoutMs);
            if (_disposed || desc is null || desc.MonitorBounds.Width <= 0 || desc.MonitorBounds.Height <= 0)
            {
                return;
            }

            FixedBackgroundInput? input = ComposeMonitorInput(desc, $"v{version}");
            if (_disposed || input is null)
            {
                return;
            }

            bool published = false;
            lock (_gate)
            {
                if (!_disposed && _version == version)
                {
                    _cache[monitor] = new CachedMonitorWallpaper(version, desc.MonitorBounds, input);
                    published = true;
                }
            }

            if (published)
            {
                WallpaperReady?.Invoke();
            }
        }
        catch
        {
            // 壁纸不可用时优雅回退程序化背景，绝不拖垮主面板。
        }
        finally
        {
            lock (_gate)
            {
                _inFlight.Remove(monitor);
            }
        }
    }

    private static WallpaperDescriptor? QueryDescriptorOnStaWithTimeout(IntPtr targetMonitor, int timeoutMs)
    {
        WallpaperDescriptor? result = null;
        using ManualResetEventSlim done = new(false);

        Thread staThread = new(() =>
        {
            try
            {
                result = QueryDescriptorCom(targetMonitor);
            }
            catch
            {
                result = null;
            }
            finally
            {
                done.Set();
            }
        })
        {
            IsBackground = true,
            Name = "LiteMonitor-WallpaperSTA"
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();

        return done.Wait(timeoutMs) ? result : null;
    }

    private static WallpaperDescriptor? QueryDescriptorCom(IntPtr targetMonitor)
    {
        Rectangle targetRect = GetMonitorRectFallback(targetMonitor);
        Rectangle virtualBounds = SystemInformation.VirtualScreen;

        Guid clsid = ClsidDesktopWallpaper;
        Guid iid = IidDesktopWallpaper;
        int hr = CoCreateInstance(ref clsid, IntPtr.Zero, ClsctxLocalServer, ref iid, out IntPtr objPtr);
        if (hr < 0 || objPtr == IntPtr.Zero)
        {
            string? fallbackPath = ResolveTranscodedWallpaperPath();
            return targetRect.Width > 0 && targetRect.Height > 0
                ? new WallpaperDescriptor(targetRect, virtualBounds, fallbackPath, Color.FromArgb(18, 24, 38), DesktopWallpaperPosition.Fill)
                : null;
        }

        try
        {
            var getCount = GetVtableDelegate<GetMonitorCountDelegate>(objPtr, 6);
            var getPathAt = GetVtableDelegate<GetMonitorPathAtDelegate>(objPtr, 5);
            var getRect = GetVtableDelegate<GetMonitorRectDelegate>(objPtr, 7);
            var getWallpaper = GetVtableDelegate<GetWallpaperDelegate>(objPtr, 4);
            var getBgColor = GetVtableDelegate<GetBackgroundColorDelegate>(objPtr, 9);
            var getPosition = GetVtableDelegate<GetPositionDelegate>(objPtr, 11);

            Color bgColor = Color.FromArgb(18, 24, 38);
            if (getBgColor(objPtr, out uint colorRef) >= 0)
            {
                bgColor = Color.FromArgb(
                    (int)(colorRef & 0xFF),
                    (int)((colorRef >> 8) & 0xFF),
                    (int)((colorRef >> 16) & 0xFF));
            }

            DesktopWallpaperPosition pos = DesktopWallpaperPosition.Fill;
            if (getPosition(objPtr, out int rawPos) >= 0 && rawPos is >= 0 and <= 5)
            {
                pos = (DesktopWallpaperPosition)rawPos;
            }

            string? matchedWallpaper = null;
            Rectangle matchedRect = targetRect;
            Rectangle unionRect = Rectangle.Empty;

            if (getCount(objPtr, out uint count) >= 0 && count > 0)
            {
                for (uint i = 0; i < count; i++)
                {
                    if (getPathAt(objPtr, i, out IntPtr monIdPtr) < 0 || monIdPtr == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        if (getRect(objPtr, monIdPtr, out RECT r) < 0)
                        {
                            continue;
                        }

                        Rectangle monRect = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);
                        unionRect = unionRect.IsEmpty ? monRect : Rectangle.Union(unionRect, monRect);

                        bool isMatch = matchedWallpaper is null &&
                            (monRect == targetRect ||
                             (targetRect.Width > 0 && monRect.Contains(targetRect.Left + targetRect.Width / 2, targetRect.Top + targetRect.Height / 2)));

                        if (isMatch || (targetMonitor == IntPtr.Zero && i == 0))
                        {
                            matchedRect = monRect;
                            if (getWallpaper(objPtr, monIdPtr, out IntPtr wpPtr) >= 0 && wpPtr != IntPtr.Zero)
                            {
                                try
                                {
                                    matchedWallpaper = Marshal.PtrToStringUni(wpPtr);
                                }
                                finally
                                {
                                    Marshal.FreeCoTaskMem(wpPtr);
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(monIdPtr);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(matchedWallpaper) || !File.Exists(matchedWallpaper))
            {
                string? transcoded = ResolveTranscodedWallpaperPath();
                if (!string.IsNullOrWhiteSpace(transcoded))
                {
                    matchedWallpaper = transcoded;
                }
            }

            if (matchedRect.Width <= 0 || matchedRect.Height <= 0)
            {
                matchedRect = Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
            }

            return new WallpaperDescriptor(
                matchedRect,
                unionRect.IsEmpty ? virtualBounds : unionRect,
                matchedWallpaper,
                bgColor,
                pos);
        }
        finally
        {
            Marshal.Release(objPtr);
        }
    }

    private static string? ResolveTranscodedWallpaperPath()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData)) return null;
        string path = Path.Combine(appData, "Microsoft", "Windows", "Themes", "TranscodedWallpaper");
        return File.Exists(path) ? path : null;
    }

    private static FixedBackgroundInput? ComposeMonitorInput(WallpaperDescriptor desc, string versionTag)
    {
        int outW = Math.Clamp(desc.MonitorBounds.Width, 64, 4096);
        int outH = Math.Clamp(desc.MonitorBounds.Height, 64, 4096);

        // 若目标显示器超过 2560 宽，适度按比例下采样至 <= 2560 以控制显存同时保持清晰折射细节。
        float downScale = MathF.Min(1f, 2560f / Math.Max(outW, outH));
        int texW = Math.Max(64, (int)MathF.Round(outW * downScale));
        int texH = Math.Max(64, (int)MathF.Round(outH * downScale));

        using Bitmap canvas = new(texW, texH, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(canvas))
        {
            g.Clear(desc.BackgroundColor);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            if (!string.IsNullOrWhiteSpace(desc.WallpaperPath) && File.Exists(desc.WallpaperPath))
            {
                try
                {
                    // 用 FileShare.ReadWrite 避免锁住系统壁纸文件
                    using FileStream fs = new(desc.WallpaperPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using Image img = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
                    DrawWallpaperWithPosition(g, img, texW, texH, desc);
                }
                catch
                {
                    // 损坏或无法解码的壁纸文件回退至系统背景色
                }
            }
        }

        byte[] bgra = CopyBitmapBgra(canvas, out int rowPitch);
        string contentVer = $"wallpaper:{versionTag}:{desc.MonitorBounds.X},{desc.MonitorBounds.Y}:{texW}x{texH}";
        if (!FixedBackgroundInput.TryCreate(
                bgra,
                texW,
                texH,
                rowPitch,
                dpi: 96,
                new PixelRectI(0, 0, texW, texH),
                contentVer,
                out FixedBackgroundInput? input,
                out _,
                out _))
        {
            return null;
        }

        if (input is not null)
        {
            input.AbsoluteScreenBounds = desc.MonitorBounds;
        }
        return input;
    }

    private static void DrawWallpaperWithPosition(
        Graphics g,
        Image img,
        int texW,
        int texH,
        WallpaperDescriptor desc)
    {
        float imgW = Math.Max(1, img.Width);
        float imgH = Math.Max(1, img.Height);

        switch (desc.Position)
        {
            case DesktopWallpaperPosition.Stretch:
                g.DrawImage(img, new RectangleF(0, 0, texW, texH));
                break;

            case DesktopWallpaperPosition.Fit:
            {
                float scale = MathF.Min(texW / imgW, texH / imgH);
                float dw = imgW * scale;
                float dh = imgH * scale;
                g.DrawImage(img, new RectangleF((texW - dw) * 0.5f, (texH - dh) * 0.5f, dw, dh));
                break;
            }

            case DesktopWallpaperPosition.Center:
            {
                float scale = texW / (float)Math.Max(1, desc.MonitorBounds.Width);
                float dw = imgW * scale;
                float dh = imgH * scale;
                g.DrawImage(img, new RectangleF((texW - dw) * 0.5f, (texH - dh) * 0.5f, dw, dh));
                break;
            }

            case DesktopWallpaperPosition.Tile:
            {
                using TextureBrush tb = new(img, WrapMode.Tile);
                float scale = texW / (float)Math.Max(1, desc.MonitorBounds.Width);
                tb.ScaleTransform(scale, scale);
                g.FillRectangle(tb, 0, 0, texW, texH);
                break;
            }

            case DesktopWallpaperPosition.Span:
            {
                Rectangle virt = desc.VirtualDesktopBounds;
                float virtW = Math.Max(1, virt.Width);
                float virtH = Math.Max(1, virt.Height);
                float scale = MathF.Max(virtW / imgW, virtH / imgH);
                float fullW = imgW * scale;
                float fullH = imgH * scale;
                float imgLeftInVirt = virt.Left + (virtW - fullW) * 0.5f;
                float imgTopInVirt = virt.Top + (virtH - fullH) * 0.5f;

                float srcX = (desc.MonitorBounds.Left - imgLeftInVirt) / scale;
                float srcY = (desc.MonitorBounds.Top - imgTopInVirt) / scale;
                float srcW = desc.MonitorBounds.Width / scale;
                float srcH = desc.MonitorBounds.Height / scale;
                g.DrawImage(
                    img,
                    new RectangleF(0, 0, texW, texH),
                    new RectangleF(srcX, srcY, srcW, srcH),
                    GraphicsUnit.Pixel);
                break;
            }

            default: // Fill
            {
                float scale = MathF.Max(texW / imgW, texH / imgH);
                float dw = imgW * scale;
                float dh = imgH * scale;
                g.DrawImage(img, new RectangleF((texW - dw) * 0.5f, (texH - dh) * 0.5f, dw, dh));
                break;
            }
        }
    }

    private static byte[] CopyBitmapBgra(Bitmap bitmap, out int rowPitch)
    {
        int w = bitmap.Width;
        int h = bitmap.Height;
        rowPitch = w * 4;
        byte[] buffer = new byte[rowPitch * h];
        BitmapData data = bitmap.LockBits(
            new Rectangle(0, 0, w, h),
            ImageLockMode.ReadOnly,
            PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buffer, y * rowPitch, rowPitch);
            }
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
        return buffer;
    }

    private static Rectangle GetMonitorRectFallback(IntPtr monitor)
    {
        if (monitor != IntPtr.Zero)
        {
            MONITORINFO info = new() { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                return Rectangle.FromLTRB(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom);
            }
        }

        return Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
    }

    /// <summary>
    /// 生成高质感 macOS Sequoia / iOS 26 风格高彩测试壁纸（带清晰几何光带与深浅高对比区域），
    /// 供主题工作台与 CLI <c>theme-render --backdrop=vibrant|light|dark</c> 检验真实玻璃折射与色散。
    /// </summary>
    public static FixedBackgroundInput CreateSyntheticStudioWallpaper(int width, int height, string style = "vibrant")
    {
        int w = Math.Clamp(width, 64, 2048);
        int h = Math.Clamp(height, 64, 2048);
        using Bitmap bmp = new(w, h, PixelFormat.Format32bppArgb);
        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            string mode = style.Trim().ToLowerInvariant();
            if (mode == "light")
            {
                using LinearGradientBrush bg = new(new Rectangle(0, 0, w, h),
                    Color.FromArgb(242, 246, 252), Color.FromArgb(215, 229, 246), 42f);
                g.FillRectangle(bg, 0, 0, w, h);
                DrawSoftOrb(g, w * 0.20f, h * 0.24f, w * 0.45f, Color.FromArgb(165, 118, 198, 255));
                DrawSoftOrb(g, w * 0.82f, h * 0.32f, w * 0.40f, Color.FromArgb(150, 255, 168, 210));
                DrawSoftOrb(g, w * 0.54f, h * 0.78f, w * 0.48f, Color.FromArgb(155, 140, 232, 205));
                DrawCrispRefractionRibbons(g, w, h, lightMode: true);
                DrawLensingDetail(g, w, h, mode);
            }
            else if (mode == "dark")
            {
                using LinearGradientBrush bg = new(new Rectangle(0, 0, w, h),
                    Color.FromArgb(14, 18, 28), Color.FromArgb(24, 30, 44), 135f);
                g.FillRectangle(bg, 0, 0, w, h);
                DrawSoftOrb(g, w * 0.25f, h * 0.22f, w * 0.45f, Color.FromArgb(115, 42, 112, 210));
                DrawSoftOrb(g, w * 0.78f, h * 0.68f, w * 0.46f, Color.FromArgb(110, 128, 48, 180));
                DrawCrispRefractionRibbons(g, w, h, lightMode: false);
                DrawLensingDetail(g, w, h, mode);
            }
            else // vibrant Apple-style colorful studio wallpaper
            {
                using LinearGradientBrush bg = new(new Rectangle(0, 0, w, h),
                    Color.FromArgb(18, 28, 62), Color.FromArgb(44, 18, 68), 55f);
                g.FillRectangle(bg, 0, 0, w, h);
                DrawSoftOrb(g, w * 0.18f, h * 0.18f, w * 0.56f, Color.FromArgb(220, 46, 178, 255));
                DrawSoftOrb(g, w * 0.85f, h * 0.28f, w * 0.52f, Color.FromArgb(215, 255, 86, 162));
                DrawSoftOrb(g, w * 0.30f, h * 0.82f, w * 0.54f, Color.FromArgb(210, 52, 230, 178));
                DrawSoftOrb(g, w * 0.76f, h * 0.78f, w * 0.44f, Color.FromArgb(205, 255, 174, 58));
                DrawCrispRefractionRibbons(g, w, h, lightMode: false);
                DrawLensingDetail(g, w, h, mode);
            }
        }

        byte[] bgra = CopyBitmapBgra(bmp, out int rowPitch);
        FixedBackgroundInput.TryCreate(
            bgra, w, h, rowPitch, 96, new PixelRectI(0, 0, w, h),
            $"studio-wallpaper:{style}:{w}x{h}",
            out FixedBackgroundInput? input, out _, out _);
        return input!;
    }

    private static void DrawSoftOrb(Graphics g, float cx, float cy, float radius, Color centerColor)
    {
        using GraphicsPath path = new();
        path.AddEllipse(cx - radius, cy - radius, radius * 2, radius * 2);
        using PathGradientBrush brush = new(path)
        {
            CenterColor = centerColor,
            SurroundColors = [Color.FromArgb(0, centerColor.R, centerColor.G, centerColor.B)]
        };
        g.FillEllipse(brush, cx - radius, cy - radius, radius * 2, radius * 2);
    }

    private static void DrawCrispRefractionRibbons(Graphics g, int w, int h, bool lightMode)
    {
        // High-contrast crisp diagonal light ribbons make real Snell edge bending unmistakably visible!
        using Pen ribbon1 = new(lightMode ? Color.FromArgb(90, 48, 118, 232) : Color.FromArgb(120, 130, 235, 255), MathF.Max(2f, w * 0.012f));
        using Pen ribbon2 = new(lightMode ? Color.FromArgb(80, 226, 86, 152) : Color.FromArgb(110, 255, 128, 206), MathF.Max(2f, w * 0.010f));
        g.DrawBezier(ribbon1, -20, h * 0.72f, w * 0.28f, h * 0.16f, w * 0.70f, h * 0.88f, w + 20, h * 0.22f);
        g.DrawBezier(ribbon2, -20, h * 0.26f, w * 0.34f, h * 0.82f, w * 0.66f, h * 0.12f, w + 20, h * 0.76f);
    }

    /// <summary>
    /// 叠加硬边渐变色盘，让玻璃边缘的透镜压缩、弯折与色散在预览中可辨。
    /// 平滑渐变背景经过折射几乎看不出变化。
    /// </summary>
    private static void DrawLensingDetail(Graphics g, int w, int h, string mode)
    {
        bool light = mode == "light";
        bool dark = mode == "dark";

        // Hard-edged color discs: crisp boundaries reveal edge lensing and dispersion.
        int discAlpha = light ? 150 : (dark ? 120 : 190);
        RectangleF sun = new(w * 0.50f, h * 0.14f, w * 0.44f, w * 0.44f);
        using (LinearGradientBrush sunBrush = new(sun,
                   light ? Color.FromArgb(discAlpha, 255, 196, 120) : Color.FromArgb(discAlpha, 255, 188, 84),
                   light ? Color.FromArgb(discAlpha, 255, 140, 182) : Color.FromArgb(discAlpha, 255, 86, 146),
                   65f))
        {
            g.FillEllipse(sunBrush, sun);
        }

        RectangleF moon = new(w * 0.06f, h * 0.56f, w * 0.30f, w * 0.30f);
        using (LinearGradientBrush moonBrush = new(moon,
                   light ? Color.FromArgb(discAlpha, 120, 196, 255) : Color.FromArgb(discAlpha, 64, 214, 255),
                   light ? Color.FromArgb(discAlpha, 150, 236, 214) : Color.FromArgb(discAlpha, 96, 255, 196),
                   20f))
        {
            g.FillEllipse(moonBrush, moon);
        }
    }



    private static TDelegate GetVtableDelegate<TDelegate>(IntPtr comPtr, int slotIndex)
        where TDelegate : Delegate
    {
        IntPtr vtable = Marshal.ReadIntPtr(comPtr);
        IntPtr fnPtr = Marshal.ReadIntPtr(vtable, slotIndex * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(fnPtr);
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetWallpaperDelegate(IntPtr self, IntPtr monitorId, out IntPtr wallpaper);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetMonitorPathAtDelegate(IntPtr self, uint index, out IntPtr monitorId);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetMonitorCountDelegate(IntPtr self, out uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetMonitorRectDelegate(IntPtr self, IntPtr monitorId, out RECT rect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetBackgroundColorDelegate(IntPtr self, out uint colorRef);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetPositionDelegate(IntPtr self, out int position);
}
