using System.Threading.Channels;

namespace TalosDesk.TalosLink;

/// <summary>服务端读循环与输入注入线程之间的有界队列。连续同按键移动只保留最新坐标，按键、文本、滚轮和剪贴板都是合并边界。</summary>
internal sealed class TalosInputQueue
{
    internal sealed class Item(TalosPacket type)
    {
        internal readonly TalosPacket Type = type;
        internal int Epoch, KeySym, X, Y, Delta, Buttons;
        internal bool Down, Horizontal;
        internal string? Text;
        internal long EnqueuedAt;
    }
    private readonly object _gate = new();
    private readonly Channel<Item> _queue = Channel.CreateBounded<Item>(
        new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private Item? _tailPointer;
    private int _epoch, _buttons;

    internal bool TryKey(int epoch, bool down, int keysym, long enqueuedAt)
        => Enqueue(new Item(TalosPacket.Key) { Epoch = epoch, Down = down, KeySym = keysym, EnqueuedAt = enqueuedAt });

    internal bool TryText(int epoch, string text, long enqueuedAt)
        => Enqueue(new Item(TalosPacket.Text) { Epoch = epoch, Text = text, EnqueuedAt = enqueuedAt });

    internal bool TryWheel(int epoch, int delta, bool horizontal, long enqueuedAt)
        => Enqueue(new Item(TalosPacket.Wheel) { Epoch = epoch, Delta = delta, Horizontal = horizontal, EnqueuedAt = enqueuedAt });

    internal bool TryClipboard(int epoch, string text, long enqueuedAt)
        => Enqueue(new Item(TalosPacket.Clipboard) { Epoch = epoch, Text = text, EnqueuedAt = enqueuedAt });

    private bool Enqueue(Item item)
    {
        lock (_gate)
        {
            // 被拒绝的条目不能破坏队尾指针的合并状态。
            if (!_queue.Writer.TryWrite(item)) return false;
            _tailPointer = null;
            return true;
        }
    }

    internal bool TryPointer(int epoch, int x, int y, int buttons, long enqueuedAt)
    {
        lock (_gate)
        {
            if (_tailPointer is { } tail && tail.Epoch == epoch && tail.Buttons == buttons)
            {
                tail.X = x; tail.Y = y; tail.EnqueuedAt = enqueuedAt;
                return true;
            }
            var item = new Item(TalosPacket.Pointer) { Epoch = epoch, X = x, Y = y, Buttons = buttons, EnqueuedAt = enqueuedAt };
            if (!_queue.Writer.TryWrite(item)) return false;
            // 按下/抬起本身固定原始坐标，拖动的后续同状态移动才能合并。
            _tailPointer = _epoch == epoch && _buttons == buttons ? item : null;
            _epoch = epoch; _buttons = buttons;
            return true;
        }
    }

    /// <summary>在专用注入线程上阻塞读取；读出的条目不再被后续移动合并。</summary>
    internal bool TryRead(CancellationToken token, out Item? item)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_queue.Reader.TryRead(out item))
                {
                    if (ReferenceEquals(_tailPointer, item)) _tailPointer = null;
                    return true;
                }
            }
            if (!_queue.Reader.WaitToReadAsync(token).AsTask().GetAwaiter().GetResult())
            {
                item = null;
                return false;
            }
        }
    }

    internal void Complete()
    {
        lock (_gate) { _tailPointer = null; _queue.Writer.TryComplete(); }
    }
}
