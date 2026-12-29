using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using TalosDesk.TalosLink;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosConnectionRegressionTests
{
    [Theory]
    [InlineData("ABCD2345EFGH")]
    [InlineData("ABCD-2345-EFGH")]
    public void BareAssistCodeReachesDiscoveryAfterVerificationPrompt(string typed) => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        // 本用例只验证输入路由，不启动共享或读取本机身份。
        typeof(TalosLinkView).GetField("_loaded", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(page, true);
        var owner = new Window { Content = page };
        var requests = new List<(string Code, string Address)>();
        page.ConnectRequested += (code, _, address, _) => requests.Add((code, address));
        try
        {
            owner.Show();
            page.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Name == "ConnectInput").Text = typed;
            var operation = (Task)typeof(TalosLinkView).GetMethod("TryConnectAsync", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, null)!;
            var dialog = Assert.Single(owner.OwnedWindows);
            dialog.FindControl<TextBox>("Input")!.Text = "ABC123";
            dialog.Close(true);
            AvaloniaUi.PumpUntil(operation);
            Assert.Equal(("ABCD2345EFGH", ""), Assert.Single(requests));
        }
        finally { owner.Close(); AvaloniaUi.PumpUntil(page.DisposeAsync().AsTask()); }
    });

    [Fact]
    public void LateAcknowledgementStillAdvancesDeliveryAfterStatisticsWindow()
    {
        var delivery = new TalosDelivery();
        delivery.Sent(1, 10000);
        delivery.TakeWindow(10600);
        Assert.True(delivery.Confirm(1, 11000));
        Assert.False(delivery.TakeStaleRefresh(13000));
        Assert.False(delivery.VideoTimedOut(20000));
    }

    [Fact]
    public async Task VideoWithoutDeliveryFallsBackEvenWhileHelloContinues()
    {
        using var server = new TalosUdpServerChannel(0);
        Assert.True(TalosUdpClientChannel.TryParseOffer(server.Offer(), out var port, out var id, out var key));
        using var aes = new AesGcm(key, TalosUdpPacket.TagSize);
        using var udp = new UdpClient(AddressFamily.InterNetwork);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var target = new IPEndPoint(IPAddress.Loopback, port);
        long sequence = 0;
        async Task Hello()
        {
            var bytes = TalosUdpPacket.Seal(aes, TalosUdpPacket.KindHello, false, id, ++sequence, 0, 1, 0, []);
            await udp.SendAsync(bytes, target, timeout.Token);
            await Task.Delay(100, timeout.Token);
        }
        while (!server.Active) await Hello();
        Assert.True(server.SendFrame(1, [1, 2, 3], false));
        while (server.Active) await Hello();
        await Hello();
        Assert.False(server.Active);
        Assert.False(server.SendFrame(2, [1, 2, 3], true));
    }
}
