using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>
/// 纯色只是需要复核的候选，不能单凭颜色永久拒绝桌面。
/// 只有显式刷新发出后重新覆盖整幅画面，且颜色与候选一致，才接受纯色首屏。
/// 本类由接收线程调用；计时器、空帧及重复提交不会形成重绘证据。
/// </summary>
internal sealed class RdpFirstImageConfirmation
{
    private int? _candidate;
    private bool _refreshPending;
    internal bool Accepted { get; private set; }

    internal bool BeginRefresh()
    {
        if (Accepted || _candidate is null || _refreshPending) return false;
        _refreshPending = true;
        return true;
    }

    internal bool Commit(byte[] pixels, int width, int height)
    {
        if (Accepted) return true;
        if (!PlaceholderDetector.IsUniformColor(pixels, width, height))
            return Accepted = true;

        var color = pixels[0] | pixels[1] << 8 | pixels[2] << 16;
        if (_refreshPending && _candidate is int previous && SameColor(previous, color))
            return Accepted = true;

        _candidate = color;
        _refreshPending = false;
        return false;
    }

    private static bool SameColor(int a, int b) =>
        Math.Abs((a & 255) - (b & 255)) <= 2 &&
        Math.Abs(((a >> 8) & 255) - ((b >> 8) & 255)) <= 2 &&
        Math.Abs(((a >> 16) & 255) - ((b >> 16) & 255)) <= 2;
}
