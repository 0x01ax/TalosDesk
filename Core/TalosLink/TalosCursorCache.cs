using TalosDesk.Remote;

namespace TalosDesk.TalosLink;

/// <summary>一个连接的光标缓存。只有持有对应形状版本才能发布完整状态。</summary>
internal sealed class TalosCursorCache
{
    private long _sequence, _shapeId;
    private RemotePointerShape _shape = TalosCursorPacket.DefaultArrow;
    private RemoteCursorUpdate? _latest;
    internal RemoteCursorUpdate? Latest => Volatile.Read(ref _latest);
    internal bool NeedsShape { get; private set; }

    /// <summary>桌面/工作进程进入新世代：工作进程光标序号从 1 重新开始，必须丢弃上一代的序号与形状。</summary>
    internal void Reset()
    {
        _sequence = 0;
        _shapeId = 0;
        _shape = TalosCursorPacket.DefaultArrow;
        NeedsShape = false;
        Volatile.Write(ref _latest, null);
    }

    internal RemoteCursorUpdate? Accept(TalosCursorPacket packet)
    {
        if (packet.Sequence <= _sequence) return null;
        _sequence = packet.Sequence;
        if (packet.ShapeChanged) { _shapeId = packet.ShapeId; _shape = packet.Cursor.Shape ?? TalosCursorPacket.DefaultArrow; }
        if (packet.ShapeId != _shapeId) { NeedsShape = true; return null; }
        NeedsShape = false;
        var c = packet.Cursor;
        var update = new RemoteCursorUpdate(packet.Sequence,
            new(_shape, c.Visible, c.DesktopWidth, c.DesktopHeight, c.OutsideSharedDesktop, c.Available), c.X, c.Y);
        Volatile.Write(ref _latest, update);
        return update;
    }
}
