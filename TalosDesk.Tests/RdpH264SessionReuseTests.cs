using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 常驻解码会话连续出帧的回归测试(钉 1.1.92 的 Windows 黑屏)。
///
/// 【背景】1.1.92 让 MfOutputSlot 把同一个 IMFSample/IMFMediaBuffer 跨
/// ProcessOutput 复用(省每帧 ~3.2MB 大对象堆分配)。真机表现:首帧之后
/// 每个 H.264 块解出来都是空帧,整屏被逐块盖黑;Linux 无 Media Foundation、
/// 不协商 AVC444,走 progressive,不受影响。
///
/// 【判据】同一段自包含 IDR 连喂多遍,会话必须连续吐出多帧**逐字节相同**
/// 的画面。复用输出样本一旦让解码器拒写,第二帧起就是空/黑帧,立刻对不上。
/// </summary>
public class RdpH264SessionReuseTests
{
    /// <summary>从测试输出目录向上找 TestData 里的真实码流。</summary>
    private static string FindStream()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 8 && dir is not null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "TestData", "testpic_idr.264");
            if (File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(AppContext.BaseDirectory, "TestData", "testpic_idr.264");
    }

#if TALOS_WINDOWS
    [Fact]
    public void SessionConsecutiveFramesFromSameIdrAreIdentical()
    {
        var path = FindStream();
        Assert.True(File.Exists(path), $"找不到测试码流 {path}");
        var annexB = File.ReadAllBytes(path);

        var session = MediaFoundationH264Session.TryOpen(out var note);
        Assert.True(session is not null, $"开会话失败: {note}");

        try
        {
            // 容量给足(提取尺寸以 MF 报告为准,这里只保证输出缓冲写得下)。
            session.SetSize(1920, 1088);

            // 同一段 IDR 连喂 4 遍:解码器有约一帧的输出延迟,
            // 只喂一遍时首帧还在 DPB 里,取不到。
            var frames = new List<byte[]>();
            for (var pass = 0; pass < 4; pass++)
            {
                session.Push(annexB);
                if (session.TryTakeFrame(out var nv12))
                    frames.Add((byte[])nv12.Clone());   // 会话原地复用托管缓冲,必须立刻拷贝
            }

            Assert.True(frames.Count >= 2, $"连喂 4 遍只取到 {frames.Count} 帧 —— 会话出帧链路断了");

            foreach (var frame in frames)
                Assert.False(IsFlat(frame), "取到纯色空帧 —— 解码器没往输出里写(输出样本被复用?)");

            for (var i = 1; i < frames.Count; i++)
                Assert.Equal(frames[0], frames[i]);
        }
        finally
        {
            session.Dispose();
        }
    }

    [Fact]
    public void AvcSessionRecordsBackendPlanesAndColorWithoutChangingFrames()
    {
        var stream = File.ReadAllBytes(FindStream());
        byte[] substream = [.. new RdpWriter().UInt32(1).UInt16(0).UInt16(0).UInt16(640).UInt16(360)
            .Byte(0).Byte(0).ToArray(), .. stream];
        byte[] wire = [.. new RdpWriter().UInt32(0x40000000u | (uint)substream.Length).ToArray(), .. substream];
        var performance = new RenderPerformance("AVC测试", enabled: true);
        using var session = RdpAvc444Session.TryOpen(true, out var note);
        Assert.NotNull(session);
        session.Performance = performance;
        var count = 0;
        for (var i = 0; i < 4; i++)
        {
            if (session.TryDecode(wire, 640, 368, out var frame, out _))
            {
                count++;
                Assert.False(IsFlat(frame), note);
            }
        }
        Assert.True(count >= 2);
        Assert.Equal(4, performance.Snapshot(RenderStage.AvcDecode).Count);
        Assert.Equal(count, performance.Snapshot(RenderStage.AvcPlanes).Count);
        Assert.Equal(count, performance.Snapshot(RenderStage.AvcColor).Count);
    }

    /// <summary>整帧是否只有一个值(全黑/全绿这类空帧)。</summary>
    private static bool IsFlat(byte[] frame)
    {
        var first = frame[0];
        foreach (var b in frame)
        {
            if (b != first)
                return false;
        }

        return true;
    }
#else
    [Fact(Skip = "Media Foundation 仅 Windows 有")]
    public void SessionConsecutiveFramesFromSameIdrAreIdentical()
    {
    }
#endif
}
