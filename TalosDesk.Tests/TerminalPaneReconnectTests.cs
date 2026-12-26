using System.Text;
using System.Threading;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端窗格的「断开原地重连」。
///
/// 【★ 这组测试钉的是三件事】
/// 1. SSH/Telnet/串口断开后,回车(或快捷键)能在**同一块屏幕**上重连 ——
///    不用关标签重开;
/// 2. 断开前的输出、操作记录留在屏幕上,新会话的输出接在旧记录下面;
/// 3. 重连后旧会话的余字节/迟到退出不再上屏、不再误报断开。
///
/// 【为什么全部操作都在 Avalonia 的 UI 线程上】
/// 窗格把会话事件经 <c>Dispatcher.UIThread.Post</c> 搬回 UI 线程 ——
/// 没有消息泵的话这些回调永远不执行;每步后用 <see cref="Pump"/> 把队列跑干净。
/// </summary>
public class TerminalPaneReconnectTests
{
    /// <summary>可控的假会话:想让它吐字就吐字,想让它断就断。</summary>
    private sealed class FakeSession : ITerminalSession
    {
        public event Action<byte[]>? Output;
        public event Action<int>? Exited;

        public int ProcessId => 0;
        public bool IsAlive { get; private set; } = true;
        public bool Disposed { get; private set; }
        public List<string> Writes { get; } = new();

        public void Emit(string text) => Output?.Invoke(Encoding.UTF8.GetBytes(text));

        public void Kill(int code = -1)
        {
            IsAlive = false;
            Exited?.Invoke(code);
        }

        public void Write(string text) => Writes.Add(text);
        public void Write(byte[] data) => Writes.Add(Encoding.UTF8.GetString(data));
        public void Resize(int cols, int rows) { }

        public void Dispose()
        {
            Disposed = true;
            IsAlive = false;
        }
    }

    /// <summary>把窗格排队的 Post 回调全部落地。</summary>
    private static void Pump()
    {
        for (var i = 0; i < 3; i++)
            Dispatcher.UIThread.RunJobs(null);
    }

    private static TerminalPane MakePane(Func<int, int, ITerminalSession> open, bool local = false) =>
        new("测试会话", "unit", open) { IsLocal = local };

    /// <summary>回车原地重连:旧输出还在,新输出接在后面,旧会话被拆干净。</summary>
    [Fact]
    public void EnterReconnectsInPlaceAndKeepsHistory() => AvaloniaUi.Run(() =>
    {
        var first = new FakeSession();
        var second = new FakeSession();
        var calls = 0;
        var revived = 0;

        var pane = MakePane((_, _) => ++calls == 1 ? first : second);
        pane.Revived += _ => revived++;

        first.Emit("OLD-OUTPUT\r\n");
        Pump();
        Assert.Contains("OLD-OUTPUT", pane.ScreenText(24));

        first.Kill();
        Pump();
        Assert.True(pane.CanReconnect);
        Assert.False(pane.IsAlive);
        // 断开提示要上屏,告诉用户怎么重连。
        Assert.Contains("原地重连", pane.ScreenText(24));

        pane.OnTerminalInput("\r");
        Pump();

        Assert.Equal(2, calls);
        Assert.True(first.Disposed);
        Assert.True(pane.IsAlive);
        Assert.False(pane.CanReconnect);
        Assert.Equal(1, revived);

        second.Emit("NEW-OUTPUT\r\n");
        Pump();

        // ★ 核心断言:历史保留 —— 断开前的记录和新输出在同一块屏幕上。
        var screen = pane.ScreenText(24);
        Assert.Contains("OLD-OUTPUT", screen);
        Assert.Contains("NEW-OUTPUT", screen);

        pane.Dispose();
    });

    /// <summary>断开状态下,回车以外的键一律忽略,不会误触重连。</summary>
    [Fact]
    public void DeadPaneIgnoresNonEnterKeys() => AvaloniaUi.Run(() =>
    {
        var session = new FakeSession();
        var calls = 0;
        var pane = MakePane((_, _) => { calls++; return session; });

        session.Kill();
        Pump();
        Assert.True(pane.CanReconnect);

        pane.OnTerminalInput("a");
        pane.OnTerminalInput("exit\r");
        pane.OnTerminalInput("\x1b[A");
        Pump();

        Assert.Equal(1, calls);
        Assert.True(pane.CanReconnect);
        Assert.Empty(session.Writes);

        pane.Dispose();
    });

    /// <summary>本机 shell 退出是正常收工:不进断开态,回车不重连。</summary>
    [Fact]
    public void LocalShellExitDoesNotEnterReconnect() => AvaloniaUi.Run(() =>
    {
        var session = new FakeSession();
        var calls = 0;
        var pane = MakePane((_, _) => { calls++; return session; }, local: true);

        session.Kill(0);
        Pump();

        Assert.False(pane.CanReconnect);
        Assert.False(pane.Reconnect());
        Assert.DoesNotContain("原地重连", pane.ScreenText(24));

        pane.OnTerminalInput("\r");
        Pump();
        Assert.Equal(1, calls);

        pane.Dispose();
    });

