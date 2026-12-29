using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using TalosDesk.Rdp;
using Xunit.Abstractions;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// <see cref="RdpDiagnostics"/> 的默认值就是产品行为 ——
/// 这些开关直接改发出去的字节(能力集摆法、CS_NET 通道声明位、FastPath 长度字段),
/// 谁把某个默认值从 false 改成 true,探针阶段的实验就会跟着上生产。
///
/// 这里只读不写:测试进程里改静态开关会污染同批跑的其它用例。
/// </summary>
public class RdpDiagnosticsTests(ITestOutputHelper output)
{
    private static long Milliseconds(double value) => (long)Math.Ceiling(value * Stopwatch.Frequency / 1000);

    [Fact]
    public void RenderPerformanceQuantilesUseBoundedBucketEstimates()
    {
        var performance = new RenderPerformance("测试", enabled: true, startedAtTicks: 0);
        for (var i = 1; i <= 100; i++)
            performance.Record(RenderStage.GfxProcess, Milliseconds(i), 4);
        var sample = performance.Snapshot(RenderStage.GfxProcess);
        Assert.Equal(100, sample.Count);
        Assert.Equal(Milliseconds(5050), sample.TotalTicks);
        Assert.Equal(Milliseconds(100), sample.MaxTicks);
        Assert.Equal(84, sample.SlowCount);
        Assert.Equal(400, sample.Bytes);
        Assert.InRange(sample.P50Ticks, Milliseconds(50), Milliseconds(56.3));
        Assert.InRange(sample.P90Ticks, Milliseconds(90), Milliseconds(100));
        Assert.InRange(sample.P99Ticks, Milliseconds(99), Milliseconds(100));
    }

    [Fact]
    public void RenderPerformanceZeroAndVeryLongSamplesRetainRealPeak()
    {
        var performance = new RenderPerformance("测试", enabled: true);
        performance.Record(RenderStage.BackCopy, -10, -20);
        Assert.Equal(new RenderTimingSnapshot(1, 0, 0, 0, 0, 0, 0, 0), performance.Snapshot(RenderStage.BackCopy));
        var veryLong = Stopwatch.Frequency * 10_000;
        performance.Record(RenderStage.BackCopy, veryLong, 9);
        var sample = performance.Snapshot(RenderStage.BackCopy);
        Assert.Equal(veryLong, sample.MaxTicks);
        Assert.Equal(veryLong, sample.P99Ticks);
        Assert.Equal(9, sample.Bytes);
    }

    [Fact]
    public void RenderPerformanceReportsOnlyActiveWindowsAndDrainsTheTail()
    {
        var performance = new RenderPerformance("测试", enabled: true, startedAtTicks: 0);
        var interval = RenderPerformance.ReportIntervalTicks;
        Assert.Null(performance.TryReport(interval));
        performance.Record(RenderStage.BackCopy, Milliseconds(2), 64);
        Assert.Null(performance.TryReport(interval * 2 - 1));
        var report = performance.TryReport(interval * 2);
        Assert.Contains("p50/p90/p99≈", report);
        Assert.Contains("复制B=64", report);
        Assert.Contains("CPU位图提交", report);
        Assert.Equal(0, performance.Snapshot(RenderStage.BackCopy).Count);
        Assert.Null(performance.TryReport(interval * 2, force: true));
        performance.Record(RenderStage.GfxUnwrap, Milliseconds(1), 32);
        Assert.Contains("入站B=32", performance.TryReport(interval * 2 + 1, force: true));
        Assert.Null(performance.TryReport(interval * 3 + 1));
    }

    [Fact]
    public void RenderPerformanceIsDisabledWithoutSamplesOrReports()
    {
        var performance = new RenderPerformance("测试", enabled: false, startedAtTicks: 0);
        Assert.Equal(0, performance.Start());
        performance.Record(RenderStage.BackCopy, Milliseconds(99), 32);
        performance.Finish(RenderStage.BackCopy, 0, 32);
        Assert.Equal(default, performance.Snapshot(RenderStage.BackCopy));
        Assert.Null(performance.TryReport(long.MaxValue, force: true));
    }

