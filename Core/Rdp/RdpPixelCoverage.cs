using System.Numerics;

namespace TalosDesk.Rdp;

/// <summary>首幅画面的精确像素覆盖。重叠与包围框不会填补空洞，覆盖完成后释放位图。</summary>
internal sealed class RdpPixelCoverage(int width, int height)
{
    private ulong[]? _bits;
    private long _covered;
    internal bool Complete => _covered == (long)width * height;

    internal void Mark(GfxRect rect)
    {
        if (Complete) return;
        var area = rect.Clip(width, height);
        if (area.IsEmpty) return;
        _bits ??= new ulong[checked((int)(((long)width * height + 63) / 64))];
        for (var y = area.Y; y < area.Y + area.Height; y++)
        {
            var start = (long)y * width + area.X;
            var end = start + area.Width;
            while (start < end)
            {
                var index = (int)(start >> 6);
                var shift = (int)(start & 63);
                var count = (int)Math.Min(64 - shift, end - start);
                var mask = (ulong.MaxValue >> (64 - count)) << shift;
                _covered += BitOperations.PopCount(mask & ~_bits[index]);
                _bits[index] |= mask;
                start += count;
            }
        }
        if (Complete) _bits = null;
    }

    internal bool Contains(GfxRect rect)
    {
        var area = rect.Clip(width, height);
        if (area.IsEmpty) return false;
        if (Complete) return true;
        if (_bits is null) return false;
        for (var y = area.Y; y < area.Y + area.Height; y++)
        {
            var start = (long)y * width + area.X;
            var end = start + area.Width;
            while (start < end)
            {
                var shift = (int)(start & 63);
                var count = (int)Math.Min(64 - shift, end - start);
                var mask = (ulong.MaxValue >> (64 - count)) << shift;
                if ((_bits[(int)(start >> 6)] & mask) != mask) return false;
                start += count;
            }
        }
        return true;
    }
}
