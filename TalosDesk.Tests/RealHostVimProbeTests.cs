using System.IO;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 对着真机 SSH 服务端实测 vim 的字节流:启动 → 插入 → ESC → :q! 每一步
/// 服务端回什么、我们的 VtScreen 吃到这些字节后状态对不对。
///
/// 【为什么要有这一组】「vim 卡在编辑界面」这类主诉在本地推不出来:ESC 有没有
/// 送达、?1049 进出有没有生效,只有真服务端的话才算数。探针把每一步的线上字节
/// 转义后落盘(TestResults/vim-probe-transcript.txt),出错时直接看转录定罪。
///
/// 凭据从 devices.json 的 DPAPI 密文解(和主程序同一用户才能解);找不到记录或
/// 连不上就整组空转,不让 CI 红。
/// </summary>
public class RealHostVimProbeTests
{
    private const string ProbeFile = "/tmp/talos-vim-probe.txt";

    private static SshOptions? Options()
    {
        var store = new DeviceStore();
        store.Load();
        var record = store.Devices.FirstOrDefault(d =>
            d.Protocol == HostProtocol.Ssh && !string.IsNullOrEmpty(d.PasswordCipher));
        if (record is null)
            return null;

        var password = DeviceStore.ReadPassword(record);
        if (string.IsNullOrEmpty(password))
            return null;

        return new SshOptions
        {
            Host = record.Host,
            Port = record.Port == 0 ? 22 : record.Port,
            User = record.User,
            Password = password,
            VerifyHostKey = false,
        };
    }

    [Fact]
    public void VimEscAndQuitRoundTripOnRealHost()
    {
        var options = Options();
        if (options is null)
            return;

        using var session = new SshSession(options.ToConnectOptions(), _ => { });

        // 输出按「当前步骤」归段:Step() 切段名并记下合并目标下标。
        var segments = new List<(string Step, byte[] Bytes)>();
        var mergeTarget = -1;
        session.Output += data =>
        {
            lock (segments)
            {
                if (mergeTarget < 0)
                    return;
                var (name, old) = segments[mergeTarget];
                var merged = new byte[old.Length + data.Length];
                old.CopyTo(merged, 0);
                data.CopyTo(merged, old.Length);
                segments[mergeTarget] = (name, merged);
            }
        };

        using var connected = new ManualResetEventSlim();
        session.Connected += () => connected.Set();

        // 连不上就空转:探针是取证用的,公网抖动不该把打包门禁弄红。
        if (!connected.Wait(15000))
            return;

        void Step(string name, string? send, int waitMs)
        {
            lock (segments)
            {
                segments.Add((name, Array.Empty<byte>()));
                mergeTarget = segments.Count - 1;
            }
            if (send is not null)
                session.Write(send);
            Thread.Sleep(waitMs);
        }

        Step("shell", "export PS1=PROBE\\$ \r", 800);
        Step("vim-start", $"vi {ProbeFile}\r", 2500);
        Step("insert", "ihello talos\r", 1200);
        Step("esc", "\x1b", 1200);
        Step("quit", ":q!\r", 1800);
        Step("after", "echo PROBE-DONE\r", 1200);

        // 中途掉线同样空转:取证测试不为公网稳定性背书。
        if (!session.IsAlive)
            return;

        List<(string Step, byte[] Bytes)> snapshot;
        lock (segments) snapshot = segments.ToList();

        // 转录落盘:ESC 用 ␛ 显示,其余不可打印用 \xNN
        var sb = new StringBuilder();
        foreach (var (name, bytes) in snapshot)
        {
            sb.AppendLine($"== {name} ({bytes.Length} bytes)");
            sb.AppendLine(Escape(bytes));
        }
        var dir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "TestResults");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "vim-probe-transcript.txt"), sb.ToString());

        var beforeQuit = string.Concat(snapshot.TakeWhile(s => s.Step != "quit").Select(s => Escape(s.Bytes)));
        var quitAndAfter = string.Concat(snapshot.SkipWhile(s => s.Step != "quit").Select(s => Escape(s.Bytes)));

        // vim 真的进了备用屏(转录里 ESC 显示为 ␛)
        Assert.Contains("␛[?1049h", beforeQuit);
        // ESC 送达了:vim 退出插入模式会重画状态行(该段必须有字节回来)
        var escBytes = snapshot.FirstOrDefault(s => s.Step == "esc").Bytes;
        Assert.True(escBytes.Length > 0, "ESC 之后服务端一个字节都没回:ESC 没送达或 vim 没反应");
        // :q! 之后备用屏退出
        Assert.Contains("␛[?1049l", quitAndAfter);

        // 整段喂给 VtScreen:退场后必须回主屏,且主屏留着 shell 的内容
        var screen = new VtScreen(80, 24);
        foreach (var (_, bytes) in snapshot)
            if (bytes.Length > 0)
                screen.Feed(bytes);

        Assert.False(screen.AltScreen, "喂完 :q! 之后 VtScreen 还停在备用屏 = 退场序列没被认");
        var tail = string.Concat(Enumerable.Range(0, screen.Rows).Select(screen.RowText));
        Assert.Contains("PROBE-DONE", tail);

        session.Write("rm -f " + ProbeFile + "\r");
    }

    [Fact]
    public void ReplyLoopbackDoesNotKillSession()
    {
        // 完全复刻主程序接线:Output→VtScreen.Feed,Feed 里产生的查询应答
        // (Reply)直接写回会话。1.0.80 上线后「ssh 终端键盘全死」的头号嫌疑
        // 就是这条回环:应答从收包线程发出去,若把会话泵死则双向全灭。
        var options = Options();
        if (options is null)
            return;

        using var session = new SshSession(options.ToConnectOptions(), _ => { });
        var screen = new VtScreen(80, 24);
        screen.Reply += seq => session.Write(seq);

        var all = new System.Text.StringBuilder();
        session.Output += data =>
        {
            lock (all)
                all.Append(System.Text.Encoding.UTF8.GetString(data));
            screen.Feed(data);
        };

        using var connected = new ManualResetEventSlim();
        session.Connected += () => connected.Set();
        if (!connected.Wait(15000))
            return;

        session.Write($"vi {ProbeFile}\r");
        Thread.Sleep(2500);
        session.Write("ihello\x1b");
        Thread.Sleep(1000);
        session.Write(":q!\r");
        Thread.Sleep(1500);
        session.Write("echo LOOP-DONE\r");
        Thread.Sleep(1200);

        Assert.True(session.IsAlive, "应答回环把会话泵死了:双向全灭");

        string transcript;
        lock (all) transcript = all.ToString();
        Assert.Contains("LOOP-DONE", transcript);
        Assert.False(screen.AltScreen);

        session.Write("rm -f " + ProbeFile + "\r");
    }

    private static string Escape(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length * 2);
        foreach (var b in bytes)
        {
            sb.Append(b switch
            {
                0x1b => "␛",
                >= 0x20 and < 0x7f => (char)b,
                _ => $"\\x{b:x2}",
            });
        }
        return sb.ToString();
    }
}
