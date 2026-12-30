using System.Runtime.InteropServices;
using TalosDesk.TalosLink;
using Windows.Win32;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Windows Graphics Capture（DirectComposition 帧池捕获）会话：绕开 RDP/虚拟屏下 GDI BitBlt 屏幕 DC 回读的百毫秒级阻塞。
/// 使用 CreateFreeThreaded 帧池 + TryGetNextFrame 主动排空（只取最新帧、丢弃积压），不依赖 UI 线程或消息循环。
/// 所有 GUID 与方法槽位均取自 Windows.winmd 元数据：接口前 6 槽为 IUnknown(3)+IInspectable(3)，方法依次从第 6 槽开始。
/// </summary>
internal sealed unsafe class WindowsWgcCapture : IDisposable
{
    // 已核验 GUID：Windows.winmd / Windows.Win32.winmd。
    private static readonly Guid IidItemInterop = new("3628e81b-3cac-4c60-b7f4-23ce0e0c3356");
    private static readonly Guid IidItem = new("79c3f95b-31f7-4ec2-a464-632ef5d30760");
    private static readonly Guid IidPoolStatics2 = new("589b103f-6bbc-5df5-a991-02e28b3b66d5");
    private static readonly Guid IidSessionStatics = new("2224a540-5974-49aa-b232-0882536f4cb5");
    private static readonly Guid IidSession2 = new("2c39ae40-7d2e-5044-804e-8b6799d4cf9e");
    private static readonly Guid IidSession3 = new("f2cdd966-22ae-5ea1-9596-3a289344c3be");
    private static readonly Guid IidSession5 = new("67c0ea62-1f85-5061-925a-239be0ac09cb");
    private static readonly Guid IidClosable = new("30d5a829-7fa4-4026-83bb-d75bae4ea99e");
    private static readonly Guid IidDxgiAccess = new("a9b3d012-3df2-4ee3-b8d1-8695f457d3c1");
    private static readonly Guid IidTexture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
    private static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    private const int Bgra8PixelFormat = 87; // DirectXPixelFormat.B8G8R8A8UIntNormalized（与 DXGI_FORMAT 一致）
    private const int FramePoolBuffers = 2;  // 双缓冲，最大限度压低排队延迟

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeInt32 { public int Width, Height; public SizeInt32(int w, int h) { Width = w; Height = h; } }

