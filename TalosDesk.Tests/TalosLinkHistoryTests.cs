using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Platform;
using TalosDesk.TalosLink;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

public sealed class TalosLinkHistoryTests
{
    [Fact]
    public void HistoryEncryptsToDiskAndRoundTripsWithoutPlaintext()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talos-history-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, TalosHistoryStore.FileName);
            var protector = new ReverseProtector();
            Assert.Empty(TalosHistoryStore.LoadFrom(path, protector));

            var entries = new List<TalosHistoryEntry>
            {
                new("NTJ6C4SVKRDM", "G5FSMQ", "192.168.185.131:36971", DateTimeOffset.UtcNow),
            };
            TalosHistoryStore.SaveTo(path, entries, protector);
            var rawOnDisk = File.ReadAllText(path);
            Assert.DoesNotContain("NTJ6C4SVKRDM", rawOnDisk);
            Assert.DoesNotContain("G5FSMQ", rawOnDisk);

            var loaded = TalosHistoryStore.LoadFrom(path, protector);
            var entry = Assert.Single(loaded);
            Assert.Equal("NTJ6C4SVKRDM", entry.Code);
            Assert.Equal("G5FSMQ", entry.VerifyCode);
            Assert.Equal("192.168.185.131:36971", entry.Address);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void HistoryCorruptCipherFallsBackToEmpty()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talos-history-corrupt-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, TalosHistoryStore.FileName);
            File.WriteAllText(path, "not-a-valid-cipher");
            Assert.Empty(TalosHistoryStore.LoadFrom(path, new ReverseProtector()));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void MergeDeduplicatesByCodeMovesLatestFirstAndTrimsToMax()
    {
        var now = DateTimeOffset.UtcNow;
        var existing = new List<TalosHistoryEntry>
        {
            new("AAAA22223333", "111111", "10.0.0.1:36971", now.AddMinutes(-1)),
            new("BBBB22223333", "222222", "10.0.0.2:36971", now.AddMinutes(-2)),
        };
        var updated = TalosHistoryStore.Merge(existing,
            new TalosHistoryEntry("bbbb-2222-3333", "333333", "10.0.0.9:36971", now));
        Assert.Equal(2, updated.Count);
        Assert.Equal("BBBB22223333", updated[0].Code);
        Assert.Equal("333333", updated[0].VerifyCode);
        Assert.Equal("10.0.0.9:36971", updated[0].Address);
        Assert.Equal("AAAA22223333", updated[1].Code);

        var many = new List<TalosHistoryEntry>();
        for (var i = 0; i < TalosHistoryStore.MaxEntries + 5; i++)
            many.Add(new TalosHistoryEntry($"CODE{i:D7}", "123456", "", now.AddMinutes(-i)));
        var incoming = new TalosHistoryEntry("NEWCODE123456", "bad!", "", now.AddMinutes(1));
        var capped = TalosHistoryStore.Merge(many, incoming);
        Assert.Equal(TalosHistoryStore.MaxEntries, capped.Count);
        Assert.Equal("NEWCODE123456", capped[0].Code);
        Assert.Equal("", capped[0].VerifyCode);

        var invalid = TalosHistoryStore.Merge(existing, new TalosHistoryEntry("??", "123456", "", now.AddMinutes(2)));
        Assert.Equal(2, invalid.Count);
    }

    [Fact]
    public void NormalizeConnectPasteKeepsAllLinesForSharedInfoParsing()
    {
        var shared = TalosLinkView.FormatShareCardText("192.168.185.131:36971", "NTJ6C4SVKRDM", "G5FSMQ");
        var flat = TalosLinkView.NormalizeConnectPaste(shared);
        Assert.DoesNotContain('\n', flat);
        Assert.DoesNotContain('\r', flat);
        Assert.True(TalosLinkView.TryParseSharedInfo(flat, out var address, out var code, out var verify));
        Assert.Equal("192.168.185.131:36971", address);
        Assert.Equal("NTJ6C4SVKRDM", code);
        Assert.Equal("G5FSMQ", verify);

        Assert.Equal("NTJ6-C4SV-KRDM G5FSMQ", TalosLinkView.NormalizeConnectPaste("  NTJ6-C4SV-KRDM\r\n\t G5FSMQ  "));
        Assert.Equal("", TalosLinkView.NormalizeConnectPaste(null));
        Assert.Equal("", TalosLinkView.NormalizeConnectPaste("  \r\n  "));
    }

    [Fact]
    public void PromptDialogInputWidthNarrowsOnlyWhenRequested() => AvaloniaUi.Run(() =>
    {
        var dialog = new PromptDialog();
        Assert.Equal(400, dialog.Width);
        Assert.True(double.IsNaN(dialog.Input.Width));

        dialog.SetInputWidth(180);
        Assert.Equal(240, dialog.Width);
        Assert.Equal(180, dialog.Input.Width);
        Assert.Equal(HorizontalAlignment.Left, dialog.Input.HorizontalAlignment);

        dialog.SetInputWidth(null);
        Assert.Equal(400, dialog.Width);
        Assert.True(double.IsNaN(dialog.Input.Width));
        Assert.Equal(HorizontalAlignment.Stretch, dialog.Input.HorizontalAlignment);
    });

    [Fact]
    public void ConnectInputPasteBubbleRouteConsumesMultilineClipboard() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        var window = new Window { Content = page };
        try
        {
            // 不 Show 窗口，避免触发 Loaded 写真实用户目录的协助身份文件；视觉树父子关系已可完成 Bubble 路由
            var clipboard = window.Clipboard ?? throw new InvalidOperationException("测试剪贴板不可用");
            clipboard.SetTextAsync(TalosLinkView.FormatShareCardText("192.168.185.131:36971", "NTJ6C4SVKRDM", "G5FSMQ")).GetAwaiter().GetResult();
            var args = new PastingFromClipboardEventArgs(TextBox.PastingFromClipboardEvent, clipboard);
            page.ConnectInputBox.RaiseEvent(args);
            Assert.True(args.Handled);
            for (var i = 0; i < 50 && page.ConnectInputText.Length == 0; i++)
            {
                Dispatcher.UIThread.RunJobs(null);
                Thread.Sleep(10);
            }
            Assert.DoesNotContain('\n', page.ConnectInputText);
            Assert.True(TalosLinkView.TryParseSharedInfo(page.ConnectInputText, out var address, out var code, out var verify));
            Assert.Equal("192.168.185.131:36971", address);
            Assert.Equal("NTJ6C4SVKRDM", code);
            Assert.Equal("G5FSMQ", verify);
        }
        finally
        {
            window.Close();
            page.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    });

    [Fact]
    public void HistoryRowsShowFormattedCodesAndDoubleConnectInvokesRequest() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        try
        {
            Assert.False(page.HistoryVisible);
            var items = new List<TalosHistoryEntry>();
            for (var i = 0; i < 12; i++)
                items.Add(new TalosHistoryEntry($"ABCD2345EF{i:D2}", "654321", $"10.1.1.{i}:36971", DateTimeOffset.UtcNow.AddMinutes(-i)));
            page.RefreshHistoryList(items);
            Assert.True(page.HistoryVisible);
            Assert.Equal(10, page.HistoryCount);
            Assert.Equal("ABCD-2345-EF00", page.HistoryCodeText(0));
            Assert.Equal("10.1.1.0:36971", page.HistoryAddressText(0));

            string? gotCode = null, gotVerify = null, gotAddress = null;
            var gotMode = TalosMode.View;
            page.ConnectRequested += (code, verify, address, mode) =>
            {
                gotCode = code; gotVerify = verify; gotAddress = address; gotMode = mode;
            };
            page.ConnectHistoryEntryAsync(items[0]).GetAwaiter().GetResult();
            Assert.Equal("ABCD2345EF00", gotCode);
            Assert.Equal("654321", gotVerify);
            Assert.Equal("10.1.1.0:36971", gotAddress);
            Assert.Equal(TalosMode.Control, gotMode);
            Assert.Equal("ABCD-2345-EF00", page.ConnectInputText);

            page.RefreshHistoryList(Array.Empty<TalosHistoryEntry>());
            Assert.False(page.HistoryVisible);
            Assert.Equal(0, page.HistoryCount);
        }
        finally
        {
            page.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    });

    private sealed class ReverseProtector : ISecretProtector
    {
        public string Protect(string plaintext) =>
            "enc1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(plaintext.Reverse().ToArray())));

        public string Unprotect(string cipher)
        {
            if (!cipher.StartsWith("enc1:", StringComparison.Ordinal))
                throw new CryptographicException("bad cipher");
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cipher[5..]));
            return new string(text.Reverse().ToArray());
        }
    }
}
