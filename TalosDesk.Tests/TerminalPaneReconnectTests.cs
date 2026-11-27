using System.Text;
using System.Windows;
using System.Windows.Threading;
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
/// 【为什么全部操作都在 TestApp 的调度线程上】
/// 窗格把会话事件经 Dispatcher.InvokeAsync 搬回 UI 线程 ——
/// 没有消息循环的话这些回调永远不执行。TestApp 那条常驻线程跑着
/// Dispatcher.Run,把建窗格/敲键都 Invoke 过去,回调才有人收。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与资源字典,并行会互相覆写主题状态。同集合串行。
[Collection("WPF 共享 Application")]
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

    private static readonly Application App = TestApp.Ensure();

    /// <summary>在常驻 UI 线程上跑一段代码。</summary>
    private static void OnUi(Action action) => App.Dispatcher.Invoke(action);

    /// <summary>
    /// 等窗格排队的 InvokeAsync 回调全部落地。
    /// Background 比回调默认的 Normal 低,排到它时前面的都跑完了。
    /// </summary>
    private static void Flush() => App.Dispatcher.Invoke(() => { }, DispatcherPriority.Background);

    /// <summary>主题资源装进共享 Application —— 窗格的查找条/字体都从那里解析。</summary>
    private static void EnsureTheme()
    {
        if (App.Resources.MergedDictionaries.Any(d =>
                d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true))
            return;

        App.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
        });
    }

    private static TerminalPane MakePane(Func<int, int, ITerminalSession> open, bool local = false)
    {
        EnsureTheme();
        return new TerminalPane("测试会话", "unit", open) { IsLocal = local };
    }

    /// <summary>回车原地重连:旧输出还在,新输出接在后面,旧会话被拆干净。</summary>
    [Fact]
    public void EnterReconnectsInPlaceAndKeepsHistory()
    {
        OnUi(() =>
        {
            var first = new FakeSession();
            var second = new FakeSession();
            var calls = 0;
            var revived = 0;

            var pane = MakePane((_, _) => ++calls == 1 ? first : second);
            pane.Revived += _ => revived++;

            first.Emit("OLD-OUTPUT\r\n");
            Flush();
            Assert.Contains("OLD-OUTPUT", pane.ScreenText(24));

            first.Kill();
            Flush();
            Assert.True(pane.CanReconnect);
            Assert.False(pane.IsAlive);
            // 断开提示要上屏,告诉用户怎么重连。
            Assert.Contains("原地重连", pane.ScreenText(24));

            pane.OnTerminalInput("\r");
            Flush();

            Assert.Equal(2, calls);
            Assert.True(first.Disposed);
            Assert.True(pane.IsAlive);
            Assert.False(pane.CanReconnect);
            Assert.Equal(1, revived);

            second.Emit("NEW-OUTPUT\r\n");
            Flush();

            // ★ 核心断言:历史保留 —— 断开前的记录和新输出在同一块屏幕上。
            var screen = pane.ScreenText(24);
            Assert.Contains("OLD-OUTPUT", screen);
            Assert.Contains("NEW-OUTPUT", screen);

            pane.Dispose();
        });
    }

    /// <summary>断开状态下,回车以外的键一律忽略,不会误触重连。</summary>
    [Fact]
    public void DeadPaneIgnoresNonEnterKeys()
    {
        OnUi(() =>
        {
            var session = new FakeSession();
            var calls = 0;
            var pane = MakePane((_, _) => { calls++; return session; });

            session.Kill();
            Flush();
            Assert.True(pane.CanReconnect);

            pane.OnTerminalInput("a");
            pane.OnTerminalInput("exit\r");
            pane.OnTerminalInput("\x1b[A");
            Flush();

            Assert.Equal(1, calls);
            Assert.True(pane.CanReconnect);
            Assert.Empty(session.Writes);

            pane.Dispose();
        });
    }

    /// <summary>本机 shell 退出是正常收工:不进断开态,回车不重连。</summary>
    [Fact]
    public void LocalShellExitDoesNotEnterReconnect()
    {
        OnUi(() =>
        {
            var session = new FakeSession();
            var calls = 0;
            var pane = MakePane((_, _) => { calls++; return session; }, local: true);

            session.Kill(0);
            Flush();

            Assert.False(pane.CanReconnect);
            Assert.False(pane.Reconnect());
            Assert.DoesNotContain("原地重连", pane.ScreenText(24));

            pane.OnTerminalInput("\r");
            Flush();
            Assert.Equal(1, calls);

            pane.Dispose();
        });
    }

    /// <summary>重连失败回到断开态,回车可以再试 —— 不用关标签。</summary>
    [Fact]
    public void FailedReconnectCanBeRetried()
    {
        OnUi(() =>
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
            Flush();

            Assert.False(pane.Reconnect());
            Flush();
            Assert.True(pane.CanReconnect);
            Assert.Contains("网络不可达", pane.ScreenText(24));
            Assert.Equal(0, revived);

            Assert.True(pane.Reconnect());
            Flush();
            Assert.True(pane.IsAlive);
            Assert.False(pane.CanReconnect);
            Assert.Equal(1, revived);

            pane.Dispose();
        });
    }

    /// <summary>重连后,旧会话的余字节不上屏、迟到的退出不再误报断开。</summary>
    [Fact]
    public void StaleSessionOutputAndExitAreIgnored()
    {
        OnUi(() =>
        {
            var first = new FakeSession();
            var second = new FakeSession();
            var calls = 0;
            var exits = 0;

            var pane = MakePane((_, _) => ++calls == 1 ? first : second);
            pane.Exited += (_, _) => exits++;

            first.Kill();
            Flush();
            Assert.Equal(1, exits);

            Assert.True(pane.Reconnect());
            Flush();

            // 旧会话的读线程可能还没停:余字节和退出事件都可能迟到。
            first.Emit("STALE-BYTES\r\n");
            first.Kill(7);
            Flush();

            Assert.DoesNotContain("STALE-BYTES", pane.ScreenText(24));
            Assert.False(pane.CanReconnect);
            Assert.True(pane.IsAlive);
            Assert.Equal(1, exits);

            pane.Dispose();
        });
    }

    /// <summary>一开始就连不上(比如设备没开机):也进断开态,回车能重试。</summary>
    [Fact]
    public void ConstructionFailureEntersDeadStateAndEnterRetries()
    {
        OnUi(() =>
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
            Flush();

            Assert.Equal(2, calls);
            Assert.True(pane.IsAlive);
            Assert.False(pane.CanReconnect);

            pane.Dispose();
        });
    }

    /// <summary>还活着的会话:键盘照常喂给会话,Reconnect 是空操作。</summary>
    [Fact]
    public void LivePaneInputGoesToSessionAndReconnectIsNoop()
    {
        OnUi(() =>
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
    }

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

        await App.Dispatcher.InvokeAsync(async () =>
        {
            EnsureTheme();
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
        }).Task.Unwrap();
    }

    /// <summary>标签层:断开标「已断开」,原地重连成功后撤掉,PaneRevived 报一次。</summary>
    [Fact]
    public void SessionTabMarksDisconnectedAndRevivedClearsIt()
    {
        OnUi(() =>
        {
            var first = new FakeSession();
            var second = new FakeSession();
            var calls = 0;
            var revived = 0;

            var tab = new SessionTab("测试", () => MakePane((_, _) => ++calls == 1 ? first : second));
            tab.PaneRevived += (_, _) => revived++;

            first.Kill();
            Flush();
            Assert.True(tab.IsDisconnected);
            Assert.NotNull(tab.DisconnectReason);

            tab.ActivePane!.OnTerminalInput("\r");
            Flush();

            Assert.False(tab.IsDisconnected);
            Assert.Null(tab.DisconnectReason);
            Assert.Equal(1, revived);

            tab.Close();
        });
    }
}