    [DllImport("combase.dll", PreserveSig = true)] private static extern int RoGetActivationFactory(IntPtr className, in Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, PreserveSig = true)] private static extern int WindowsCreateString(string source, int length, out IntPtr hstring);
    [DllImport("combase.dll", PreserveSig = true)] private static extern int WindowsDeleteString(IntPtr hstring);
    [DllImport("d3d11.dll", PreserveSig = true)] private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IntPtr _dxgiDevice, _winrtDevice, _item, _pool, _session;
    private ID3D11Texture2D? _staging;
    private int _stageW, _stageH;
    private byte[] _lastPixels = [];
    private bool _hasFrame, _failed, _disposed;
    private readonly long _createdAt = Environment.TickCount64;
    private long _frames;

    internal static string LastDiagnostic { get; private set; } = "";
    public bool Alive => !_disposed && !_failed;
    internal bool CursorDisabled { get; private set; }
    public bool HasFrame => _hasFrame;
    public long FramesCaptured => Interlocked.Read(ref _frames);

    private WindowsWgcCapture() { }

    public static WindowsWgcCapture? TryCreate(nint monitor, int width, int height)
    {
        LastDiagnostic = "";
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) || monitor == 0 || width < 2 || height < 2) { LastDiagnostic = "os-or-arg"; return null; }
        var wgc = new WindowsWgcCapture();
        var stage = "init";
        try
        {
            // 0) 会话级支持性检查（IGraphicsCaptureSessionStatics.IsSupported，槽 6）。
            stage = "is-supported";
            var staticsPtr = Activate("Windows.Graphics.Capture.GraphicsCaptureSession", IidSessionStatics);
            if (staticsPtr == IntPtr.Zero) { LastDiagnostic = stage + ":activate-null"; wgc.Dispose(); return null; }
            try
            {
                var isSupported = (delegate* unmanaged[Stdcall]<IntPtr, byte*, int>)GetSlot(staticsPtr, 6);
                byte supported = 0;
                var hr = isSupported(staticsPtr, &supported);
                if (hr < 0 || supported == 0) { LastDiagnostic = $"is-supported hr=0x{hr:X8} supported={supported}"; wgc.Dispose(); return null; }
            }
            finally { Marshal.Release(staticsPtr); }

            // 1) D3D11 设备（BGRA；硬件优先，失败回退 WARP），供帧池与 staging 拷贝共用。
            stage = "d3d11-device";
            if (!wgc.CreateDevice()) { LastDiagnostic = stage + ":" + wgc.CreateDeviceError; wgc.Dispose(); return null; }

            // 2) IGraphicsCaptureItemInterop 继承 IUnknown（仅 3 槽基类）：CreateForWindow=槽3，CreateForMonitor=槽4。
            stage = "create-for-monitor";
            var interop = Activate("Windows.Graphics.Capture.GraphicsCaptureItem", IidItemInterop);
            if (interop == IntPtr.Zero) { LastDiagnostic = stage + ":activate-null"; wgc.Dispose(); return null; }
            try
            {
                var createForMonitor = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)GetSlot(interop, 4);
                var itemIid = IidItem;
                IntPtr item = IntPtr.Zero;
                Check(createForMonitor(interop, monitor, &itemIid, &item));
                wgc._item = item;
            }
            finally { Marshal.Release(interop); }

            // 3) IDirect3D11CaptureFramePoolStatics2.CreateFreeThreaded（槽 6），像素格式 87=BGRA。
            stage = "create-frame-pool";
            var poolStatics = Activate("Windows.Graphics.Capture.Direct3D11CaptureFramePool", IidPoolStatics2);
            if (poolStatics == IntPtr.Zero) { LastDiagnostic = stage + ":activate-null"; wgc.Dispose(); return null; }
            try
            {
                var createFree = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, SizeInt32, IntPtr*, int>)GetSlot(poolStatics, 6);
                IntPtr pool = IntPtr.Zero;
                Check(createFree(poolStatics, wgc._winrtDevice, Bgra8PixelFormat, FramePoolBuffers, new SizeInt32(width, height), &pool));
                wgc._pool = pool;
            }
            finally { Marshal.Release(poolStatics); }
            stage = "start-capture";

            // 4) pool.CreateCaptureSession（IDirect3D11CaptureFramePool 第 5 个方法 → 槽 10）。
            var createSession = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr*, int>)GetSlot(wgc._pool, 10);
            IntPtr session = IntPtr.Zero;
            Check(createSession(wgc._pool, wgc._item, &session));
            wgc._session = session;

            // 关闭内嵌光标（宿主用 DrawCursorPatch 精确绘制）、关闭黄框、取消最小更新间隔限制以支持 144/240Hz 高刷。
            var session2 = QueryInterface(wgc._session, IidSession2);
            if (session2 != IntPtr.Zero)
            {
                try { wgc.CursorDisabled = ((delegate* unmanaged[Stdcall]<IntPtr, byte, int>)GetSlot(session2, 7))(session2, 0) >= 0; }
                catch { }
                finally { Marshal.Release(session2); }
            }
            var session3 = QueryInterface(wgc._session, IidSession3);
            if (session3 != IntPtr.Zero)
            {
                try { ((delegate* unmanaged[Stdcall]<IntPtr, byte, int>)GetSlot(session3, 7))(session3, 0); }
                catch { }
                finally { Marshal.Release(session3); }
            }
            var session5 = QueryInterface(wgc._session, IidSession5);
            if (session5 != IntPtr.Zero)
            {
                try { ((delegate* unmanaged[Stdcall]<IntPtr, long, int>)GetSlot(session5, 7))(session5, 0L); }
                catch { }
                finally { Marshal.Release(session5); }
            }

            // 5) StartCapture（IGraphicsCaptureSession 槽 6）。
            Check(((delegate* unmanaged[Stdcall]<IntPtr, int>)GetSlot(wgc._session, 6))(wgc._session));
            return wgc;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            LastDiagnostic = $"{stage}: {ex.GetType().Name} {ex.Message}";
            wgc.Dispose();
            return null;
        }
    }

    private string CreateDeviceError = "";
    private bool CreateDevice()
    {
        foreach (var driver in new[] { D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP })
        {
            try
            {
                if (PInvoke.D3D11CreateDevice(null, driver, default, D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    ReadOnlySpan<D3D_FEATURE_LEVEL>.Empty, 7, out var dev, out var ctx).Failed) continue;
                _device = dev; _context = ctx;
                _dxgiDevice = QueryInterfaceForObject(dev, IidDxgiDevice);
                if (_dxgiDevice == IntPtr.Zero) { CreateDeviceError += $"{driver}:qi-null "; continue; }
                var hrc = CreateDirect3D11DeviceFromDXGIDevice(_dxgiDevice, out _winrtDevice);
                if (hrc < 0 || _winrtDevice == IntPtr.Zero) { CreateDeviceError += $"{driver}:wrap-hr=0x{hrc:X8} "; continue; }
                return true;
            }
            catch (Exception ex) { CreateDeviceError += $"{driver}:{ex.Message} "; }
        }
        return false;
    }

    /// <summary>
    /// 尝试获取并拷贝最新帧。返回 true 表示 destination 写入新帧；false 表示当前无新帧或会话已失效（Alive 区分）。
    /// 绝不向外抛原生异常：会话异常时内部置失效，由宿主释放并无缝回退。
    /// </summary>
    public bool TryCapture(byte[] destination, int width, int height, int waitMs, bool onlyNew)
    {
        if (!Alive || destination.Length < (long)width * height * 4) return false;
        IntPtr frame = IntPtr.Zero;
        try
        {
            frame = NextFreshFrame(waitMs, onlyNew);
            if (frame == IntPtr.Zero)
            {
                // 会话启动 1.5 秒仍从未产出任何帧（部分受限会话假支持）：标记失效让宿主永久回退 GDI。
                if (!_hasFrame && Environment.TickCount64 - _createdAt > 1500) _failed = true;
                return false;
            }
            if (!CopyFrameToBuffer(frame, destination, width, height)) return false;
            Interlocked.Increment(ref _frames);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            _failed = true;
            return false;
        }
        finally { if (frame != IntPtr.Zero) ReleaseFrame(frame); }
    }

    public void CopyLast(byte[] destination)
    {
        if (_lastPixels.Length == destination.Length) Buffer.BlockCopy(_lastPixels, 0, destination, 0, _lastPixels.Length);
    }

    private IntPtr NextFreshFrame(int waitMs, bool onlyNew)
    {
        var pool = _pool;
        if (pool == IntPtr.Zero) return IntPtr.Zero;
        var tryGet = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetSlot(pool, 7);
        IntPtr best = IntPtr.Zero;
        try
        {
            var deadline = Environment.TickCount64 + Math.Clamp(waitMs, 0, 32);
            while (true)
            {
                IntPtr current = IntPtr.Zero;
                var hr = tryGet(pool, &current);
                if (hr < 0) { if (best != IntPtr.Zero) ReleaseFrame(best); Check(hr); }
                if (current != IntPtr.Zero)
                {
                    if (best != IntPtr.Zero) ReleaseFrame(best);
                    best = current;
                    continue; // 继续排空：始终只保留池里最新一帧，消除队列积压延迟
                }
                if (best != IntPtr.Zero || onlyNew || waitMs <= 0 || Environment.TickCount64 >= deadline) break;
                Thread.Sleep(0);
            }
            return best;
        }
        catch { if (best != IntPtr.Zero) ReleaseFrame(best); throw; }
    }

    private bool CopyFrameToBuffer(IntPtr frame, byte[] destination, int width, int height)
    {
        IntPtr surface = IntPtr.Zero, access = IntPtr.Zero, texPtr = IntPtr.Zero;
        ID3D11Texture2D? texture = null;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)GetSlot(frame, 6))(frame, &surface));
            if (surface == IntPtr.Zero) throw new InvalidOperationException("WGC 帧表面为空");
            access = QueryInterface(surface, IidDxgiAccess);
            if (access == IntPtr.Zero) throw new InvalidOperationException("WGC 表面不支持 DXGI 访问");
            var iidTex = IidTexture2D;
            // IDirect3DDxgiInterfaceAccess 继承 IUnknown（3 槽基类）：GetInterface=槽3。
            Check(((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)GetSlot(access, 3))(access, &iidTex, &texPtr));
            texture = (ID3D11Texture2D)Marshal.GetObjectForIUnknown(texPtr);

            var desc = new D3D11_TEXTURE2D_DESC();
            texture.GetDesc(&desc);
            if (desc.Width < 2 || desc.Height < 2 || (long)desc.Width * desc.Height > TalosFrames.MaxPixels)
                throw new InvalidOperationException("WGC 纹理尺寸非法");
            if ((int)desc.Width != width || (int)desc.Height != height || desc.Format != Windows.Win32.Graphics.Dxgi.Common.DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM)
            {
                // 分辨率或格式变更：重建帧池尺寸后本轮跳过，下一轮取新尺寸帧；不跨尺寸硬拷以防撕裂，也不判死会话。
                RecreatePool(width, height);
                return false;
            }

            EnsureStaging((int)desc.Width, (int)desc.Height);
            _context!.CopyResource(_staging, texture);
            var mapped = new D3D11_MAPPED_SUBRESOURCE();
            _context.Map(_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
            try
            {
                if (mapped.pData == null || mapped.RowPitch < (uint)(width * 4)) throw new InvalidOperationException("WGC 行跨度非法");
                var rowBytes = width * 4;
                var total = checked(rowBytes * height);
                if (_lastPixels.Length != total) _lastPixels = new byte[total];
                fixed (byte* dst = _lastPixels)
                    for (var y = 0; y < height; y++)
                        Buffer.MemoryCopy((byte*)mapped.pData + (long)y * mapped.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
            }
            finally { _context.Unmap(_staging, 0); }
            Buffer.BlockCopy(_lastPixels, 0, destination, 0, _lastPixels.Length);
            _hasFrame = true;
            return true;
        }
        finally
        {
            if (texture is not null) Marshal.ReleaseComObject(texture);
            if (texPtr != IntPtr.Zero) Marshal.Release(texPtr);
            if (access != IntPtr.Zero) Marshal.Release(access);
            if (surface != IntPtr.Zero) Marshal.Release(surface);
        }
    }

    private void RecreatePool(int width, int height)
    {
        if (_pool == IntPtr.Zero || _winrtDevice == IntPtr.Zero) return;
        var recreate = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, SizeInt32, int>)GetSlot(_pool, 6);
        try { recreate(_pool, _winrtDevice, Bgra8PixelFormat, FramePoolBuffers, new SizeInt32(width, height)); } catch { }
    }

    private void EnsureStaging(int width, int height)
    {
        if (_staging is not null && _stageW == width && _stageH == height) return;
        if (_staging is not null) { Marshal.ReleaseComObject(_staging); _staging = null; }
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = Windows.Win32.Graphics.Dxgi.Common.DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING, CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            BindFlags = 0, MiscFlags = 0
        };
        desc.SampleDesc.Count = 1; desc.SampleDesc.Quality = 0;
        ID3D11Texture2D_unmanaged* raw = null;
        _device!.CreateTexture2D(&desc, null, &raw);
        if (raw == null) throw new InvalidOperationException("WGC staging 创建失败");
        try { _staging = (ID3D11Texture2D)Marshal.GetObjectForIUnknown((nint)raw); }
        finally { Marshal.Release((nint)raw); }
        _stageW = width; _stageH = height;
    }

    private static void ReleaseFrame(IntPtr frame)
    {
        if (frame == IntPtr.Zero) return;
        try
        {
            var closable = QueryInterface(frame, IidClosable);
            if (closable != IntPtr.Zero)
            {
                try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)GetSlot(closable, 6))(closable); }
                catch { }
                finally { Marshal.Release(closable); }
            }
        }
        catch { }
        finally { Marshal.Release(frame); }
    }

    private static IntPtr Activate(string className, Guid iid)
    {
        IntPtr hstr = IntPtr.Zero;
        try
        {
            if (WindowsCreateString(className, className.Length, out hstr) < 0) return IntPtr.Zero;
            var hr = RoGetActivationFactory(hstr, in iid, out var factory);
            return hr < 0 ? IntPtr.Zero : factory;
        }
        finally { if (hstr != IntPtr.Zero) WindowsDeleteString(hstr); }
    }

    private static IntPtr QueryInterface(IntPtr pUnk, Guid iid)
    {
        if (pUnk == IntPtr.Zero) return IntPtr.Zero;
        var local = iid;
        return Marshal.QueryInterface(pUnk, in local, out var result) < 0 ? IntPtr.Zero : result;
    }

    private static IntPtr QueryInterfaceForObject(object comObject, Guid iid)
    {
        var punk = Marshal.GetIUnknownForObject(comObject);
        try { return QueryInterface(punk, iid); }
        finally { Marshal.Release(punk); }
    }

    private static IntPtr GetSlot(IntPtr pUnk, int slot)
    {
        var vtbl = Marshal.ReadIntPtr(pUnk);
        return Marshal.ReadIntPtr(vtbl, slot * IntPtr.Size);
    }

    private static void Check(int hr) { if (hr < 0) throw new COMException($"WGC 调用失败 HRESULT=0x{hr:X8}", hr); }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_staging is not null) { try { Marshal.ReleaseComObject(_staging); } catch { } _staging = null; }
        foreach (var p in new[] { _session, _pool, _item, _winrtDevice, _dxgiDevice })
            if (p != IntPtr.Zero) { try { Marshal.Release(p); } catch { } }
        _session = _pool = _item = _winrtDevice = _dxgiDevice = IntPtr.Zero;
        if (_context is not null) { try { Marshal.ReleaseComObject(_context); } catch { } _context = null; }
        if (_device is not null) { try { Marshal.ReleaseComObject(_device); } catch { } _device = null; }
        _lastPixels = [];
    }
}
