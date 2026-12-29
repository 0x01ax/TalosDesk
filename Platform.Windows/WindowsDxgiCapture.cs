using System.Runtime.InteropServices;
using TalosDesk.TalosLink;
using Windows.Win32;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using Windows.Win32.Graphics.Dxgi.Common;

namespace TalosDesk.PlatformSupport;

/// <summary>Desktop Duplication 会话，复用 staging 与像素缓存。ACCESS_LOST 交给宿主停止共享。</summary>
internal sealed class WindowsDxgiCapture : IDisposable
{
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private DXGI_OUTDUPL_DESC _description;
    private byte[] _pixels = [];
    private bool _separateCursor;
    private WindowsDxgiCapture() { }
    public static unsafe WindowsDxgiCapture? TryCreate(nint monitor)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return null;
        var capture = new WindowsDxgiCapture();
        IDXGIFactory1? factory = null;
        try
        {
            PInvoke.CreateDXGIFactory1(out factory).ThrowOnFailure();
            for (uint adapterIndex = 0; adapterIndex < 32; adapterIndex++)
            {
                if (factory!.EnumAdapters1(adapterIndex, out var adapter).Failed) break;
                try
                {
                    for (uint outputIndex = 0; outputIndex < 64; outputIndex++)
                    {
                        if (adapter.EnumOutputs(outputIndex, out var output).Failed) break;
                        try
                        {
                            if ((nint)output.GetDesc().Monitor.Value != monitor) continue;
                            PInvoke.D3D11CreateDevice(adapter, D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_UNKNOWN, default,
                                D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT, ReadOnlySpan<D3D_FEATURE_LEVEL>.Empty, 7,
                                out capture._device, out capture._context).ThrowOnFailure();
                            ((IDXGIOutput1)output).DuplicateOutput(capture._device, out capture._duplication);
                            var desc = new DXGI_OUTDUPL_DESC(); capture._duplication.GetDesc(&desc); capture._description = desc;
                            return capture;
                        }
                        finally { Release(output); }
                    }
                }
                finally { Release(adapter); }
            }
            capture.Dispose(); return null;
        }
        catch (COMException) { capture.Dispose(); return null; }
        finally { Release(factory); }
    }
    public unsafe bool Capture(byte[] destination, int width, int height, out bool separateCursor, int waitMs = 0, bool onlyNew = false)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) throw new PlatformNotSupportedException("DXGI 不可用");
        separateCursor = _separateCursor;
        ObjectDisposedException.ThrowIf(_duplication is null, this);
        IDXGIResource? resource = null; var acquired = false;
        try
        {
            var info = new DXGI_OUTDUPL_FRAME_INFO();
            try { _duplication.AcquireNextFrame((uint)Math.Clamp(waitMs, 0, 100), &info, out var acquiredResource); resource = acquiredResource; acquired = true; }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x887a0027))
            {
                // 超时说明桌面无新帧：onlyNew 直接跳过；普通 Capture 返回 false 让宿主用 GDI BitBlt 取全屏。
                separateCursor = _separateCursor; return false;
            }
            if (info.LastMouseUpdateTime != 0) _separateCursor = info.PointerPosition.Visible;
            var texture = (ID3D11Texture2D)resource;
            var desc = new D3D11_TEXTURE2D_DESC(); texture.GetDesc(&desc);
            if (desc.Width < 1 || desc.Height < 1 || (long)desc.Width * desc.Height > TalosFrames.MaxPixels)
                throw new InvalidOperationException("DXGI 捕获尺寸非法");
            // 会话变更先停止共享；绝不把新纹理拷入旧 staging 后继续读取旧画幅。
            if (desc.Width != _description.ModeDesc.Width || desc.Height != _description.ModeDesc.Height
                || desc.Format != DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM
                || desc.MipLevels != 1 || desc.ArraySize != 1 || desc.SampleDesc.Count != 1)
                throw new InvalidOperationException("DXGI 输出资源已变更，共享已停止");
            var identity = _description.Rotation is DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_IDENTITY or DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_UNSPECIFIED;
            if (_staging is null)
            {
                desc.Usage = D3D11_USAGE.D3D11_USAGE_STAGING; desc.BindFlags = 0;
                desc.CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ; desc.MiscFlags = 0;
                ID3D11Texture2D_unmanaged* raw = null;
                _device!.CreateTexture2D(&desc, null, &raw);
                if (raw == null) throw new InvalidOperationException("DXGI staging 创建失败");
                try { _staging = (ID3D11Texture2D)Marshal.GetObjectForIUnknown((nint)raw); }
                finally { Marshal.Release((nint)raw); }
                _pixels = identity ? [] : new byte[checked((int)(desc.Width * desc.Height * 4))];
            }
            _context!.CopyResource(_staging, texture);
            var mapped = new D3D11_MAPPED_SUBRESOURCE();
            _context.Map(_staging, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
            try
            {
                if (mapped.RowPitch < desc.Width * 4 || mapped.pData == null) throw new InvalidOperationException("DXGI 行跨度非法");
                var rowBytes = checked((int)desc.Width * 4);
                if (identity && width == desc.Width && height == desc.Height)
                {
                    // 直通拷贝：映射显存 -> 目标 BGRA，省掉中间大数组与 2160 次 P/Invoke。
                    fixed (byte* dst = destination)
                        for (var y = 0; y < desc.Height; y++)
                            Buffer.MemoryCopy((byte*)mapped.pData + (long)y * mapped.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
                    separateCursor = _separateCursor; return true;
                }
                if (_pixels.Length != (long)desc.Width * desc.Height * 4) _pixels = new byte[checked((int)(desc.Width * desc.Height * 4))];
                fixed (byte* dst = _pixels)
                    for (var y = 0; y < desc.Height; y++)
                        Buffer.MemoryCopy((byte*)mapped.pData + (long)y * mapped.RowPitch, dst + (long)y * rowBytes, rowBytes, rowBytes);
            }
            finally { _context.Unmap(_staging, 0); }
            CopyRotated(destination, width, height); separateCursor = _separateCursor; return true;
        }
        catch (COMException ex) { throw new InvalidOperationException("DXGI 桌面会话已失效，共享已停止", ex); }
        finally
        {
            Release(resource);
            if (acquired)
                try { _duplication.ReleaseFrame(); }
                catch (COMException ex) { throw new InvalidOperationException("DXGI 桌面会话已失效，共享已停止", ex); }
        }
    }
    private void CopyRotated(byte[] destination, int width, int height)
    {
        CopyPixels(_pixels, destination, checked((int)_description.ModeDesc.Width), checked((int)_description.ModeDesc.Height),
            width, height, _description.Rotation);
    }
    internal static void CopyPixels(byte[] pixels, byte[] destination, int w, int h, int width, int height, DXGI_MODE_ROTATION rotation)
    {
        TalosFrames.ValidateSize(w, h); TalosFrames.ValidateSize(width, height);
        if (destination.Length != checked(width * height * 4) || pixels.Length != checked(w * h * 4)) throw new InvalidOperationException("DXGI 画幅已变更");
        if (rotation is DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_IDENTITY or DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_UNSPECIFIED)
        {
            if (w != width || h != height) throw new InvalidOperationException("DXGI 输出尺寸已变更");
            pixels.CopyTo(destination, 0); return;
        }
        var quarter = rotation is DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_ROTATE90 or DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_ROTATE270;
        if (width != (quarter ? h : w) || height != (quarter ? w : h)) throw new InvalidOperationException("DXGI 旋转画幅非法");
        var source = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan()); var target = MemoryMarshal.Cast<byte, uint>(destination.AsSpan());
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var at = rotation switch
                {
                    DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_ROTATE90 => (h - 1 - x) * w + y,
                    DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_ROTATE180 => (h - 1 - y) * w + w - 1 - x,
                    DXGI_MODE_ROTATION.DXGI_MODE_ROTATION_ROTATE270 => x * w + w - 1 - y,
                    _ => throw new InvalidOperationException("DXGI 旋转不支持")
                };
                target[y * width + x] = source[at];
            }
    }
    private static void Release(object? value) { if (value is not null) Marshal.ReleaseComObject(value); }
    public void Dispose()
    {
        Release(_staging); Release(_duplication); Release(_context); Release(_device);
        _staging = null; _duplication = null; _context = null; _device = null; _pixels = [];
    }
}
