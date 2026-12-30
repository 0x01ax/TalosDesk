using System.Text;

namespace TalosDesk.TalosLink;

/// <summary>v6 桌面状态：区分会话断开、正在恢复、无显示器与捕获失败，供客户端显示明确原因而不是长期等待画面。</summary>
public enum TalosDesktopState : byte
{
    Ready = 0,
    SessionDisconnected = 1,
    Recovering = 2,
    NoMonitor = 3,
    CaptureFailed = 4,
    SignInRequired = 5,
}

/// <summary>
/// v6 桌面状态与桌面代次：Epoch 标识一次桌面重建（会话恢复、桌面切换、工作进程重启），视频流与输入权限围绕它隔离。
/// Generation 是当前生效的视频流代次，客户端只有在收到并解码该代次关键帧后才视为桌面恢复完成。
/// </summary>
public sealed record TalosDesktopStatus(TalosDesktopState State, int Epoch, int Generation, string Detail = "")
{
    internal const int MaxDetailBytes = 512;

    internal byte[] Pack() => TalosWire.Pack(w =>
    {
        w.Write((byte)State); w.Write(Epoch); w.Write(Generation);
        TalosWire.Text(w, Truncate(Detail));
    });

    internal static TalosDesktopStatus Parse(byte[] data)
    {
        using var r = TalosWire.Reader(data);
        var state = (TalosDesktopState)r.ReadByte();
        if (!Enum.IsDefined(state)) throw new InvalidDataException("TalosLink 桌面状态非法");
        var epoch = r.ReadInt32(); var generation = r.ReadInt32();
        var detail = TalosWire.ReadText(r, MaxDetailBytes);
        TalosWire.End(r);
        if (epoch < 0 || generation < 0) throw new InvalidDataException("TalosLink 桌面状态非法");
        return new(state, epoch, generation, detail);
    }

    private static string Truncate(string text)
    {
        if (text.Length == 0 || Encoding.UTF8.GetByteCount(text) <= MaxDetailBytes) return text;
        var builder = new StringBuilder();
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > MaxDetailBytes) break;
            builder.Append(rune.ToString());
            bytes += size;
        }
        return builder.ToString();
    }
}
