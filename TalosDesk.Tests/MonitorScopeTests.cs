using System.Net;
using System.Net.Sockets;
using TalosDesk.Hosts;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 监控是两件事叠起来的:采不采由人勾(MonitorOn),能采多深由协议定(MonitorScope)。
/// 这两张表分别决定「采集全部」的队列和页面上每个格子的含义,写歪了就是对着 3389
/// 开 SSH、每台白等一轮超时,所以单独钉住。
///
/// 远程桌面与串口没有命令通道:它们不进监控表、不进队列,就算 devices.json 里
/// 还留着旧的 MonitorEnabled=true 也一律不采。
/// </summary>
public class MonitorScopeTests
{
    [Theory]
    [InlineData(HostProtocol.Ssh, MonitorScope.Metrics)]
    [InlineData(HostProtocol.Telnet, MonitorScope.Reachability)]
    [InlineData(HostProtocol.Vnc, MonitorScope.None)]
    [InlineData(HostProtocol.Rdp, MonitorScope.None)]
    [InlineData(HostProtocol.Serial, MonitorScope.None)]
    public void DepthIsDecidedByProtocol(HostProtocol protocol, MonitorScope expected)
    {
        Assert.Equal(expected, new DeviceRecord { Protocol = protocol }.MonitorScope);
    }

    [Theory]
    [InlineData(HostProtocol.Ssh, true)]
    [InlineData(HostProtocol.Telnet, true)]
    [InlineData(HostProtocol.Vnc, false)]
    [InlineData(HostProtocol.Rdp, false)]
    [InlineData(HostProtocol.Serial, false)]
    public void MonitoringDefaultsFollowTheProtocol(HostProtocol protocol, bool expected)
    {
        var record = new DeviceRecord { Protocol = protocol };

        Assert.Null(record.MonitorEnabled);
        Assert.Equal(expected, record.Monitorable);
        Assert.Equal(expected, record.MonitorOn);
    }

    [Fact]
    public void ManualSwitchOverridesTheDefault()
    {
        // 采得动的机器可以逐台自由移出/纳入。
        var telnet = new DeviceRecord { Protocol = HostProtocol.Telnet, MonitorEnabled = false };
        var ssh = new DeviceRecord { Protocol = HostProtocol.Ssh, MonitorEnabled = false };
        var sshBack = new DeviceRecord { Protocol = HostProtocol.Ssh, MonitorEnabled = true };

        Assert.False(telnet.MonitorOn);
        Assert.False(ssh.MonitorOn);
        Assert.True(sshBack.MonitorOn);
    }

    [Fact]
    public void UnsupportedProtocolsStayOffEvenWhenFlagged()
    {
        // 旧配置里可能留着远程桌面/串口的 MonitorEnabled=true;没有命令通道就不采。
        var rdp = new DeviceRecord { Protocol = HostProtocol.Rdp, MonitorEnabled = true };
        var vnc = new DeviceRecord { Protocol = HostProtocol.Vnc, MonitorEnabled = true };
        var serial = new DeviceRecord { Protocol = HostProtocol.Serial, MonitorEnabled = true };

        Assert.False(rdp.MonitorOn);
        Assert.False(vnc.MonitorOn);
        Assert.False(serial.MonitorOn);
    }

    [Fact]
    public void QueueKeepsOnlyCheckedAndCollectableDevices()
    {
        var ssh = new DeviceRecord { Name = "a", Protocol = HostProtocol.Ssh };
        var telnet = new DeviceRecord { Name = "b", Protocol = HostProtocol.Telnet };
        var rdpOff = new DeviceRecord { Name = "c", Protocol = HostProtocol.Rdp };
        var rdpOn = new DeviceRecord { Name = "d", Protocol = HostProtocol.Rdp, MonitorEnabled = true };
        var serialOn = new DeviceRecord { Name = "e", Protocol = HostProtocol.Serial, MonitorEnabled = true };
        var sshOff = new DeviceRecord { Name = "f", Protocol = HostProtocol.Ssh, MonitorEnabled = false };

        var queue = MonitorProbe.Queue([ssh, telnet, rdpOff, rdpOn, serialOn, sshOff]);

        // 远程桌面/串口就算勾了也采不动;没勾的 SSH 也不该进队列。
        Assert.Equal(new[] { ssh, telnet }, queue);
    }

    [Fact]
    public void UncheckedDevicesAreNeverProbed()
    {
        // 没勾监控的设备,Collect 在碰网络之前就该收手 —— 这里连网络都不需要。
        var devices = new[]
        {
            new DeviceRecord { Protocol = HostProtocol.Rdp, Host = "192.0.2.1", Port = 3389, User = "admin" },
            new DeviceRecord { Protocol = HostProtocol.Vnc, Host = "192.0.2.1", Port = 5900, User = "admin" },
            new DeviceRecord
            {
                Protocol = HostProtocol.Ssh, Host = "192.0.2.1", Port = 22, User = "admin",
                MonitorEnabled = false,
            },
        };

        foreach (var device in devices)
        {
            var sample = MonitorProbe.Collect(device, password: null);

            Assert.Equal("不采集", sample.Note);
            Assert.Equal("—", sample.Latency);
            Assert.Equal("—", sample.Load);
        }
    }

    [Fact]
    public void SerialHasNothingToProbeEvenWhenChecked()
    {
        // 串口 Host 是 COM3、端口是 0:开了也采不到,而且不该去调 Ping(会抛参数越界)。
        var sample = MonitorProbe.Collect(new DeviceRecord
        {
            Protocol = HostProtocol.Serial,
            Host = "COM3",
            Port = 0,
            MonitorEnabled = true,
        }, password: null);

        Assert.Equal("不采集", sample.Note);
        Assert.Equal("—", sample.Latency);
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
    public void ReachabilityOnlyNeedsThePortToAnswer()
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
                MonitorEnabled = true,
            };

            // 不存密码也照采:Telnet 根本不发 SSH,也不该因为「未存密码」而报错。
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
