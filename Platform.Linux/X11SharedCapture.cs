using System.Runtime.InteropServices;

namespace TalosDesk.PlatformSupport;

/// <summary>MIT-SHM 会话资源。共享段仅当前用户可读写，附加失败返回 XGetImage 路径。</summary>
internal sealed class X11SharedCapture : IDisposable
{
    private static readonly object ErrorGate = new();
    private readonly nint _display;
    private nint _image, _segment;
    private Segment _info = new() { Id = -1, Address = -1 };
    private bool _attached;
    public nint Image => _image;
    [StructLayout(LayoutKind.Sequential)] private struct Segment
    { public nuint ServerId; public int Id; public nint Address; public int ReadOnly; }
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ErrorHandler(nint display, nint error);
    private X11SharedCapture(nint display) => _display = display;
    public static X11SharedCapture? TryCreate(nint display, int width, int height)
    {
        var capture = new X11SharedCapture(display);
        var succeeded = false;
        try
        {
            if (IntPtr.Size != 8 || !XShmQueryExtension(display)) return null;
            capture._segment = Marshal.AllocHGlobal(Marshal.SizeOf<Segment>());
            Marshal.StructureToPtr(capture._info, capture._segment, false);
            var screen = XDefaultScreen(display);
            capture._image = XShmCreateImage(display, XDefaultVisual(display, screen), (uint)XDefaultDepth(display, screen),
                2, 0, capture._segment, (uint)width, (uint)height);
            if (capture._image == 0) return null;
            var stride = Marshal.ReadInt32(capture._image, 44);
            if (stride < width * 3 || stride > width * 8) return null;
            capture._info.Id = shmget(0, (nuint)checked(stride * height), 0x200 | 0x180);
            if (capture._info.Id < 0) return null;
            capture._info.Address = shmat(capture._info.Id, 0, 0);
            if (capture._info.Address == -1) return null;
            Marshal.WriteIntPtr(capture._image, 16, capture._info.Address);
            Marshal.StructureToPtr(capture._info, capture._segment, false);
            // XShmAttach 的 BadAccess 是异步 X 错误，必须同步核验，不能依赖返回值。
            lock (ErrorGate)
            {
                XSync(display, false);
                var failed = false; nint previous = 0;
                ErrorHandler handler = (d, error) =>
                {
                    if (d == display) { failed = true; return 0; }
                    return previous == 0 ? 0 : Marshal.GetDelegateForFunctionPointer<ErrorHandler>(previous)(d, error);
                };
                previous = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(handler));
                try { capture._attached = XShmAttach(display, capture._segment); XSync(display, false); }
                finally { XSetErrorHandler(previous); GC.KeepAlive(handler); }
                if (failed) capture._attached = false;
            }
            if (!capture._attached) return null;
            if (shmctl(capture._info.Id, 0, 0) != 0) return null; // IPC_RMID：进程异常退出后也不会泄漏。
            succeeded = true;
            return capture;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or OverflowException) { return null; }
        finally { if (!succeeded) capture.Dispose(); }
    }
    public bool Capture(nuint root, int x, int y)
    {
        lock (ErrorGate)
        {
            var failed = false; nint previous = 0;
            ErrorHandler handler = (d, error) =>
            {
                if (d == _display) { failed = true; return 0; }
                return previous == 0 ? 0 : Marshal.GetDelegateForFunctionPointer<ErrorHandler>(previous)(d, error);
            };
            previous = XSetErrorHandler(Marshal.GetFunctionPointerForDelegate(handler));
            try { var result = XShmGetImage(_display, root, _image, x, y, nuint.MaxValue); XSync(_display, false); return result && !failed; }
            finally { XSetErrorHandler(previous); GC.KeepAlive(handler); }
        }
    }
    public void Dispose()
    {
        if (_attached) { XShmDetach(_display, _segment); XSync(_display, false); _attached = false; }
        if (_image != 0) { Marshal.WriteIntPtr(_image, 16, 0); XDestroyImage(_image); _image = 0; }
        if (_info.Address != -1) { shmdt(_info.Address); _info.Address = -1; }
        if (_info.Id >= 0) { shmctl(_info.Id, 0, 0); _info.Id = -1; }
        if (_segment != 0) { Marshal.FreeHGlobal(_segment); _segment = 0; }
    }
    [DllImport("libXext.so.6")] private static extern bool XShmQueryExtension(nint display);
    [DllImport("libXext.so.6")] private static extern nint XShmCreateImage(nint display, nint visual, uint depth, int format, nint data, nint segment, uint width, uint height);
    [DllImport("libXext.so.6")] private static extern bool XShmAttach(nint display, nint segment);
    [DllImport("libXext.so.6")] private static extern bool XShmDetach(nint display, nint segment);
    [DllImport("libXext.so.6")] private static extern bool XShmGetImage(nint display, nuint drawable, nint image, int x, int y, nuint planes);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(nint display);
    [DllImport("libX11.so.6")] private static extern nint XDefaultVisual(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDefaultDepth(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDestroyImage(nint image);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, bool discard);
    [DllImport("libX11.so.6")] private static extern nint XSetErrorHandler(nint handler);
    [DllImport("libc.so.6", SetLastError = true)] private static extern int shmget(int key, nuint size, int flags);
    [DllImport("libc.so.6", SetLastError = true)] private static extern nint shmat(int id, nint address, int flags);
    [DllImport("libc.so.6", SetLastError = true)] private static extern int shmdt(nint address);
    [DllImport("libc.so.6", SetLastError = true)] private static extern int shmctl(int id, int command, nint info);
}
