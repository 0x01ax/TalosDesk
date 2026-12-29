using System.Reflection;
using Avalonia.Controls;
#if TALOS_WINDOWS
using TalosDesk.PlatformSupport;
#endif
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 断开后 TalosLink 非提权恢复控制台会话、以及连接状态真实上报的回归测试。
/// 覆盖「状态栏假报已断开」与「非提权 tscon 拒绝访问导致永远 0 帧」两个根因。
/// 会话切回助手位于 Platform.Windows（Linux 不引用），相关用例仅在 TALOS_WINDOWS 下编译。
/// </summary>
public class TalosSessionReattachTests
{
#if TALOS_WINDOWS
    [Fact]
    public void SelectDisconnectedSessions_OnlyMatchesOwnDisconnectedNonZeroSessions()
    {
        var sessions = new (int SessionId, int State, string? UserName)[]
        {
            (0, 4, null),                 // 服务会话，绝不碰
            (1, 0, "Administrator"),      // 活跃控制台，不能打断
            (2, 4, "OtherUser"),          // 其他用户的断开会话，不碰
            (3, 4, "Administrator"),      // 目标：当前用户的断开 RDP 会话
            (4, 1, "Administrator"),      // 非断开状态（WTSDisconnected=4 以外）不碰
            (5, 4, null),                 // 无用户名的系统会话不碰
            (6, 4, "administrator"),      // 用户名大小写不敏感
        };

        var picked = TalosSessionReattach.SelectDisconnectedSessions(sessions, "Administrator");
        Assert.Equal([3, 6], picked);
    }

    [Fact]
    public void EnumerateSessions_DecodesUserNameWithCorrectCharSet()
    {
        var sessions = TalosSessionReattach.EnumerateSessions();
        Assert.NotEmpty(sessions);
        var currentId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var mine = sessions.FirstOrDefault(s => s.SessionId == currentId);
        Assert.Equal(currentId, mine.SessionId);
        if (!string.IsNullOrEmpty(mine.UserName) && Environment.UserName.All(c => c < 128))
        {
            // 若错绑 ANSI 版再用 UTF-16 读，英文用户名会变成 CJK 乱码
            Assert.DoesNotContain(mine.UserName, ch => ch >= '\u4e00' && ch <= '\u9fff');
        }
    }

    [Theory]
    [InlineData("26004NK1\\Administrator", "", "Administrator")]
    [InlineData("26004NK1\\Administrator", "WrongName", "Administrator")]
    [InlineData(null, "Administrator", "Administrator")]
    [InlineData("", "", "")]
    public void ResolveAccountName_PrefersIdentityOverEnvironmentVariable(string? identityName, string? envName, string expected)
    {
        Assert.Equal(expected, TalosSessionReattach.ResolveAccountName(identityName, envName));
    }

    [Fact]
    public void BuildTaskXml_IsS4UHighestTaskRunningOwnExeWithoutTriggers()
    {
        var xml = TalosSessionReattach.BuildTaskXml(@"C:\Apps\A&B\TalosDesk.Avalonia.exe", "S-1-5-21-100-200-300-500");
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.NotNull(doc.Root!.Element(ns + "Triggers"));
        Assert.Empty(doc.Root.Element(ns + "Triggers")!.Elements());
        var principal = doc.Root.Element(ns + "Principals")!.Element(ns + "Principal")!;
        Assert.Equal("S-1-5-21-100-200-300-500", principal.Element(ns + "UserId")!.Value);
        Assert.Equal("S4U", principal.Element(ns + "LogonType")!.Value);
        Assert.Equal("HighestAvailable", principal.Element(ns + "RunLevel")!.Value);

        var settings = doc.Root.Element(ns + "Settings")!;
        Assert.Equal("false", settings.Element(ns + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(ns + "StopIfGoingOnBatteries")!.Value);

        var exec = doc.Root.Element(ns + "Actions")!.Element(ns + "Exec")!;
        Assert.Equal(@"C:\Apps\A&B\TalosDesk.Avalonia.exe", exec.Element(ns + "Command")!.Value);
        Assert.Equal("--talos-reattach", exec.Element(ns + "Arguments")!.Value);
    }
#endif

    [Fact]
    public void AttachSession_NotifiesStatusAndStopsShowingStaleConnectingOrDisconnectedState()
    {
        AvaloniaUi.Run(() =>
        {
            var session = new AliveSession();
            using var pane = new RemotePane("TalosLink", "192.168.176.59:36971", (_, _) => session) { Protocol = "taloslink" };
            var statusEvents = 0;
            pane.StatusChanged += _ => statusEvents++;

            var attach = typeof(RemotePane).GetMethod("AttachSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
            attach.Invoke(pane, [session, null, 0]);

            Assert.True(pane.IsAlive);
            Assert.Equal(1, statusEvents);
            var statusBox = (TextBox)typeof(RemotePane).GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pane)!;
            Assert.Equal(Loc.T("已连接，等待远端画面…"), statusBox.Text);
        });
    }

    private sealed class AliveSession : IRemoteSession
    {
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public bool IsAlive => true;
        public int Width => 1024;
        public int Height => 768;
        public void Dispose() { }
        public void RequestFullUpdate() { }
        public void Resize(int width, int height) { }
        public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { }
        public void SendWheel(int x, int y, int buttons, int delta) { }
    }
}
