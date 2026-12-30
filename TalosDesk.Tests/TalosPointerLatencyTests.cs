using System.Collections.Concurrent;
using System.Net;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

[CollectionDefinition("Talos pointer stress", DisableParallelization = true)]
public sealed class TalosPointerStressCollection;

[Collection("Talos pointer stress")]
public sealed class TalosPointerLatencyTests
{
    [Fact]
    public async Task HoverDragAndButtonEdgesRemainOrderedWithoutMoveBacklog()
    {
        var queue = new TalosOutputQueue();
        for (var x = 0; x < 10000; x++) Assert.True(queue.TryPointer(1, x, 10, 0));
        Assert.True(queue.TryPointer(1, 20, 20, 1));
        for (var x = 21; x < 10000; x++) Assert.True(queue.TryPointer(1, x, 20, 1));
        Assert.True(queue.TryWrite(TalosPacket.Key, [7]));
        Assert.True(queue.TryPointer(1, 30, 30, 1));
        Assert.True(queue.TryPointer(1, 40, 40, 0));
        for (var x = 41; x < 10000; x++) Assert.True(queue.TryPointer(1, x, 40, 0));
        queue.Complete();
        var packets = new List<(TalosPacket Type, byte[] Data)>();
        await foreach (var packet in queue.ReadAllAsync(CancellationToken.None)) packets.Add(packet);
        Assert.Equal(8, packets.Count);
        Assert.Equal((1, 0, 10, 0), Pointer(packets[0].Data));
        Assert.Equal((1, 9999, 10, 0), Pointer(packets[1].Data));
        Assert.Equal((1, 20, 20, 1), Pointer(packets[2].Data));
        Assert.Equal((1, 9999, 20, 1), Pointer(packets[3].Data));
        Assert.Equal(TalosPacket.Key, packets[4].Type);
        Assert.Equal((1, 30, 30, 1), Pointer(packets[5].Data));
        Assert.Equal((1, 40, 40, 0), Pointer(packets[6].Data));
        Assert.Equal((1, 9999, 40, 0), Pointer(packets[7].Data));
        Assert.False(queue.TryPointer(1, 1, 1, 0));
    }

    [Fact]
    public async Task PermissionEpochAndQueuePressureCannotOverwriteReliableEdges()
    {
        var queue = new TalosOutputQueue();
        Assert.True(queue.TryPointer(1, 1, 1, 1));
        Assert.True(queue.TryPointer(1, 2, 2, 1));
        Assert.True(queue.TryPointer(2, 3, 3, 1));
        Assert.True(queue.TryPointer(2, 4, 4, 0));
        for (var i = 0; i < 60; i++) Assert.True(queue.TryWrite(TalosPacket.Key, [1]));
        Assert.False(queue.TryPointer(2, 5, 5, 1));
        queue.Complete();
        var packets = new List<(TalosPacket Type, byte[] Data)>();
        await foreach (var packet in queue.ReadAllAsync(CancellationToken.None)) packets.Add(packet);
        Assert.Equal(64, packets.Count);
        Assert.Equal((1, 1, 1, 1), Pointer(packets[0].Data));
        Assert.Equal((1, 2, 2, 1), Pointer(packets[1].Data));
        Assert.Equal((2, 3, 3, 1), Pointer(packets[2].Data));
        Assert.Equal((2, 4, 4, 0), Pointer(packets[3].Data));
    }

    [Fact]
    public async Task RealTlsHighFrequencyDragKeepsPressAndReleaseAndDoesNotDisconnect()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var desktop = new Desktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Frame += _ => firstFrame.TrySetResult();
        client.RequestFullUpdate();
        await firstFrame.Task.WaitAsync(timeout.Token); // 服务端须先建立坐标映射，不能向未知尺寸注入。
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var wire = (TalosWire)typeof(TalosClient).GetField("_wire", flags)!.GetValue(client)!;
        var writeGate = (SemaphoreSlim)typeof(TalosWire).GetField("_write", flags)!.GetValue(wire)!;
        await writeGate.WaitAsync(timeout.Token);
        try
        {
            // 模拟暂时阻塞的真实 TLS 出口；发送暂停时制造积压，验证恢复后的实际注入顺序。
            client.SendPointer(0, 0, 0);
            client.SendPointer(10, 10, 1);
            for (var i = 0; i < 10000; i++) client.SendPointer(11 + i % 40, 20, 1);
            client.SendKey(true, 65); client.SendKey(false, 65);
            client.SendPointer(50, 50, 0);
        }
        finally { writeGate.Release(); }
        while (!desktop.Writes.Contains("pointer:50:50:0")) await Task.Delay(10, timeout.Token);
        var writes = desktop.Writes.ToArray();
        Assert.Equal("pointer:0:0:0", writes[0]);
        Assert.Equal("pointer:10:10:1", writes[1]);
        Assert.Equal("pointer:50:20:1", writes[2]);
        Assert.Equal("key:True:65", writes[3]);
        Assert.Equal("key:False:65", writes[4]);
        Assert.Equal("pointer:50:50:0", writes[5]);
        Assert.Equal(6, writes.Length);
        client.SendWheel(12, 13, 0, 120);
        while (!desktop.Writes.Contains("wheel:120:False")) await Task.Delay(10, timeout.Token);
        var scrolled = desktop.Writes.ToArray();
        Assert.Equal("pointer:12:13:0", scrolled[^2]);
        Assert.Equal("wheel:120:False", scrolled[^1]);
        Assert.True(client.IsAlive, client.CloseReason);
    }

    private static (int, int, int, int) Pointer(byte[] data)
    {
        using var reader = TalosWire.Reader(data);
        return (reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }

    private sealed class Desktop : ITalosDesktop
    {
        internal readonly ConcurrentQueue<string> Writes = new();
        public IReadOnlyList<TalosMonitor> Monitors { get; } = [new("test", "pointer test", 64, 64)];
        public TalosCapture Capture(string id) => new(new byte[64 * 64 * 4], 64, 64);
        public void Key(bool down, int keysym) => Writes.Enqueue($"key:{down}:{keysym}");
        public void Text(string text) { }
        public void Pointer(int x, int y, int buttons) => Writes.Enqueue($"pointer:{x}:{y}:{buttons}");
        public void Wheel(int delta, bool horizontal) => Writes.Enqueue($"wheel:{delta}:{horizontal}");
        public void ReleaseAll() { }
        public void Dispose() { }
    }
}
