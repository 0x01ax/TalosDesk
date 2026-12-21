using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>一条 FastPath 更新:updateHeader 拆出来的类型/分片信息 + 它自己的数据段。</summary>
public readonly record struct FastPathUpdate(int UpdateCode, byte Fragment, byte[] Data, bool Compressed = false);

/// <summary>
/// 拆 TS_FP_UPDATE_PDU 里的 fpOutputUpdates 数组。
/// 每个 TS_FP_UPDATE = updateHeader(1) + [compressionFlags(1)] + size(2) + updateData(size)。
/// updateHeader 位:低 4 位 updateCode、中 2 位 fragmentation、高 2 位 compression。
/// </summary>
public static class RdpFastPath
{
    public const int UpdateTypeOrders = 0x0;
    public const int UpdateTypeBitmap = 0x1;
    public const int UpdateTypePalette = 0x2;
    public const int UpdateTypeSynchronize = 0x3;
    public const int UpdateTypeSurfaceCommands = 0x4;
    public const int UpdateTypePointerHidden = 0x5;
    public const int UpdateTypePointerDefault = 0x6;
    public const int UpdateTypePointerPosition = 0x8;
    public const int UpdateTypeColorPointer = 0x9;
    public const int UpdateTypeCachedPointer = 0xA;
    public const int UpdateTypeNewPointer = 0xB;
    public const int UpdateTypeLargePointer = 0xC;

    public const byte FragmentSingle = 0;
    public const byte FragmentLast = 1;
    public const byte FragmentFirst = 2;
    public const byte FragmentNext = 3;

    /// <summary>compression 位为 0x2 时 updateHeader 后会多一个 compressionFlags 字节。</summary>
    private const int CompressionUsed = 0x2;

    public static List<FastPathUpdate> ParseUpdates(byte[] payload)
    {
        var updates = new List<FastPathUpdate>();
        var pos = 0;

        while (pos + 3 <= payload.Length)
        {
            var header = payload[pos++];
            var updateCode = header & 0x0F;
            var fragment = (byte)((header >> 4) & 0x03);
            var compression = (header >> 6) & 0x03;

            if (compression == CompressionUsed)
            {
                if (pos >= payload.Length)
                    break;
                pos++;
            }

            if (pos + 2 > payload.Length)
                break;

            var size = payload[pos] | (payload[pos + 1] << 8);
            pos += 2;

            // 分片还没拼完时 size 只覆盖本片,这里按原样切出去,由上层决定怎么拼。
            if (size > payload.Length - pos)
                break;

            updates.Add(new FastPathUpdate(updateCode, fragment, payload[pos..(pos + size)], compression != 0));
            pos += size;
        }

        return updates;
    }

    public static string DescribeType(int updateCode) => updateCode switch
    {
        UpdateTypeOrders => "Orders",
        UpdateTypeBitmap => "Bitmap",
        UpdateTypePalette => "Palette",
        UpdateTypeSynchronize => "Synchronize",
        UpdateTypeSurfaceCommands => "SurfaceCommands",
        UpdateTypePointerHidden => "PointerHidden",
        UpdateTypePointerDefault => "PointerDefault",
        UpdateTypePointerPosition => "PointerPosition",
        UpdateTypeColorPointer => "ColorPointer",
        UpdateTypeCachedPointer => "CachedPointer",
        UpdateTypeNewPointer => "NewPointer",
        UpdateTypeLargePointer => "LargePointer",
        _ => $"未知(0x{updateCode:X})",
    };
}

