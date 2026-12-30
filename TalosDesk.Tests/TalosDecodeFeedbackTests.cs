using System.Net.Sockets;
using System.Reflection;
using System.Threading.Channels;
using TalosDesk.Remote;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosDecodeFeedbackTests
{
    [Fact]
    public async Task MissingDependencyReleasesCreditAndOnlyFullBaselineResumesPresentation()
    {
        using var stream = new MemoryStream(); using var client = Client(stream);
        var presented = new List<RemoteFrame>(); client.Frame += presented.Add;
        var codec = new TalosFrames();
        TalosVideoFrame Video(long seq, bool full)
        {
            using var capture = new TalosCapture(Enumerable.Repeat((byte)seq, 64 * 64 * 4).ToArray(), 64, 64);
            return new(TalosCodec.Bgra, 1, seq, 0, 64, 64, full, codec.Encode(capture, full)!);
        }
        var first = Video(1, true); _ = Video(2, false); var third = Video(3, false); var fourth = Video(4, false); var repaired = Video(5, true);
        Process(client, first); Process(client, third); Process(client, fourth); Process(client, repaired);
        Assert.Equal(2, presented.Count); Assert.Equal(5, client.FrameSequence);
        Assert.Equal((byte)5, presented[1].Source![0]);
        // ACK 经单一输出队列发送：解码成功释放额度，跳过明确回报，最终由完整基线恢复呈现。
        var output = (TalosOutputQueue)typeof(TalosClient).GetField("_output", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        output.Complete();
        var stages = new List<byte>();
        await foreach (var (type, data) in output.ReadAllAsync(CancellationToken.None))
            if (type == TalosPacket.Acknowledge) stages.Add(TalosAck.Parse(data).Stage);
        Assert.Equal(new byte[] { 1, 5, 5, 1 }, stages.ToArray());
    }

    [Fact]
    public void AdmissionKeepsAlreadyQueuedDependenciesAndDoesNotCountDuplicateUdpFrames()
    {
        using var stream = new MemoryStream(); using var client = Client(stream);
        TalosVideoFrame Video(long seq) => new(TalosCodec.Bgra, 1, seq, 0, 64, 64, seq == 1, [1]);
        void Enqueue(TalosVideoFrame frame) => Method("EnqueueVideo").Invoke(client, [frame, true]);
        var first = Video(1); var second = Video(2); var third = Video(3);
        Enqueue(first); Enqueue(first); Enqueue(second); Enqueue(second); Enqueue(third);
        var queue = (Channel<(TalosVideoFrame Video, bool Udp)>)typeof(TalosClient).GetField("_videoQueue", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        Assert.True(queue.Reader.TryRead(out var readFirst)); Assert.Same(first, readFirst.Video);
        Assert.True(queue.Reader.TryRead(out var readSecond)); Assert.Same(second, readSecond.Video);
        Assert.False(queue.Reader.TryRead(out _));
    }

    private static TalosClient Client(Stream stream)
    {
        var constructor = typeof(TalosClient).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();
        var client = (TalosClient)constructor.Invoke([new TcpClient(), new TalosWire(stream), "test", TalosMode.View,
            TalosWire.Pack(w => { w.Write((byte)TalosMode.View); w.Write(1); w.Write(false); })]);
        typeof(TalosClient).GetField("_peerCapabilities", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, new TalosCapabilities(1, 1, 64, 64));
        return client;
    }
    private static MethodInfo Method(string name) => typeof(TalosClient).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static void Process(TalosClient client, TalosVideoFrame frame) => Method("ProcessVideo").Invoke(client, [frame, false]);
}
