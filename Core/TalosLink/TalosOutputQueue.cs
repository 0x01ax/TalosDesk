using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace TalosDesk.TalosLink;

/// <summary>单一可靠发送顺序。连续同按键移动只保留最新坐标，点击、键盘和控制消息都是合并边界；连续解码/呈现确认合并为同世代同阶段的最新序号。</summary>
internal sealed class TalosOutputQueue
{
    private sealed class Item(TalosPacket type, byte[] data)
    {
        internal readonly TalosPacket Type = type;
        internal readonly byte[] Data = data;
        internal int Epoch, X, Y, Buttons;
        internal long AckGeneration, AckSequence, EnqueuedAt;
        internal byte AckStage;
    }
    private readonly object _gate = new();
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private Item? _tailMove, _tailAck;
    private int _epoch, _buttons;

    internal bool TryWrite(TalosPacket type, byte[] data)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _tailMove = null; _tailAck = null;
            return _queue.Writer.TryWrite(new(type, data) { EnqueuedAt = now });
        }
    }

    internal bool TryPointer(int epoch, int x, int y, int buttons)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _tailAck = null;
            if (_tailMove is { } tail && tail.Epoch == epoch && tail.Buttons == buttons)
            {
                tail.X = x; tail.Y = y; tail.EnqueuedAt = now;
                return true;
            }
            var item = new Item(TalosPacket.Pointer, []) { Epoch = epoch, X = x, Y = y, Buttons = buttons, EnqueuedAt = now };
            if (!_queue.Writer.TryWrite(item)) return false;
            // 按下/抬起本身固定原始坐标，拖动的后续同状态移动才能合并。
            _tailMove = _epoch == epoch && _buttons == buttons ? item : null;
            _epoch = epoch; _buttons = buttons;
            return true;
        }
    }

    /// <summary>ACK 与输入共用单一写者队列：解码(1)/呈现(2)同世代同阶段合并为最新序号，跳过(5)/失败(4)独立排队。</summary>
    internal bool TryAcknowledge(long generation, long sequence, byte stage, long enqueuedAt)
    {
        lock (_gate)
        {
            _tailMove = null;
            if (stage is 1 or 2 && _tailAck is { } tail && tail.AckGeneration == generation && tail.AckStage == stage)
            {
                tail.AckSequence = sequence; tail.EnqueuedAt = enqueuedAt;
                return true;
            }
            var item = new Item(TalosPacket.Acknowledge, [])
            { AckGeneration = generation, AckSequence = sequence, AckStage = stage, EnqueuedAt = enqueuedAt };
            if (!_queue.Writer.TryWrite(item)) return false;
            _tailAck = stage is 1 or 2 ? item : null;
            return true;
        }
    }

    internal async IAsyncEnumerable<(TalosPacket Type, byte[] Data, long EnqueuedAt)> ReadAllTimedAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            byte[] data;
            lock (_gate)
            {
                if (ReferenceEquals(_tailMove, item)) _tailMove = null;
                if (ReferenceEquals(_tailAck, item)) _tailAck = null;
                data = item.Type switch
                {
                    TalosPacket.Pointer when item.Data.Length == 0
                        => TalosWire.Pack(w => { w.Write(item.Epoch); w.Write(item.X); w.Write(item.Y); w.Write(item.Buttons); }),
                    TalosPacket.Acknowledge when item.Data.Length == 0
                        => new TalosAck((int)item.AckGeneration, item.AckSequence, item.AckStage).Pack(),
                    _ => item.Data
                };
            }
            yield return (item.Type, data, item.EnqueuedAt);
        }
    }

    internal async IAsyncEnumerable<(TalosPacket Type, byte[] Data)> ReadAllAsync(
        [EnumeratorCancellation] CancellationToken token)
    {
        await foreach (var (type, data, _) in ReadAllTimedAsync(token).ConfigureAwait(false))
            yield return (type, data);
    }

    internal void Complete()
    {
        lock (_gate) { _tailMove = null; _tailAck = null; _queue.Writer.TryComplete(); }
    }
}
