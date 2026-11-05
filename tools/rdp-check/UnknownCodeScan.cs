using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 找「未知码」出现的确切位置,把那个位置的字节上下文打出来。
///
/// 「未知码 0x05」说明解码器把某个字节读成了 0xF5 之类的 MEGA_MEGA 码。
/// 把那个位置前后 16 字节打出来,就能看出是哪一步走偏了 ——
/// 是 order 头解析错了,还是像素数据的字节数算错了。
/// </summary>
internal static class UnknownCodeScan
{
    public static int Run(string path)
    {
        var raw = File.ReadAllBytes(path);
        Console.WriteLine($"码流 {raw.Length} 字节");

        RdpRleDecoder.TraceOrders = true;
        var pixels = RdpRleDecoder.Decompress(raw, 4, 64, 64);
        RdpRleDecoder.TraceOrders = false;

        Console.WriteLine($"像素 {RdpRleDecoder.LastPixelsWritten}/4096,消费 {RdpRleDecoder.LastBytesConsumed}/{raw.Length},停止 {RdpRleDecoder.LastStop}");

        var trace = RdpRleDecoder.Trace;
        Console.WriteLine($"order 数 {trace.Count}");
        foreach (var t in trace.Take(40))
            Console.WriteLine("  " + t);

        return 0;
    }
}
