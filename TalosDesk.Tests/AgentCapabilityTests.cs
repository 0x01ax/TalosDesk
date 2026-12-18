using System.Text.Json;
using TalosDesk.Agent;
using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 全能力工具层的纯函数与审批口径:主机清单解析/摘要、转发规则组装、
/// 新工具在三档审批下的放行与拦截。UI/网络部分不在这钉,钉的是判定逻辑。
/// </summary>
public class AgentCapabilityTests
{
    private static DeviceRecord Device(string id, string name, string host, HostProtocol proto = HostProtocol.Ssh) =>
        new() { Id = id, Name = name, Host = host, Protocol = proto };

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement;

    // ---- 主机清单解析 ----

    [Fact]
    public void HostResolvePrefersIdThenNameThenHost()
    {
        var devices = new[]
        {
            Device("a1", "web", "10.0.0.1"),
            Device("b2", "db", "10.0.0.2", HostProtocol.Rdp),
        };

        Assert.Equal("a1", HostTools.Resolve(devices, "a1", out _)!.Id);
        Assert.Equal("b2", HostTools.Resolve(devices, "db", out _)!.Id);
        Assert.Equal("a1", HostTools.Resolve(devices, "10.0.0.1", out _)!.Id);
        // 大小写不敏感,与左树搜索同口径。
        Assert.Equal("b2", HostTools.Resolve(devices, "DB", out _)!.Id);
    }

    [Fact]
    public void HostResolveRefusesAmbiguousHost()
    {
        // 同地址存了两种协议:不猜,回错误让模型用 id 再指一次。
        var devices = new[]
        {
            Device("a1", "box-ssh", "10.0.0.9"),
            Device("a2", "box-rdp", "10.0.0.9", HostProtocol.Rdp),
        };

        Assert.Null(HostTools.Resolve(devices, "10.0.0.9", out var error));
        Assert.Contains("a1", error!);
        Assert.Contains("a2", error!);
        // 名字唯一时照样能指中。
        Assert.Equal("a2", HostTools.Resolve(devices, "box-rdp", out _)!.Id);
    }

    [Fact]
    public void HostResolveReportsMissingAndEmpty()
    {
        var devices = new[] { Device("a1", "web", "10.0.0.1") };

        Assert.Null(HostTools.Resolve(devices, "不存在的", out var missing));
        Assert.Contains("list_hosts", missing!);
        Assert.Null(HostTools.Resolve(devices, "  ", out var empty));
        Assert.NotNull(empty);
    }

    [Fact]
    public void HostDescribeShowsCredentialPresenceNotSecret()
    {
        var saved = Device("a1", "web", "10.0.0.1");
        saved.PasswordCipher = "密文不该出现在摘要里";
        var line = HostTools.Describe(saved);

        Assert.Contains("已存密码", line);
        Assert.DoesNotContain("密文", line);
        Assert.Contains("SSH", line);
        Assert.Contains("10.0.0.1", line);

        Assert.Contains("未存密码", HostTools.Describe(Device("b2", "", "10.0.0.2")));
    }

    // ---- 转发规则组装 ----

    [Fact]
    public void ForwardBuildRuleDefaultsAndDirections()
    {
        var rule = ForwardTools.BuildRule(Args("""{"target_port":8080}"""), "dev1", out var error);
        Assert.Null(error);
        Assert.Equal(ForwardDirection.Local, rule!.Direction);
        Assert.Equal("127.0.0.1", rule.BindHost);
        Assert.Equal("127.0.0.1", rule.TargetHost);
        Assert.Equal(8080, rule.TargetPort);
        Assert.Equal(0, rule.ListenPort);
        Assert.Equal("dev1", rule.DeviceId);

        var remote = ForwardTools.BuildRule(
            Args("""{"target_port":22,"direction":"remote","listen_port":2222,"bind_host":"0.0.0.0"}"""),
            "dev1", out _);
        Assert.Equal(ForwardDirection.Remote, remote!.Direction);
        Assert.Equal(2222, remote.ListenPort);
        Assert.Equal("0.0.0.0", remote.BindHost);
    }