    [Fact]
    public void RenderPerformanceConcurrentSamplesAndInstancesStayIndependent()
    {
        var performance = new RenderPerformance("测试", enabled: true);
        var other = new RenderPerformance("测试", enabled: true);
        Parallel.For(0, 4000, _ => performance.Record(RenderStage.BackCopy, 10, 4));
        var sample = performance.Snapshot(RenderStage.BackCopy);
        Assert.Equal(4000, sample.Count);
        Assert.Equal(40000, sample.TotalTicks);
        Assert.Equal(16000, sample.Bytes);
        Assert.Equal(0, other.Snapshot(RenderStage.BackCopy).Count);
        Assert.NotEqual(performance.Id, other.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RenderPerformanceHotPathDoesNotAllocate(bool enabled)
    {
        var performance = new RenderPerformance("测试", enabled, Stopwatch.GetTimestamp());
        // 预热跨过 Tier-1 编译阈值,避免分层编译切换落进测量窗口。
        for (var i = 0; i < 40_000; i++)
            performance.Finish(RenderStage.BackCopy, performance.Start(), 4);

        // 当前线程分配计数单调递增:并行测试触发的 GC 会把运行时内部字节(偶发如 6544B)叠加进来,
        // 但不会把真实分配抹成 0。因此精确测到 0 即证明热路径零分配,未测到 0 时重采样取最小值滤噪。
        var minAllocated = long.MaxValue;
        var bestMs = 0.0;
        var attempts = 0;
        for (var attempt = 1; attempt <= 20; attempt++)
        {
            attempts = attempt;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < 100_000; i++)
                performance.Finish(RenderStage.BackCopy, performance.Start(), 4);
            var elapsed = Stopwatch.GetTimestamp() - started;
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated < minAllocated)
            {
                minAllocated = allocated;
                bestMs = elapsed * 1000.0 / Stopwatch.Frequency;
            }
            if (minAllocated == 0)
                break;
        }
        output.WriteLine($"统计开关={enabled}: 100000 次取时/记录 {bestMs:F2}ms, 最小分配 {minAllocated}B (尝试 {attempts} 次)");
        Assert.Equal(0, minAllocated);
    }