    /// <summary>重连失败回到断开态,回车可以再试 —— 不用关标签。</summary>
    [Fact]
    public void FailedReconnectCanBeRetried() => AvaloniaUi.Run(() =>
    {
        var first = new FakeSession();
        var third = new FakeSession();
        var calls = 0;
        var revived = 0;

        var pane = MakePane((_, _) =>
        {
            calls++;
            return calls switch
            {
                1 => first,
                2 => throw new InvalidOperationException("网络不可达"),
                _ => third,
            };
        });
        pane.Revived += _ => revived++;

        first.Kill();
        Pump();

        Assert.False(pane.Reconnect());
        Pump();
        Assert.True(pane.CanReconnect);
        Assert.Contains("网络不可达", pane.ScreenText(24));
        Assert.Equal(0, revived);

        Assert.True(pane.Reconnect());
        Pump();
        Assert.True(pane.IsAlive);
        Assert.False(pane.CanReconnect);
        Assert.Equal(1, revived);

        pane.Dispose();
    });

    /// <summary>重连后,旧会话的余字节不上屏、迟到的退出不再误报断开。</summary>
    [Fact]
    public void StaleSessionOutputAndExitAreIgnored() => AvaloniaUi.Run(() =>
    {
        var first = new FakeSession();
        var second = new FakeSession();
        var calls = 0;
        var exits = 0;

        var pane = MakePane((_, _) => ++calls == 1 ? first : second);
        pane.Exited += (_, _) => exits++;

        first.Kill();
        Pump();
        Assert.Equal(1, exits);

        Assert.True(pane.Reconnect());
        Pump();

        // 旧会话的读线程可能还没停:余字节和退出事件都可能迟到。
        first.Emit("STALE-BYTES\r\n");
        first.Kill(7);
        Pump();

        Assert.DoesNotContain("STALE-BYTES", pane.ScreenText(24));
        Assert.False(pane.CanReconnect);
        Assert.True(pane.IsAlive);
        Assert.Equal(1, exits);

        pane.Dispose();
    });

    /// <summary>一开始就连不上(比如设备没开机):也进断开态,回车能重试。</summary>
    [Fact]
    public void ConstructionFailureEntersDeadStateAndEnterRetries() => AvaloniaUi.Run(() =>
    {
        var session = new FakeSession();
        var calls = 0;

        var pane = MakePane((_, _) =>
        {
            calls++;
            if (calls == 1)
                throw new InvalidOperationException("连接超时");
            return session;
        });

        Assert.True(pane.CanReconnect);
        Assert.Contains("连接超时", pane.ScreenText(24));

        pane.OnTerminalInput("\r");
        Pump();

        Assert.Equal(2, calls);
        Assert.True(pane.IsAlive);
        Assert.False(pane.CanReconnect);

        pane.Dispose();
    });

    /// <summary>还活着的会话:键盘照常喂给会话,Reconnect 是空操作。</summary>
    [Fact]
    public void LivePaneInputGoesToSessionAndReconnectIsNoop() => AvaloniaUi.Run(() =>
    {
        var session = new FakeSession();
        var calls = 0;
        var pane = MakePane((_, _) => { calls++; return session; });

        pane.OnTerminalInput("show run\r");
        Assert.Equal(new[] { "show run\r" }, session.Writes);

        Assert.False(pane.CanReconnect);
        Assert.False(pane.Reconnect());
        Assert.Equal(1, calls);

        pane.Dispose();
    });

    /// <summary>连续重连只保留最新尝试;旧尝试返回 false,不能撤掉或作废新连接。</summary>
    [ParamikoFact]
    public async Task SessionFilePaneKeepsOnlyTheNewestConnectionAttempt()
    {
        using var stub = StubSftp.Start();
        var options = new SshOptions
        {
            Host = "127.0.0.1",
            Port = stub.Port,
            User = "root",
            Password = StubSftp.Password,
            KnownFingerprint = TestHostKey.Fingerprint,
        };

        var task = AvaloniaUi.Run(async () =>
        {
            var pane = new SessionFilePane();
            try
            {
                var stale = pane.ConnectAsync(options);
                var current = pane.ConnectAsync(options);

                Assert.False(await stale.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(pane.HasActiveConnection);
                Assert.True(await current.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(pane.HasActiveConnection);

                pane.Dispose();
                Assert.False(pane.HasActiveConnection);
                Assert.False(await pane.ConnectAsync(options));
            }
            finally
            {
                pane.Dispose();
            }
        });

        AvaloniaUi.WaitUntil(() => task.IsCompleted, timeoutMs: 20000);
        await task.WaitAsync(TimeSpan.FromSeconds(1));
    }

    /// <summary>标签层:断开标「已断开」,原地重连成功后撤掉,PaneRevived 报一次。</summary>
    [Fact]
    public void SessionTabMarksDisconnectedAndRevivedClearsIt() => AvaloniaUi.Run(() =>
    {
        var first = new FakeSession();
        var second = new FakeSession();
        var calls = 0;
        var revived = 0;

        var tab = new SessionTab("测试", () => MakePane((_, _) => ++calls == 1 ? first : second));
        tab.PaneRevived += (_, _) => revived++;

        first.Kill();
        Pump();
        Assert.True(tab.IsDisconnected);
        Assert.NotNull(tab.DisconnectReason);

        tab.ActivePane!.OnTerminalInput("\r");
        Pump();

        Assert.False(tab.IsDisconnected);
        Assert.Null(tab.DisconnectReason);
        Assert.Equal(1, revived);

        tab.Close();
    });
}
