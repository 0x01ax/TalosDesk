using TalosDesk.Agent;
using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// connect_session 工具的设备组装逻辑:清单里存过的优先(clone 复用密码/私钥/代理),
/// 没存过按参数现组临时设备。全是纯函数,不碰 DeviceStore 单例。
/// </summary>
public class ConnectToolsTests
{
    private static DeviceRecord Saved(string host, HostProtocol protocol, string name = "", string user = "", int port = 0) => new()
    {
        Host = host,
        Protocol = protocol,
        Name = name,
        User = user,
        Port = port,
    };

    [Fact]
    public void SavedHostIsClonedAndKeepsIdentity()
    {
        var original = Saved("192.0.2.10", HostProtocol.Rdp, name: "办公机", user: "admin");
        var list = new[] { original };

        var record = ConnectTools.BuildRecord("192.0.2.10", "rdp", null, null, list, out var error);

        Assert.Null(error);
        Assert.NotNull(record);
        // clone 而不是原件:AskPassword 的「记住」按 Id 判断是否落盘,同 Id 才能复用存过的密码。
        Assert.NotSame(original, record);
        Assert.Equal(original.Id, record!.Id);
        Assert.Equal("办公机", record.Name);
        Assert.Equal("admin", record.User);
        Assert.Equal(3389, record.Port); // 存的是 0,按协议补默认端口
    }

    [Fact]
    public void SavedHostMatchesIgnoringCaseAndProtocol()
    {
        var list = new[]
        {
            Saved("10.0.0.1", HostProtocol.Ssh, name: "ssh那台"),
            Saved("10.0.0.1", HostProtocol.Rdp, name: "rdp那台"),
        };

        // 不写协议时,同 host 取清单里第一条。
        var any = ConnectTools.BuildRecord("10.0.0.1", null, null, null, list, out _);
        Assert.Equal("ssh那台", any!.Name);

        // 写了协议就按协议挑。
        var rdp = ConnectTools.BuildRecord("10.0.0.1", "RDP", null, null, list, out _);
        Assert.Equal("rdp那台", rdp!.Name);
        Assert.Equal(HostProtocol.Rdp, rdp.Protocol);
    }

    [Fact]
    public void UnknownHostBecomesTemporaryRecordWithDefaults()
    {
        var record = ConnectTools.BuildRecord("192.168.9.9", "telnet", null, "bob", Array.Empty<DeviceRecord>(), out var error);

        Assert.Null(error);
        Assert.NotNull(record);
        Assert.Equal("192.168.9.9", record!.Host);
        Assert.Equal(HostProtocol.Telnet, record.Protocol);
        Assert.Equal("bob", record.User);
        Assert.Equal(23, record.Port);
        Assert.Equal("", record.Name); // 名字留空,标题回落到 host
    }

    [Fact]
    public void NoProtocolFallsBackToSsh()
    {
        var record = ConnectTools.BuildRecord("example.com", null, null, null, Array.Empty<DeviceRecord>(), out _);
        Assert.Equal(HostProtocol.Ssh, record!.Protocol);
        Assert.Equal(22, record.Port);
    }

    [Fact]
    public void ExplicitPortAndUserOverrideSavedValues()
    {
        var list = new[] { Saved("db01", HostProtocol.Ssh, user: "old", port: 22) };

        var record = ConnectTools.BuildRecord("db01", "ssh", 2222, "new", list, out _);

        Assert.Equal(2222, record!.Port);
        Assert.Equal("new", record.User);
        Assert.Equal("db01", record.Host);
    }

    [Fact]
    public void UnknownProtocolIsRejected()
    {
        var record = ConnectTools.BuildRecord("h", "http", null, null, Array.Empty<DeviceRecord>(), out var error);
        Assert.Null(record);
        Assert.Contains("http", error);
    }

    [Theory]
    [InlineData("rdp", HostProtocol.Rdp)]
    [InlineData("SSH", HostProtocol.Ssh)]
    [InlineData(" telnet ", HostProtocol.Telnet)]
    [InlineData("vnc", HostProtocol.Vnc)]
    [InlineData("serial", HostProtocol.Serial)]
    public void ParseProtocolRecognizesKnownNames(string name, HostProtocol expected) =>
        Assert.Equal(expected, ConnectTools.ParseProtocol(name));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ftp")]
    public void ParseProtocolRejectsOthers(string? name) =>
        Assert.Null(ConnectTools.ParseProtocol(name));
}
