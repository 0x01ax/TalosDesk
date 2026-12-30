using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace TalosDesk.TalosLink;

/// <summary>单一可靠发送顺序。连续同按键移动只保留最新坐标，点击、键盘和控制消息都是合并边界。</summary>
internal sealed class TalosOutputQueue
{
    private sealed class Item(TalosPacket type, byte[] data)
    {
        internal readonly TalosPacket Type = type;
        internal readonly byte[] Data = data;
        internal int Epoch, X, Y, Buttons;
    }
    private readonly object _gate = new();
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private Item? _tailMove;
    private int _epoch, _buttons;

    internal bool TryWrite(TalosPacket type, byte[] data)
    {
        lock (_gate)
        {
            _tailMove = null;
            return _queue.Writer.TryWrite(new(type, data));
        }
    }

    internal bool TryPointer(int epoch, int x, int y, int buttons)
    {
        lock (_gate)
        {
            if (_tailMove is { } tail && tail.Epoch == epoch && tail.Buttons == buttons)
            {
                tail.X = x; tail.Y = y;
                return true;
            }
            var item = new Item(TalosPacket.Pointer, []) { Epoch = epoch, X = x, Y = y, Buttons = buttons };
            if (!_queue.Writer.TryWrite(item)) return false;
            // 按下/抬起本身固定原始坐标，拖动的后续同状态移动才能合并。
            _tailMove = _epoch == epoch && _buttons == buttons ? item : null;
            _epoch = epoch; _buttons = buttons;
            return true;
        }
    }

    internal async IAsyncEnumerable<(TalosPacket Type, byte[] Data)> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            byte[] data;
            lock (_gate)
            {
                if (ReferenceEquals(_tailMove, item)) _tailMove = null;
                data = item.Type == TalosPacket.Pointer && item.Data.Length == 0
                    ? TalosWire.Pack(w => { w.Write(item.Epoch); w.Write(item.X); w.Write(item.Y); w.Write(item.Buttons); })
                    : item.Data;
            }
            yield return (item.Type, data);
        }
    }

    internal void Complete()
    {
        lock (_gate) { _tailMove = null; _queue.Writer.TryComplete(); }
    }
}
