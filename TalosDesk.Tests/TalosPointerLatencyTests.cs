using System.Collections.Concurrent;
using System.Diagnostics;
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

    [Fact]
    public async Task OutputQueueMergesConsecutiveDecodeAcksAndPreservesBoundaries()
    {
        var queue = new TalosOutputQueue();
        var now = Stopwatch.GetTimestamp();
        Assert.True(queue.TryAcknowledge(1, 1, 1, now));
        Assert.True(queue.TryAcknowledge(1, 2, 1, now));
        Assert.True(queue.TryAcknowledge(1, 3, 5, now));
        Assert.True(queue.TryPointer(1, 10, 20, 0));
        Assert.True(queue.TryAcknowledge(1, 4, 1, now));
        Assert.True(queue.TryAcknowledge(1, 5, 2, now));
        Assert.True(queue.TryAcknowledge(1, 6, 2, now));
        queue.Complete();
        var packets = new List<(TalosPacket Type, byte[] Data)>();
        await foreach (var packet in queue.ReadAllAsync(CancellationToken.None)) packets.Add(packet);
        Assert.Equal(5, packets.Count);
        Assert.Equal(new TalosAck(1, 2, 1), TalosAck.Parse(packets[0].Data));
        Assert.Equal(new TalosAck(1, 3, 5), TalosAck.Parse(packets[1].Data));
        Assert.Equal(TalosPacket.Pointer, packets[2].Type);
        Assert.Equal((1, 10, 20, 0), Pointer(packets[2].Data));
        Assert.Equal(new TalosAck(1, 4, 1), TalosAck.Parse(packets[3].Data));
        Assert.Equal(new TalosAck(1, 6, 2), TalosAck.Parse(packets[4].Data));
    }

    [Fact]
    public async Task AcknowledgeQueueOverflowReturnsFalseWithoutDisruptingInput()
    {
        var queue = new TalosOutputQueue();
        for (var i = 0; i < 64; i++) Assert.True(queue.TryWrite(TalosPacket.Key, [1]));
        Assert.False(queue.TryAcknowledge(1, 1, 1, 0));
        queue.Complete();
        var count = 0;
        await foreach (var _ in queue.ReadAllAsync(CancellationToken.None)) count++;
        Assert.Equal(64, count);
    }

    [Fact]
    public void InputQueueCoalescesSameStatePointerMovesAndKeepsReliableEdgesFixed()
    {
        var queue = new TalosInputQueue();
        Assert.True(queue.TryKey(1, true, 65, 1));
        Assert.True(queue.TryPointer(1, 0, 0, 0, 2));
        Assert.True(queue.TryPointer(1, 10, 10, 1, 3));
        for (var i = 0; i < 10000; i++) Assert.True(queue.TryPointer(1, 11 + i % 40, 20, 1, 4 + i));
        Assert.True(queue.TryKey(1, false, 65, 5));
        Assert.True(queue.TryPointer(1, 50, 50, 0, 6));
        queue.Complete();
        var items = new List<TalosInputQueue.Item>();
        while (queue.TryRead(CancellationToken.None, out var item) && item is not null) items.Add(item);
        Assert.Equal(6, items.Count);
        Assert.Equal(TalosPacket.Key, items[0].Type); Assert.True(items[0].Down); Assert.Equal(65, items[0].KeySym);
        Assert.Equal((0, 0, 0), (items[1].X, items[1].Y, items[1].Buttons));
        Assert.Equal((10, 10, 1), (items[2].X, items[2].Y, items[2].Buttons));
        Assert.Equal((50, 20, 1), (items[3].X, items[3].Y, items[3].Buttons));
        Assert.Equal(4 + 9999, items[3].EnqueuedAt);
        Assert.Equal(TalosPacket.Key, items[4].Type); Assert.False(items[4].Down);
        Assert.Equal((50, 50, 0), (items[5].X, items[5].Y, items[5].Buttons));
    }

    [Fact]
    public void InputQueueRejectsOverflowInsteadOfGrowing()
    {
        var queue = new TalosInputQueue();
        for (var i = 0; i < 62; i++) Assert.True(queue.TryKey(1, true, 65, i));
        Assert.True(queue.TryPointer(1, 1, 1, 0, 100));
        Assert.True(queue.TryPointer(1, 2, 2, 0, 101));
        Assert.False(queue.TryKey(1, false, 65, 102));
        Assert.True(queue.TryPointer(1, 3, 3, 0, 103)); // 合并进队尾指针，不占容量。
        queue.Complete();
        var items = new List<TalosInputQueue.Item>();
        while (queue.TryRead(CancellationToken.None, out var item) && item is not null) items.Add(item);
        Assert.Equal(64, items.Count);
        Assert.Equal((3, 3, 0), (items[^1].X, items[^1].Y, items[^1].Buttons));
        Assert.Equal(103, items[^1].EnqueuedAt);
    }

    [Fact]
    public async Task ClientReportsUplinkAndPresentationWaitDiagnostics()
    {
        using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var desktop = new Desktop();
        await using var server = new TalosServer(host, desktop, "test", 0, IPAddress.Loopback);
        using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.Control,
            identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), timeout.Token);
        var firstFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Frame += _ =>
        {
            client.FrameSubmitted(client.StreamGeneration, client.FrameSequence, Stopwatch.GetTimestamp());
            firstFrame.TrySetResult();
        };
        client.RequestFullUpdate();
        await firstFrame.Task.WaitAsync(timeout.Token);
        client.SendKey(true, 65); client.SendKey(false, 65);
        while (!desktop.Writes.Contains("key:False:65")) await Task.Delay(10, timeout.Token);
        await WaitStage(() => client.Performance, "ack-send");
        await WaitStage(() => client.Performance, "presentation-wait");
        await WaitStage(() => client.Performance, "input-send");
        await WaitStage(() => server.Performance, "input-queue");
        await WaitStage(() => server.Performance, "input-inject");
        Assert.True(client.IsAlive, client.CloseReason);
    }

    private static async Task WaitStage(Func<TalosPerformance> performance, string stage)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!performance().Stages.ContainsKey(stage)) await Task.Delay(10, timeout.Token);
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