    [Theory]
    [InlineData("""{"target_port":0}""")]
    [InlineData("""{"target_port":70000}""")]
    [InlineData("""{}""")]
    [InlineData("""{"target_port":80,"direction":"sideways"}""")]
    [InlineData("""{"target_port":80,"listen_port":-1}""")]
    public void ForwardBuildRuleRejectsBadInputs(string json)
    {
        Assert.Null(ForwardTools.BuildRule(Args(json), "dev1", out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    // ---- 存主机时的端口口径 ----

    [Fact]
    public void SaveHostPortFollowsProtocolDefault()
    {
        // 构造器预置 22;新建一台 RDP 主机不能把 22 落盘。
        Assert.Equal(3389, HostTools.PickPort(22, 3389, 22, null));
        Assert.Equal(5900, HostTools.PickPort(22, 5900, 22, null));
        // 显式给的端口说了算。
        Assert.Equal(3390, HostTools.PickPort(22, 3389, 22, 3390));
        // 自定义过的端口不能被协议默认口抹掉。
        Assert.Equal(2222, HostTools.PickPort(2222, 3389, 22, null));
        // 只改备注/名字时,端口原地不动。
        Assert.Equal(3389, HostTools.PickPort(3389, 3389, 3389, null));
    }

    // ---- 终端按键编码 ----

    [Theory]
    [InlineData("enter", "\r")]
    [InlineData("Return", "\r")]
    [InlineData("tab", "\t")]
    [InlineData("esc", "\x1b")]
    [InlineData("space", " ")]
    [InlineData("backspace", "\x7f")]
    [InlineData("ctrl+c", "\x03")]
    [InlineData("ctrl+d", "\x04")]
    [InlineData("up", "\x1b[A")]
    [InlineData("pagedown", "\x1b[6~")]
    public void EncodeKeyMapsKnownNames(string key, string expected)
    {
        Assert.Equal(expected, TerminalTools.EncodeKey(key));
        Assert.Equal(expected, TerminalTools.EncodeKey("  " + key.ToUpperInvariant() + "  "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("f1")]
    [InlineData("ctrl+shift+x")]
    [InlineData("rm -rf /")]
    public void EncodeKeyRejectsUnknownKeys(string? key)
    {
        // 认不得的键宁可拒了也不乱发字节。
        Assert.Null(TerminalTools.EncodeKey(key));
    }

    // ---- 代理清单摘要 ----

    [Fact]
    public void ListProxiesSummarizesWithoutSecret()
    {
        var proxies = new[]
        {
            new ProxyRecord { Id = "p1", Name = "公司 SOCKS", Kind = ProxyKind.Socks5, Host = "10.0.0.5", Port = 1080 },
            new ProxyRecord { Id = "p2", Kind = ProxyKind.Http, Host = "proxy.lab", Port = 8080, PasswordCipher = "密文不该出现" },
        };

        var text = HostTools.ListProxies(proxies, null);
        Assert.Contains("p1 | SOCKS5 | 公司 SOCKS | 10.0.0.5:1080", text);
        Assert.Contains("p2 | HTTP 代理 | HTTP 代理 proxy.lab:8080 | proxy.lab:8080", text);
        Assert.DoesNotContain("密文", text);
    }

    [Fact]
    public void ListProxiesFiltersAndReportsEmpty()
    {
        var proxies = new[]
        {
            new ProxyRecord { Id = "p1", Name = "公司 SOCKS", Kind = ProxyKind.Socks5, Host = "10.0.0.5", Port = 1080 },
            new ProxyRecord { Id = "p2", Name = "机场节点", Kind = ProxyKind.Tunnel },
        };

        var filtered = HostTools.ListProxies(proxies, "socks");
        Assert.Contains("p1", filtered);
        Assert.DoesNotContain("p2", filtered);

        Assert.Contains("没有匹配", HostTools.ListProxies(proxies, "不存在的"));
        Assert.Contains("空", HostTools.ListProxies(Array.Empty<ProxyRecord>(), null));
    }

    // ---- 新工具的审批口径 ----

    [Theory]
    [InlineData("list_hosts")]
    [InlineData("get_host")]
    [InlineData("list_forwards")]
    [InlineData("list_proxies")]
    [InlineData("get_clipboard")]
    [InlineData("read_app_log")]
    [InlineData("app_info")]
    [InlineData("probe_connection")]
    [InlineData("update_todos")]
    public void NewReadOnlyToolsNeverNeedApproval(string tool)
    {
        foreach (var mode in new[] { ApprovalMode.Manual, ApprovalMode.Smart, ApprovalMode.Auto })
            Assert.False(ApprovalPolicy.NeedsApproval(mode, tool, null));
    }

    [Theory]
    [InlineData("focus_session")]
    [InlineData("remote_scroll")]
    [InlineData("remote_drag")]
    [InlineData("start_forward")]
    [InlineData("set_clipboard")]
    [InlineData("remote_set_clipboard")]
    [InlineData("save_host")]
    [InlineData("add_forward")]
    [InlineData("send_terminal_keys")]
    public void NewLightTouchToolsPassSmart(string tool)
    {
        // 切前台/滚轮/拖拽/起隧道/剪贴板/存主机/加转发:看得见、可逆或走应用凭据框,智能档不逐条问。
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, tool, "{}"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, tool, "{}"));
    }

    [Theory]
    [InlineData("delete_host")]
    [InlineData("remove_forward")]
    [InlineData("stop_forward")]
    [InlineData("sftp_delete")]
    public void NewDestructiveOrConfigWritesConfirmInSmart(string tool)
    {
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, tool, "{}"));
    }
}