/// <summary>
/// FastPath 更新分片重组 + 压缩保护。
///
/// 服务端会把一条大更新(整屏位图、32 位大指针)拆成 FIRST/…/LAST 多片,同一 PDU 内或跨 PDU 发,
/// 每片都有自己的 updateHeader + size。上层必须拼回完整载荷再解码 ——
/// 把单片直接喂给位图/指针解码只会得到半帧或解析失败。
///
/// 本端 General 能力集声明 compressionTypes = 0,服务端本不应压缩;但一旦 updateHeader 的
/// compression 位非 0,载荷就是压缩流,直接当位图头解只会花屏。这类更新一律丢弃并计数
/// (调用方限频记日志),同时把尚未拼完的旧分片作废,免得拿旧头配新数据。
/// </summary>
public sealed class RdpFastPathReassembler
{
    /// <summary>单条更新拼完后的上限(64 MB)。正常远达不到,这是防坏流无限增长的保护线。</summary>
    public const int MaxUpdateBytes = 64 * 1024 * 1024;

    private byte[]? _pending;
    private int _pendingCode = -1;

    /// <summary>累计丢弃的压缩更新条数(含压缩分片)。</summary>
    public int DroppedCompressed { get; private set; }

    /// <summary>累计丢弃的分片条数(孤儿 NEXT/LAST、序列中断、超限)。</summary>
    public int DroppedFragments { get; private set; }

    /// <summary>当前是否有拼到一半的更新。</summary>
    public bool HasPending => _pending is not null;

    /// <summary>
    /// 吃进一帧解析出的原始更新列表,返回可以交给解码层的完整更新列表。
    /// SINGLE 直接透传;FIRST/NEXT/LAST 拼成一条再吐出。
    /// </summary>
    public List<FastPathUpdate> Push(IReadOnlyList<FastPathUpdate> updates)
    {
        var result = new List<FastPathUpdate>(updates.Count);

        foreach (var update in updates)
        {
            if (update.Compressed)
            {
                if (_pending is not null)
                    DiscardPending();
                DroppedCompressed++;
                continue;
            }

            switch (update.Fragment)
            {
                case RdpFastPath.FragmentSingle:
                    if (_pending is not null)
                        DiscardPending();
                    result.Add(update);
                    break;

                case RdpFastPath.FragmentFirst:
                {
                    if (_pending is not null)
                        DiscardPending();
                    if (update.Data.Length > MaxUpdateBytes)
                    {
                        DroppedFragments++;
                        break;
                    }
                    _pending = update.Data;
                    _pendingCode = update.UpdateCode;
                    break;
                }

                case RdpFastPath.FragmentNext:
                    if (_pending is null || _pendingCode != update.UpdateCode)
                    {
                        DroppedFragments++;
                        break;
                    }
                    if ((long)_pending.Length + update.Data.Length > MaxUpdateBytes)
                    {
                        DiscardPending();
                        break;
                    }
                    _pending = Concat(_pending, update.Data);
                    break;

                case RdpFastPath.FragmentLast:
                    if (_pending is null || _pendingCode != update.UpdateCode)
                    {
                        DroppedFragments++;
                        break;
                    }
                    if ((long)_pending.Length + update.Data.Length > MaxUpdateBytes)
                    {
                        DiscardPending();
                        break;
                    }
                    {
                        var code = _pendingCode;
                        var data = Concat(_pending, update.Data);
                        _pending = null;
                        _pendingCode = -1;
                        result.Add(new FastPathUpdate(code, RdpFastPath.FragmentSingle, data));
                    }
                    break;

                default:
                    DroppedFragments++;
                    break;
            }
        }

        return result;
    }

    /// <summary>断链/重连时清掉半截分片。</summary>
    public void Reset()
    {
        _pending = null;
        _pendingCode = -1;
    }

    private void DiscardPending()
    {
        _pending = null;
        _pendingCode = -1;
        DroppedFragments++;
    }

    private static byte[] Concat(byte[] a, byte[] b)
    {
        if (a.Length == 0)
            return b;
        if (b.Length == 0)
            return a;

        var merged = GC.AllocateUninitializedArray<byte>(a.Length + b.Length);
        Buffer.BlockCopy(a, 0, merged, 0, a.Length);
        Buffer.BlockCopy(b, 0, merged, a.Length, b.Length);
        return merged;
    }
}