    [Fact]
    public void RenderPerformanceClientWiringAndTailReportingNeedNoConnection()
    {
        // 不运行建连构造器,只装配被测的图形/日志字段,不触碰任何网络或会话线程。
        var client = (RdpClient)RuntimeHelpers.GetUninitializedObject(typeof(RdpClient));
        var performance = new RenderPerformance("客户端测试", enabled: true, startedAtTicks: Stopwatch.GetTimestamp());
        var logs = new List<string>();
        void Set(string name, object value) => typeof(RdpClient)
            .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, value);
        void Call(string name, byte[] bytes) => typeof(RdpClient)
            .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(client, [bytes]);
        Set("<Performance>k__BackingField", performance);
        Set("_log", (Action<string>)logs.Add);
        Set("_sendLock", new object());
        Set("_frame", new RdpFramebuffer(64, 64));
        Set("_gfxWire", new RdpGfxWire());
        Set("_decodeWindowTicks", Stopwatch.GetTimestamp());
        var command = new RdpWriter().UInt16(RdpGfxWire.CmdCreateSurface).UInt16(0).UInt32(15)
            .UInt16(0).UInt16(64).UInt16(64).Byte(0x21).ToArray();
        byte[] message = [0xE0, 0, .. command]; // 单段未压缩信封。
        Call("ProcessGfx", message); // 未映射、无成帧,不会发 ACK 或回调 UI。
        Assert.Equal(message.Length, performance.Snapshot(RenderStage.GfxUnwrap).Bytes);
        Assert.Equal(command.Length, performance.Snapshot(RenderStage.GfxProcess).Bytes);
        Assert.Equal(1, performance.Snapshot(RenderStage.OtherCommands).Count);
        Call("ApplyBitmap", [1, 0, 0, 0]); // 合法的零矩形批次,验证既有计时接线。
        Assert.Equal(4, performance.Snapshot(RenderStage.BitmapDecode).Bytes);
        client.ReportPerformance();
        Assert.Empty(logs); // 未到窗口不能逐报文落日志。
        client.ReportPerformance(force: true);
        Assert.Single(logs);
        Assert.Contains("GFX拆包", logs[0]);
        Assert.Contains("位图解码", logs[0]);
        client.ReportPerformance(force: true);
        Assert.Single(logs);
    }

    [Theory]
    [InlineData(RdpGfxWire.CodecAvc420, 14)]
    [InlineData(RdpGfxWire.CodecAvc444, 15)]
    [InlineData(RdpGfxWire.CodecAvc444v2, 16)]
    public void RenderPerformanceRecordsTheReceivedCodec(ushort codec, int stage)
    {
        var performance = new RenderPerformance("编码测试", enabled: true);
        var renderer = new RdpGfxRenderer(new byte[16 * 16 * 4], 16, 16) { Performance = performance };
        // 未建 surface 会直接返回,无需开后端;仍必须按线上 codecId 分类记账。
        var command = new RdpWriter().UInt16(RdpGfxWire.CmdWireToSurface1).UInt16(0).UInt32(26)
            .UInt16(0).UInt16(codec).Byte(0x21).UInt16(0).UInt16(0).UInt16(16).UInt16(16)
            .UInt32(1).Byte(0).ToArray();
        renderer.Process(command, out _, out _);
        Assert.Equal(1, performance.Snapshot(RenderStage.AvcCommands).Count);
        var specific = performance.Snapshot((RenderStage)stage);
        Assert.Equal(1, specific.Count);
        Assert.Equal(performance.Snapshot(RenderStage.AvcCommands).TotalTicks, specific.TotalTicks);
        Assert.Equal(command.Length - 8, specific.Bytes);
        Assert.Contains(codec == RdpGfxWire.CodecAvc420 ? "AVC420[" : codec == RdpGfxWire.CodecAvc444 ? "AVC444[" : "AVC444v2[",
            performance.TryReport(Stopwatch.GetTimestamp(), force: true));
    }

    [Fact]
    public void ProbeSwitchesAreOffByDefault()
    {
        Assert.False(RdpDiagnostics.CliprdrLateCaps);
        Assert.False(RdpDiagnostics.CliprdrSendWildCapsResponse);
        Assert.False(RdpDiagnostics.CliprdrMirrorServerCaps);
        Assert.False(RdpDiagnostics.CliprdrDropPersistent);
        Assert.False(RdpDiagnostics.CliprdrDropEncrypt);
        Assert.False(RdpDiagnostics.CliprdrDropShowProtocol);
        Assert.False(RdpDiagnostics.CliprdrRdpdrOptions);
        Assert.False(RdpDiagnostics.GfxProbe);
        Assert.False(RdpDiagnostics.GfxNoAvc);
    }

    [Fact]
    public void DropEffectStaysOnByDefault()
    {
        // 这一条不是探针遗留,而是既定摆法:报「首选放置效果」里的 COPY,
        // 远端资源管理器才能区分这次粘贴是复制还是移动。
        Assert.True(RdpDiagnostics.ClipOfferDropEffect);
    }

    [Theory]
    [InlineData("375", (ushort)0x0375)]
    [InlineData("0357", (ushort)0x0357)]
    [InlineData("FFFF", (ushort)0xFFFF)]
    [InlineData("0000", (ushort)0)]
    public void InputFlagsOverrideParsesHex(string raw, ushort expected) =>
        Assert.Equal(expected, RdpDiagnostics.ParseInputFlags(raw));

    [Theory]
    [InlineData("")]
    [InlineData("0x0375")]  // HexNumber 不认 0x 前缀
    [InlineData("10000")]   // 超出 ushort
    [InlineData("zz")]
    public void InputFlagsOverrideRejectsGarbage(string? raw) =>
        Assert.Null(RdpDiagnostics.ParseInputFlags(raw));

    [Fact]
    public void InputFlagsOverrideIsNullWhenNotSet() =>
        Assert.Null(RdpDiagnostics.ParseInputFlags(null));

    [Theory]
    [InlineData("excl", true)]
    [InlineData("EXCL", true)]
    [InlineData("Excl", true)]
    [InlineData("incl", false)]
    [InlineData("", false)]
    public void FastPathLengthOnlyHonoursExcl(string? raw, bool expected) =>
        Assert.Equal(expected, RdpDiagnostics.ParseFastPathLength(raw));

    [Fact]
    public void FastPathLengthIsInclusiveWhenNotSet() =>
        Assert.False(RdpDiagnostics.ParseFastPathLength(null));

    [Fact]
    public void LiveSwitchesAreDerivedFromTheEnvironment()
    {
        // 环境变量口径只解析一次并存成静态值,这里确认它确实是环境变量的派生结果 ——
        // 探针设了 TALOS_INPUT_FLAGS / TALOS_FP_LEN 时也能对上。
        Assert.Equal(
            RdpDiagnostics.ParseInputFlags(Environment.GetEnvironmentVariable("TALOS_INPUT_FLAGS")),
            RdpDiagnostics.InputFlagsOverride);
        Assert.Equal(
            RdpDiagnostics.ParseFastPathLength(Environment.GetEnvironmentVariable("TALOS_FP_LEN")),
            RdpDiagnostics.FastPathLengthExcludesHeader);
        Assert.Equal(
            RdpDiagnostics.ParseInputFlags(Environment.GetEnvironmentVariable("TALOS_CS_EARLY_FLAGS")),
            RdpDiagnostics.EarlyCapabilityFlagsOverride);
        Assert.Equal(
            RdpDiagnostics.ParseSwitch(Environment.GetEnvironmentVariable("TALOS_GFX_NO_AVC")),
            RdpDiagnostics.GfxNoAvc);
        var renderPerf = Environment.GetEnvironmentVariable("TALOS_RENDER_PERF");
        Assert.Equal(renderPerf is null || RdpDiagnostics.ParseSwitch(renderPerf), RdpDiagnostics.RenderPerformanceEnabled);
    }
}
