using System.Runtime.InteropServices;
using TalosDesk.Remote;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

internal sealed partial class WindowsTalosDesktop
{
    private readonly object _cursorGate = new();
    private nint _lastCursorHandle;
    private long _lastShapeRead;
    private RemotePointerShape? _lastCursorShape;
    private PointerOrigin? _cursorOrigin;

    public TalosCursorSnapshot? CaptureCursor(string monitorId)
    {
        var previous = EnterPhysicalPixels();
        try { return CaptureCursorPhysical(monitorId); }
        finally { LeavePhysicalPixels(previous); }
    }

    private TalosCursorSnapshot? CaptureCursorPhysical(string monitorId)
    {
        lock (_cursorGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureDesktop();
            var origin = Volatile.Read(ref _pointerOrigin);
            if (origin.MonitorId != monitorId || origin.Width < 1 || origin.Height < 1) return null;
            if (!ReferenceEquals(_cursorOrigin, origin))
            {
                _cursorOrigin = origin; _lastCursorHandle = 0; _lastCursorShape = null; _lastShapeRead = 0;
            }
            var info = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            if (!GetCursorInfo(ref info)) return null;
            var x = info.X - origin.X; var y = info.Y - origin.Y;
            var visible = (info.Flags & 3) == 1;
            var outside = x < 0 || y < 0 || x >= origin.Width || y >= origin.Height;
            var now = Environment.TickCount64;
            if (visible && !outside && (info.Cursor != _lastCursorHandle || now - _lastShapeRead >= 200))
            {
                var next = ReadCursorShape(info.Cursor);
                if (next is null) return new(Math.Clamp(x, 0, origin.Width - 1), Math.Clamp(y, 0, origin.Height - 1),
                    origin.Width, origin.Height, visible, _lastCursorShape, outside, Available: false);
                if (next is not null && _lastCursorShape is { } old && next.Width == old.Width && next.Height == old.Height &&
                    next.HotspotX == old.HotspotX && next.HotspotY == old.HotspotY && next.Bgra.AsSpan().SequenceEqual(old.Bgra)) next = old;
                _lastCursorShape = next; _lastCursorHandle = info.Cursor; _lastShapeRead = now;
            }
            EnsureDesktop();
            return new(Math.Clamp(x, 0, origin.Width - 1), Math.Clamp(y, 0, origin.Height - 1),
                origin.Width, origin.Height, visible, _lastCursorShape, outside);
        }
    }

    private static RemotePointerShape? ReadCursorShape(nint cursor)
    {
        if (!GetIconInfo(cursor, out var icon)) return null;
        try
        {
            var bitmap = icon.Color != 0 ? icon.Color : icon.Mask;
            if (GetObjectW(bitmap, Marshal.SizeOf<CursorBitmap>(), out var data) == 0) return null;
            var width = data.Width; var height = icon.Color != 0 ? data.Height : data.Height / 2;
            if (width is < 1 or > 256 || height is < 1 or > 256 || icon.XHotspot >= width || icon.YHotspot >= height) return null;
            var dc = CreateCompatibleDC(0);
            if (dc == 0) return null;
            nint dib = 0, previous = 0;
            try
            {
                var bmi = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
                dib = CreateDIBSection(dc, ref bmi, 0, out var bits, 0, 0);
                if (dib == 0 || bits == 0) return null;
                previous = SelectObject(dc, dib);
                var black = new byte[width * height * 4];
                var white = new byte[black.Length];
                for (var i = 0; i < white.Length; i += 4) white[i] = white[i + 1] = white[i + 2] = 255;
                Marshal.Copy(black, 0, bits, black.Length);
                if (!DrawIconEx(dc, 0, 0, cursor, width, height, 0, 0, 3)) return null;
                GdiFlush(); Marshal.Copy(bits, black, 0, black.Length);
                Marshal.Copy(white, 0, bits, white.Length);
                if (!DrawIconEx(dc, 0, 0, cursor, width, height, 0, 0, 3)) return null;
                GdiFlush(); Marshal.Copy(bits, white, 0, white.Length);
                return TalosCursorPixels.Compose(black, white, width, height, (int)icon.XHotspot, (int)icon.YHotspot);
            }
            finally { if (previous != 0) SelectObject(dc, previous); if (dib != 0) DeleteObject(dib); DeleteDC(dc); }
        }
        finally { if (icon.Mask != 0) DeleteObject(icon.Mask); if (icon.Color != 0) DeleteObject(icon.Color); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CursorBitmap { public int Type, Width, Height, WidthBytes; public ushort Planes, BitsPixel; public nint Bits; }
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int GetObjectW(nint obj, int size, out CursorBitmap bitmap);
}
