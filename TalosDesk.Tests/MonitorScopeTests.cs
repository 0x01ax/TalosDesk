using System.Net;
using System.Net.Sockets;
using TalosDesk.Hosts;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 监控的本事是协议给的:SSH 能读 /proc,Telnet 只能看端口,RDP/VNC/串口不参与。
/// 这张决策表和「采集全部」的队列、监控页那张表共用,写歪了就是对着 3389 开 SSH、
/// 每台白等一轮超时,所以单独钉住。
/// </summary>
public class MonitorScopeTests
{
    [Theory]
    [InlineData(HostProtocol.Ssh, MonitorScope.Metrics)]
    [InlineData(HostProtocol.Telnet, MonitorScope.Reachability)]
    [InlineData(HostProtocol.Vnc, MonitorScope.None)]
    [InlineData(HostProtocol.Rdp, MonitorScope.None)]
    [InlineData(HostProtocol.Serial, MonitorScope.None)]
    public void ScopeIsDecidedByProtocol(HostProtocol protocol, MonitorScope expected)
    {
        Assert.Equal(expected, new DeviceRecord { Protocol = protocol }.MonitorScope);
    }

    [Fact]
    public void SplitKeepsCollectableAndExcludedApart()
    {
        var ssh = new DeviceRecord { Name = "a", Protocol = HostProtocol.Ssh };
        var telnet = new DeviceRecord { Name = "b", Protocol = HostProtocol.Telnet };
        var rdp = new DeviceRecord { Name = "c", Protocol = HostProtocol.Rdp };
        var vnc = new DeviceRecord { Name = "d", Protocol = HostProtocol.Vnc };
        var serial = new DeviceRecord { Name = "e", Protocol = HostProtocol.Serial };

        var (collectable, excluded) = MonitorProbe.Split([ssh, telnet, rdp, vnc, serial]);

        Assert.Equal(new[] { ssh, telnet }, collectable);
        Assert.Equal(new[] { rdp, vnc, serial }, excluded);
    }

    [Fact]
    public void ExcludedDevicesAreNeverProbed()
    {
        // 串口 Host 是 COM3、端口是 0;RDP/VNC 没有 SSH。采它们只等于白等一轮超时,
        // 所以 Collect 在碰网络之前就该收手 —— 这里连网络都不需要。
        foreach (var protocol in new[] { HostProtocol.Rdp, HostProtocol.Vnc, HostProtocol.Serial })
        {
            var sample = MonitorProbe.Collect(new DeviceRecord
            {
                Protocol = protocol,
                Host = protocol == HostProtocol.Serial ? "COM3" : "192.0.2.1",
                Port = protocol == HostProtocol.Serial ? 0 : 3389,
            }, password: null);

            Assert.Equal("不参与监控", sample.Note);
            Assert.Equal("—", sample.Latency);
            Assert.Equal("—", sample.Load);
            Assert.Equal("—", sample.Memory);
            Assert.Equal("—", sample.Disk);
        }
    }

    [Fact]
    public void ZeroPortDoesNotThrow()
    {
        // 以前端口 0 会在 IPEndPoint 里抛 ArgumentOutOfRange,它不在旧的 catch 名单里,
        // 异常冒到「采集全部」,后面的设备一台都采不到。
        Assert.Null(MonitorProbe.Ping("COM3", 0));
        Assert.Null(MonitorProbe.Ping("", 22));
        Assert.Null(MonitorProbe.Ping("127.0.0.1", 70000));
    }

    [Fact]
    public void TelnetOnlyNeedsThePortToAnswer()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var device = new DeviceRecord
            {
                Protocol = HostProtocol.Telnet,
                Host = "127.0.0.1",
                Port = port,
                User = "admin",
            };

            // 不存密码也照采:Telnet 这边根本不发 SSH,也不该因为「未存密码」而报错。
            var sample = MonitorProbe.Collect(device, password: null);

            Assert.NotEqual("—", sample.Latency);
            Assert.Equal("", sample.Note);
            Assert.Equal("—", sample.Load);
            Assert.Equal("—", sample.Disk);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public void UnavailableKeepsLatencyUnknown()
    {
        var device = new DeviceRecord { Protocol = HostProtocol.Ssh, Host = "192.0.2.1" };

        var sample = MonitorProbe.Unavailable(device, "连接被重置");

        Assert.Equal(device.Id, sample.DeviceId);
        Assert.Equal("—", sample.Latency);
        Assert.Equal("连接被重置", sample.Note);
    }
}
