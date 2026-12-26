using System.Diagnostics;
using System.IO;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Automation;
using TalosDesk.Views;
using TalosDesk.Agent;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>SFTP v3 协议边界:扩展协商、extended data、READDIR STATUS 与公开操作串行化。</summary>
[Collection("KnownHosts")]
public class SftpProtocolTests
{
    private static SshOptions Options(StubSftp stub) => new()
    {
        Host = "127.0.0.1",
        Port = stub.Port,
        User = "root",
        Password = StubSftp.Password,
        KnownFingerprint = TestHostKey.Fingerprint,
    };

    [ParamikoTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancelingTextEditorRestoresPreviousStatus(bool sessionPane)
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("edit.txt", "first\nsecond\n");
        using var client = Open(stub);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var state = AvaloniaUi.Run(() =>
        {
            Control view = sessionPane ? new SessionFilePane() : new SftpView();
            var owner = new Window { Content = view, Width = 900, Height = 600 };
            owner.Show();
            var type = view.GetType();
            type.GetField("_client", flags)!.SetValue(view, client);
            type.GetField("_clientContext", flags)!.SetValue(view,
                new SftpClientContext(client, 0, CancellationToken.None));
            type.GetMethod("SetStatus", flags)!.Invoke(view, ["idle"]);
            var task = (Task)type.GetMethod("EditRemoteTextAsync", flags)!.Invoke(view,
                [new SftpEntry("edit.txt", "/edit.txt", false, 13, DateTime.Now)])!;
            return (view, owner, task);
        });
        try
        {
            AvaloniaUi.WaitUntil(() => AvaloniaUi.Run(() => state.owner.OwnedWindows.Count > 0));
            AvaloniaUi.Run(() =>
            {
                var dialog = Assert.Single(state.owner.OwnedWindows);
                dialog.Close(false);
            });
            AvaloniaUi.WaitUntil(() => state.task.IsCompleted);
            Assert.True(state.task.IsCompleted);
            state.task.GetAwaiter().GetResult();
            Assert.Equal("idle", AvaloniaUi.Run(() =>
                (string)state.view.GetType().GetField("_status", flags)!.GetValue(state.view)!));
            Assert.Equal("first\nsecond\n", File.ReadAllText(stub.RootPath("edit.txt")));
        }
        finally
        {
            AvaloniaUi.Run(() =>
            {
                foreach (var dialog in state.owner.OwnedWindows.ToArray())
                    dialog.Close(false);
                ((IDisposable)state.view).Dispose();
                state.owner.Close();
            });
        }
    }

    [ParamikoFact]
    public void VersionExtensionsAreParsed()
    {
        using var stub = StubSftp.Start();
        using var client = Open(stub);

        Assert.Contains("check-file", client.Extensions);
    }

    [ParamikoFact]
    public void RealPathReturningAbsoluteHomeIsAccepted()
    {
        // OpenSSH 的 sftp-server 对 REALPATH "." 回的是家目录绝对路径("/root"),
        // 不是 READDIR 里那种单个条目名。这里钉住:起始目录要原样收下,
        // 而且拿它列目录也得能用 —— 否则整台机器的文件面板都打不开。
        using var stub = StubSftp.Start(realpathHome: "/root");
        stub.WriteFile("in-home.txt", "absolute-home-is-fine");
        using var client = Open(stub);

        Assert.Equal("/root", client.Home);
        var entry = Assert.Single(client.ListDirectory(client.Home), e => e.Name == "in-home.txt");
        Assert.Equal("absolute-home-is-fine".Length, entry.Size);
    }

    [ParamikoFact]
    public void ExtendedDataDoesNotCorruptSftpStream()
    {
        using var stub = StubSftp.Start(extendedData: true);
        stub.WriteFile("still-readable.txt", "extended-data-is-not-sftp");
        using var client = Open(stub);

        var entry = Assert.Single(client.ListDirectory("/"), e => e.Name == "still-readable.txt");
        Assert.Equal("extended-data-is-not-sftp".Length, entry.Size);
        Assert.NotNull(client.Stat(entry.FullPath));
    }

    [ParamikoFact]
    public void ReaddirNonEofStatusIsAnError()
    {
        using var stub = StubSftp.Start(readdirFailure: true);
        using var client = Open(stub);

        var error = Assert.Throws<SftpException>(() => client.ListDirectory("/"));
        Assert.Equal(4, error.Code);
        Assert.Contains("injected-readdir-failure", error.Message, StringComparison.Ordinal);
    }

    [ParamikoFact]
    public void MissingSubsystemHasTypedException()
    {
        using var stub = StubSftp.Start(noSftp: true);

        var error = Assert.Throws<SftpSubsystemUnavailableException>(
            () => Open(stub));
        Assert.Contains("sftp 子系统", error.Message, StringComparison.Ordinal);
        Assert.NotNull(error.Endpoint);
        Assert.Equal("root", error.Endpoint.User);
        Assert.Equal(TestHostKey.Fingerprint, error.Endpoint.HostKeyFingerprint);
        Assert.NotEmpty(error.ServerVersion);
    }

    [ParamikoFact]
    public void ReadTextIsBoundedAndDecodesUtf8AcrossChunks()
    {
        using var stub = StubSftp.Start();
        var unicode = new string('汉', 5000);
        stub.WriteFile("unicode.txt", unicode);
        stub.WriteFile("large.txt", new string('x', 70000));
        stub.WriteFile("exact.txt", new string('y', 65536));
        stub.MakeDirectory("folder");
        using var client = Open(stub);

        var decoded = client.ReadText("/unicode.txt");
        Assert.Equal(unicode, decoded.Text);
        Assert.Equal(15000, decoded.BytesRead);
        Assert.False(decoded.Truncated);

        var bounded = client.ReadText("/large.txt");
        Assert.Equal(65536, bounded.BytesRead);
        Assert.Equal(65536, bounded.Text.Length);
        Assert.True(bounded.Truncated);

        var exact = client.ReadText("/exact.txt");
        Assert.Equal(65536, exact.BytesRead);
        Assert.False(exact.Truncated);
        Assert.Throws<InvalidOperationException>(() => client.ReadText("/folder"));
    }

    [ParamikoFact]
    public void WriteTextRewritesExistingFileInChunks()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("edit.txt", "stale-content-that-must-disappear");
        stub.WriteFile("empty.txt", "to-be-cleared");
        stub.MakeDirectory("folder");
        using var client = Open(stub);

        // 超过 32 KiB 块大小,覆盖多块 WRITE 与 UTF-8 编码。
        var next = "第一行\n" + new string('汉', 12000) + "\nlast-line";
        client.WriteText("/edit.txt", next);
        Assert.Equal(next, File.ReadAllText(stub.RootPath("edit.txt")));
        Assert.Equal(next, client.ReadText("/edit.txt").Text);

        client.WriteText("/empty.txt", "");
        Assert.Equal("", File.ReadAllText(stub.RootPath("empty.txt")));
        Assert.Equal(0, client.Stat("/empty.txt")!.Size);

        Assert.Equal(2, Assert.Throws<SftpException>(() => client.WriteText("/missing.txt", "x")).Code);
        Assert.Throws<InvalidOperationException>(() => client.WriteText("/folder", "x"));
        Assert.Throws<InvalidOperationException>(
            () => client.WriteText("/edit.txt", new string('x', 1024 * 1024 + 1)));
        Assert.Equal(next, File.ReadAllText(stub.RootPath("edit.txt")));
    }

    [ParamikoFact]
    public void WriteTextCanReplaceFileLargerThanPreviewLimit()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("edit.txt", new string('x', 70000));
        using var client = Open(stub);
        Assert.True(client.ReadText("/edit.txt").Truncated);

        client.WriteText("/edit.txt", "new");

        Assert.Equal("new", File.ReadAllText(stub.RootPath("edit.txt")));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSnapshotRejectsSameSizeAndTimestampConflict()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        var original = client.ReadText("/edit.txt");
        var path = stub.RootPath("edit.txt");
        var modified = File.GetLastWriteTimeUtc(path);
        stub.WriteFile("edit.txt", "other");
        File.SetLastWriteTimeUtc(path, modified);

        Assert.Contains("已被修改", Assert.Throws<IOException>(() =>
            client.WriteText("/edit.txt", "mine", original)).Message, StringComparison.Ordinal);
        Assert.Equal("other", File.ReadAllText(path));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveIsAtomicAndPreservesPermissionsAndOwner()
    {
        using var stub = StubSftp.Start(trace: true);
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        var original = client.ReadText("/edit.txt");
        var before = client.LStat("/edit.txt")!;
        client.WriteText("/edit.txt", "new", original);
        var after = client.LStat("/edit.txt")!;

        Assert.Equal(before.Permissions, after.Permissions);
        Assert.Equal(before.UserId, after.UserId);
        Assert.Equal(before.GroupId, after.GroupId);
        Assert.Equal("new", File.ReadAllText(stub.RootPath("edit.txt")));
        var operations = File.ReadAllLines(stub.RootPath("operations.log"));
        Assert.DoesNotContain(operations, line => line.StartsWith("WRITE edit.txt", StringComparison.Ordinal));
        var close = Array.FindIndex(operations, line => line.StartsWith("CLOSE .talos-edit-", StringComparison.Ordinal));
        var rename = Array.FindIndex(operations, line => line.StartsWith("RENAME /.talos-edit-", StringComparison.Ordinal));
        Assert.True(close >= 0 && rename > close);
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveWithoutAtomicRenameKeepsOriginal()
    {
        using var stub = StubSftp.Start(noPosixRename: true);
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        Assert.Throws<NotSupportedException>(() => client.WriteText("/edit.txt", "new"));
        Assert.Equal("first", File.ReadAllText(stub.RootPath("edit.txt")));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveWriteFailureKeepsOriginalAndCleansTemp()
    {
        using var stub = StubSftp.Start(writeFailureAfter: 1);
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        Assert.Throws<SftpException>(() => client.WriteText("/edit.txt", new string('汉', 24000)));
        Assert.Equal("first", File.ReadAllText(stub.RootPath("edit.txt")));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveCloseFailureKeepsOriginalAndCleansTemp()
    {
        using var stub = StubSftp.Start(closeFailure: true);
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        Assert.Throws<SftpException>(() => client.WriteText("/edit.txt", "new"));
        Assert.Equal("first", File.ReadAllText(stub.RootPath("edit.txt")));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveRenameFailureKeepsOriginalAndCleansTemp()
    {
        using var stub = StubSftp.Start(renameFailure: true);
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        Assert.Throws<SftpException>(() => client.WriteText("/edit.txt", "new"));
        Assert.Equal("first", File.ReadAllText(stub.RootPath("edit.txt")));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveRechecksTargetAfterWritingTemp()
    {
        using var stub = StubSftp.Start(editMutation: true);
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        Assert.Throws<IOException>(() => client.WriteText("/edit.txt", "mine"));
        Assert.Equal("other", File.ReadAllText(stub.RootPath("edit.txt")));
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void TextSaveRejectsTruncatedOrUnboundSnapshot()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("large.txt", new string('x', 70000));
        stub.WriteFile("edit.txt", "first");
        using var client = Open(stub);
        Assert.Throws<IOException>(() => client.WriteText("/large.txt", "new", client.ReadText("/large.txt")));
        Assert.Throws<IOException>(() => client.WriteText("/edit.txt", "new", new SftpTextContent("first", 5, 5, false)));
        Assert.Throws<IOException>(() => client.WriteText("/edit.txt", "new", client.ReadText("/large.txt")));
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            client.WriteText("/edit.txt", "new", cancelled.Token));
        Assert.Equal("first", File.ReadAllText(stub.RootPath("edit.txt")));
        Assert.Equal(70000, new FileInfo(stub.RootPath("large.txt")).Length);
        AssertNoRemoteTemp(stub);
    }

    [ParamikoFact]
    public void VisibleTextAndPermissionActionsFollowSingleRemoteSelection()
    {
        using var stub = StubSftp.Start();
        using var client = Open(stub);
        AvaloniaUi.Run(() =>
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            foreach (var view in new object[] { new SftpView(), new SessionFilePane() })
            {
                var type = view.GetType();
                var edit = (Button)type.GetField("_editButton", flags)!.GetValue(view)!;
                var permissions = (Button)type.GetField("_permissionsButton", flags)!.GetValue(view)!;
                Assert.True(edit.IsVisible);
                Assert.True(permissions.IsVisible);
                Assert.Null(ToolTip.GetTip(edit));
                Assert.Null(ToolTip.GetTip(permissions));
                Assert.Equal(Loc.T("编辑文本"), AutomationProperties.GetName(edit));
                Assert.Equal(Loc.T("修改权限"), AutomationProperties.GetName(permissions));
                Assert.False(edit.IsEnabled);
                Assert.False(permissions.IsEnabled);
                type.GetField("_client", flags)!.SetValue(view, client);
                type.GetField("_clientContext", flags)!.SetValue(view,
                    new SftpClientContext(client, 0, CancellationToken.None));
                var items = (List<(Border Row, SftpEntry Entry)>)type.GetField("_remoteItems", flags)!.GetValue(view)!;
                var file = new Border();
                var directory = new Border();
                var link = new Border();
                items.Add((file, new SftpEntry("a", "/a", false, 1, DateTime.Now)));
                items.Add((directory, new SftpEntry("d", "/d", true, 0, DateTime.Now)));
                items.Add((link, new SftpEntry("l", "/l", false, 0, DateTime.Now, true)));
                if (type == typeof(SessionFilePane))
                {
                    var index = (Dictionary<Border, int>)type.GetField("_remoteIndex", flags)!.GetValue(view)!;
                    for (var i = 0; i < items.Count; i++)
                        index[items[i].Row] = i;
                }
                var select = type.GetMethod("SelectRemote", flags)!;
                select.Invoke(view, [file, KeyModifiers.None]);
                Assert.True(edit.IsEnabled);
                Assert.True(permissions.IsEnabled);
                select.Invoke(view, [directory, KeyModifiers.Control]);
                Assert.False(edit.IsEnabled);
                Assert.False(permissions.IsEnabled);
                select.Invoke(view, [directory, KeyModifiers.None]);
                Assert.False(edit.IsEnabled);
                Assert.True(permissions.IsEnabled);
                select.Invoke(view, [link, KeyModifiers.None]);
                Assert.False(edit.IsEnabled);
                Assert.False(permissions.IsEnabled);
                type.GetField("_clientContext", flags)!.SetValue(view, null);
                type.GetField("_client", flags)!.SetValue(view, null);
                type.GetMethod(type == typeof(SftpView) ? "UpdateButtons" : "UpdateSelectionUi", flags)!.Invoke(view, null);
                Assert.False(edit.IsEnabled);
                Assert.False(permissions.IsEnabled);
                ((IDisposable)view).Dispose();
            }
        });
    }

    [ParamikoFact]
    public void WriteTextAndSetPermissionsRejectSymlink()
    {
        using var stub = StubSftp.Start(fakeSymlink: true);
        stub.WriteFile("linked.txt", "target-content");
        using var client = Open(stub);

        Assert.Throws<IOException>(() => client.WriteText("/linked.txt", "new"));
        Assert.Throws<IOException>(() => client.SetPermissions("/linked.txt", 0x180));
        Assert.Equal("target-content", File.ReadAllText(stub.RootPath("linked.txt")));
    }

    [ParamikoFact]
    public void SetPermissionsChangesModeAndRejectsInvalidInput()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("perm.txt", "content");
        using var client = Open(stub);

        try
        {
            // 0444 在 Windows 与 Linux 上都能被 lstat 如实看见。
            client.SetPermissions("/perm.txt", 0x124);
            var changed = client.LStat("/perm.txt")!;
            Assert.Equal(0x124u, changed.Permissions & 0xFFF);
            Assert.Equal("0444", changed.ModeText);
            var listed = Assert.Single(client.ListDirectory("/"), e => e.Name == "perm.txt");
            Assert.Equal(0x124u, listed.Permissions & 0xFFF);
        }
        finally
        {
            // 清掉只读属性,方便测试结束清理临时目录。
            client.SetPermissions("/perm.txt", 0x1A4);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => client.SetPermissions("/perm.txt", 0x1000));
        Assert.Equal(2, Assert.Throws<SftpException>(() => client.SetPermissions("/missing.txt", 0x1A4)).Code);
    }

    [Theory]
    [InlineData("0644", true, 0x1A4u)]
    [InlineData(" 755 ", true, 0x1EDu)]
    [InlineData("1777", true, 0x3FFu)]
    [InlineData("", false, 0u)]
    [InlineData("888", false, 0u)]
    [InlineData("17777", false, 0u)]
    [InlineData("0o644", false, 0u)]
    public void ModeTextParsingOnlyAcceptsOctal(string input, bool ok, uint expected)
    {
        Assert.Equal(ok, SftpMode.TryParse(input, out var mode));
        if (ok)
            Assert.Equal(expected, mode);
    }

    [Theory]
    [InlineData(0x1A4u, "0644")]
    [InlineData(0x1FFu, "0777")]
    [InlineData(0xF1FFu, "0777")]
    public void ModeFormattingUsesFourOctalDigits(uint permissions, string expected) =>
        Assert.Equal(expected, SftpMode.Format(permissions));

    [ParamikoFact]
    public void ConcurrentPublicOperationsRemainSerialized()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("parallel.txt", "parallel-ok");
        using var client = Open(stub);

        Parallel.For(0, 80, new ParallelOptions { MaxDegreeOfParallelism = 12 }, i =>
        {
            if (i % 2 == 0)
                Assert.Equal("parallel-ok".Length, client.Stat("/parallel.txt")!.Size);
            else
                Assert.Equal("/", client.RealPath("/"));
        });
    }

    [ParamikoFact]
    public void MaliciousRemoteEntryNamesAreRejected()
    {
        using var stub = StubSftp.Start(maliciousNames: true);
        using var client = Open(stub);

        // READDIR 里混进带分隔符的条目(桩里是 "../escape.txt"):整个列目录失败关闭。
        // 现在远端名按 POSIX 规则校验,所以抛的是协议层的 SshException,
        // 不是本机命名规则那条 ArgumentException —— "." ".." 已经不再触发它了。
        var error = Assert.Throws<SshException>(() => client.ListDirectory("/"));
        Assert.Contains("条目名含路径分隔符", error.Message, StringComparison.Ordinal);
    }

    [ParamikoFact]
    public void MissingLstatExtensionFallsBackToStandardLstat()
    {
        // OpenSSH 8.x/9.x 的 sftp-server 不再声明 lstat@openssh.com,但标准 SSH_FXP_LSTAT(7) 照常可用。
        // 拿扩展声明当门槛会让真机上的上传/下载/删除全部失败。
        using var stub = StubSftp.Start(noLstat: true);
        stub.WriteFile("file.txt", "content");
        stub.MakeDirectory("adir");
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "local.txt");
        var source = Path.Combine(directory, "source.txt");

        try
        {
            Assert.False(client.Extensions.Contains("lstat@openssh.com"));
            var file = client.LStat("/file.txt");
            Assert.NotNull(file);
            Assert.Equal("content".Length, file!.Size);
            Assert.False(file.IsDirectory);
            Assert.True(client.LStat("/adir")!.IsDirectory);
            Assert.Null(client.LStat("/not-there.txt"));

            client.Download("/file.txt", local, null);
            Assert.Equal("content", File.ReadAllText(local));

            File.WriteAllText(source, "uploaded-without-lstat-extension");
            client.Upload(source, "/uploaded.txt", null, CancellationToken.None, resume: false, overwrite: true);
            Assert.Equal("uploaded-without-lstat-extension", File.ReadAllText(stub.RootPath("uploaded.txt")));
            AssertNoRemoteTemp(stub);
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void StandardLstatFallbackStillRejectsRemoteSymlink()
    {
        using var stub = StubSftp.Start(noLstat: true, fakeSymlink: true);
        stub.WriteFile("linked.txt", "target-content");
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "local.txt");

        try
        {
            File.WriteAllText(local, "replacement");
            Assert.False(client.Extensions.Contains("lstat@openssh.com"));
            Assert.True(client.LStat("/linked.txt")!.IsSymbolicLink);
            Assert.Throws<IOException>(() => client.Download("/linked.txt", local, null));
            Assert.Throws<IOException>(() => client.Upload(local, "/linked.txt", null));
            Assert.Equal("target-content", File.ReadAllText(stub.RootPath("linked.txt")));
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void RemoteSymlinkIsRejectedForDownloadAndUpload()
    {
        using var stub = StubSftp.Start(fakeSymlink: true);
        stub.WriteFile("linked.txt", "target-content");
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "local.txt");

        try
        {
            File.WriteAllText(local, "replacement");
            Assert.True(client.LStat("/linked.txt")!.IsSymbolicLink);
            // STAT 跟随链接:同一个桩上 STAT 照常返回目标文件属性,只有 LSTAT 能看见链接。
            Assert.False(client.Stat("/linked.txt")!.IsSymbolicLink);
            Assert.Throws<IOException>(() => client.Download("/linked.txt", local, null));
            Assert.Throws<IOException>(() => client.Upload(local, "/linked.txt", null));
            Assert.Equal("target-content", File.ReadAllText(stub.RootPath("linked.txt")));
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void AtomicUploadReplacesExistingTargetAndCleansTemp()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("target.txt", "old");
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "source.txt");

        try
        {
            File.WriteAllText(local, "new");
            client.Upload(local, "/target.txt", null, CancellationToken.None, resume: false, overwrite: true);

            Assert.Equal("new", File.ReadAllText(stub.RootPath("target.txt")));
            AssertNoRemoteTemp(stub);
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void UploadWithoutPosixRenameDoesNotReplaceTarget()
    {
        using var stub = StubSftp.Start(noPosixRename: true);
        stub.WriteFile("target.txt", "old");
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "source.txt");

        try
        {
            File.WriteAllText(local, "new");
            Assert.Throws<NotSupportedException>(() =>
                client.Upload(local, "/target.txt", null, CancellationToken.None, resume: false, overwrite: true));

            Assert.Equal("old", File.ReadAllText(stub.RootPath("target.txt")));
            AssertNoRemoteTemp(stub);
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void FailedAtomicRenamePreservesRemoteTargetAndCheckpoint()
    {
        using var stub = StubSftp.Start(renameFailure: true);
        stub.WriteFile("target.txt", "old");
        var store = TransferTicketStore.CreateInMemory();
        using var client = Open(stub, store);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "source.txt");

        try
        {
            File.WriteAllText(local, "new");
            var error = Assert.Throws<SftpException>(() =>
                client.Upload(local, "/target.txt", null, CancellationToken.None, resume: false, overwrite: true));

            Assert.Equal(4, error.Code);
            Assert.Equal("old", File.ReadAllText(stub.RootPath("target.txt")));
            Assert.Single(Directory.EnumerateFiles(stub.RootPath("."), ".talos-resume-*.part"));
            Assert.NotNull(store.Find(TransferTicket.Upload, client.Endpoint, "/target.txt", Path.GetFullPath(local)));
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void NoClobberUploadRequiresLinkExtension()
    {
        using var stub = StubSftp.Start(noLink: true);
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "source.txt");

        try
        {
            File.WriteAllText(local, "new");
            Assert.Throws<NotSupportedException>(() =>
                client.Upload(local, "/target.txt", null, CancellationToken.None, resume: false, overwrite: false));

            Assert.False(File.Exists(stub.RootPath("target.txt")));
            AssertNoRemoteTemp(stub);
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void NoClobberUploadPublishesWithoutOverwriteAndCleansTemp()
    {
        using var stub = StubSftp.Start();
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "source.txt");

        try
        {
            File.WriteAllText(local, "new");
            client.Upload(local, "/target.txt", null, CancellationToken.None, resume: false, overwrite: false);

            Assert.Equal("new", File.ReadAllText(stub.RootPath("target.txt")));
            AssertNoRemoteTemp(stub);
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void NoClobberUploadUsesHardlinkExtensionLikeOpenSsh()
    {
        // OpenSSH 只声明 hardlink@openssh.com(不声明 link@openssh.com),no-clobber 发布得走它。
        using var stub = StubSftp.Start(hardlinkOnly: true);
        using var client = Open(stub);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "source.txt");

        try
        {
            File.WriteAllText(local, "new");
            Assert.Contains("hardlink@openssh.com", client.Extensions);
            Assert.DoesNotContain("link@openssh.com", client.Extensions);
            client.Upload(local, "/target.txt", null, CancellationToken.None, resume: false, overwrite: false);

            Assert.Equal("new", File.ReadAllText(stub.RootPath("target.txt")));
            AssertNoRemoteTemp(stub);
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void ReadFailurePreservesLocalTargetAndCheckpoint()
    {
        using var stub = StubSftp.Start(readFailureAfter: 0);
        stub.WriteFile("remote.txt", "remote-new");
        var store = TransferTicketStore.CreateInMemory();
        using var client = Open(stub, store);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "target.txt");

        try
        {
            File.WriteAllText(local, "local-old");
            var error = Assert.Throws<SftpException>(() => client.Download("/remote.txt", local, null));

            Assert.Equal(4, error.Code);
            Assert.Equal("local-old", File.ReadAllText(local));
            Assert.True(File.Exists(local + ".talos-part"));
            Assert.NotNull(store.Find(TransferTicket.Download, client.Endpoint, "/remote.txt", Path.GetFullPath(local)));
        }
        finally
        {
            TempClean.Delete(directory);
        }
    }

    [ParamikoFact]
    public void PublishFailurePreservesLocalTargetAndCheckpoint()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("remote.txt", "remote-new");
        var store = TransferTicketStore.CreateInMemory();
        using var client = Open(stub, store);
        var directory = TempDirectory();
        var local = Path.Combine(directory, "target.txt");
        File.WriteAllText(local, "local-old");
        // 显式在原子发布边界注入失败,不依赖 Linux 不保证的 FileShare 锁定语义。
        client.PublishLocalFile = (_, _, _) => throw new UnauthorizedAccessException("测试发布失败");

        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => client.Download("/remote.txt", local, null));
            Assert.True(File.Exists(local + ".talos-part"));
            Assert.NotNull(store.Find(TransferTicket.Download, client.Endpoint, "/remote.txt", Path.GetFullPath(local)));
        }
        finally
        {
            Assert.Equal("local-old", File.ReadAllText(local));
            TempClean.Delete(directory);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../escape")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:\\rooted")]
    [InlineData("file:stream")]
    [InlineData("CON.txt")]
    [InlineData("trail.")]
    [InlineData("trail ")]
    [InlineData("a\0b")]
    public void UnsafeEntryNamesFailClosed(string name) =>
        Assert.Throws<ArgumentException>(() => SafePath.ValidateEntryName(name));

    [Theory]
    [InlineData("relative")]
    [InlineData("/../escape")]
    [InlineData("/a\\b")]
    [InlineData("/a\0b")]
    public void UnsafeRemotePathsFailClosed(string path) =>
        Assert.Throws<ArgumentException>(() => SafePath.ValidateRemotePath(path));

    // ---- 远端名字按 POSIX 规则,不套本机 Windows 那一套 ----
    //
    // 【为什么钉这一组】READDIR 一定会回 "." 和 "..",Linux 上还允许
    // backup:2026、report?、CON 这类名字。以前 ReadEntry 拿 ValidateEntryName
    // 校验,遇到 "." 就抛「不安全的文件或目录名」,整个远端目录都列不出来。

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("backup:2026")]
    [InlineData("report?")]
    [InlineData("star*")]
    [InlineData("CON")]
    [InlineData("trail.")]
    [InlineData("trail ")]
    [InlineData("中文名字")]
    public void RemoteEntryNamesFollowPosixRulesOnly(string name) =>
        SafePath.ValidateRemoteEntryName(name);

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("a\0b")]
    public void RemoteEntryNamesStillRejectSeparators(string name) =>
        Assert.Throws<SshException>(() => SafePath.ValidateRemoteEntryName(name));

    [Fact]
    public void RemotePathsAllowPosixNamesButRefuseDotSegments()
    {
        // 远端路径里带冒号/问号的目录名是正经名字,不该被本机规则拦掉。
        Assert.Equal("/data/backup:2026", SafePath.ValidateRemotePath("/data/backup:2026"));

        // 但 "." 与 ".." 作为路径段仍然要拒 —— 那是越界的手法,不是名字。
        Assert.Throws<ArgumentException>(() => SafePath.ValidateRemotePath("/data/../etc"));
        Assert.Throws<ArgumentException>(() => SafePath.ValidateRemotePath("/data/."));
    }

    [Fact]
    public void LocalLandingStillEnforcesWindowsRulesAndSaysWhy()
    {
        Assert.Equal("ok.txt", SafePath.ToLocalName("ok.txt"));

        var error = Assert.Throws<IOException>(() => SafePath.ToLocalName("CON"));
        Assert.Contains("本机不接受这个文件名", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RootCannotBeUsedAsFileTarget() =>
        Assert.Throws<ArgumentException>(() => SafePath.ValidateRemotePath("/"));

    [Fact]
    public void LocalTargetCannotEscapeDownloadRoot()
    {
        var root = TempDirectory();
        var outside = Path.Combine(root, "..", "talos-outside-" + Guid.NewGuid().ToString("N"));
        try
        {
            Assert.Throws<IOException>(() => SafePath.EnsureLocalTarget(root, outside));
            Assert.Throws<IOException>(() => SafePath.EnsureLocalDirectoryTarget(outside, root));
            Assert.False(Directory.Exists(outside));
        }
        finally
        {
            TempClean.Delete(root);
        }
    }

    [Fact]
    public void LocalJunctionIsRejectedInSourceAndTargetChains()
    {
        var temporary = TempDirectory();
        var root = Path.Combine(temporary, "root");
        var outside = Path.Combine(temporary, "outside");
        var junction = Path.Combine(root, "junction");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(outside);
        CreateJunction(junction, outside);

        try
        {
            Assert.Throws<IOException>(() => SafePath.EnsureLocalSourceDirectory(junction));
            Assert.Throws<IOException>(() => SafePath.EnumerateDirectories(root).ToArray());
            Assert.Throws<IOException>(() => SafePath.EnsureLocalTarget(root, Path.Combine(junction, "victim.txt")));
            Assert.False(File.Exists(Path.Combine(outside, "victim.txt")));
        }
        finally
        {
            if (Directory.Exists(junction))
            {
                // junction 只能删链接本身(不能递归),删不掉也不该让测试失败。
                try { Directory.Delete(junction); } catch (Exception) { }
            }
            TempClean.Delete(temporary);
        }
    }

    private static SftpClient Open(StubSftp stub, TransferTicketStore? store = null) =>
        SftpClient.Open(Options(stub).ToConnectOptions(), null, CancellationToken.None,
            store ?? TransferTicketStore.CreateInMemory());

    /// <summary>
    /// 临时目录一律用 TempClean.Delete 收尾:下载失败路径刚写完 .talos-part,
    /// 裸 Directory.Delete 会撞上杀软/索引器的短暂句柄而抛 IOException,
    /// 让测试报出与断言无关的假失败,还会盖掉真正的断言消息。
    /// </summary>
    private static string TempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "talos-sftp-safety-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static void AssertNoRemoteTemp(StubSftp stub)
    {
        Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-edit-*.part"));
        Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-upload-*.part"));
        Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-resume-*.part"));
    }

    private static void AssertNoLocalPart(string directory) =>
        Assert.Empty(Directory.EnumerateFiles(directory, "*.part"));

    private static void CreateJunction(string junction, string target)
    {
        // Windows 用 junction(不需要管理员权限);Unix 用符号链接,两边都被 RejectReparsePoint 看见。
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(junction, target);
            return;
        }

        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.Arguments = $"/c mklink /J \"{junction}\" \"{target}\"";
        using var process = Process.Start(startInfo)!;
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"创建测试 junction 失败:{output}{error}");
    }
}

public class SftpToolIntentTests
{
    [Fact]
    public void WriteIntentComputesUtf8LengthAndSafeSummary()
    {
        var intent = SftpToolIntent.Parse("sftp_write", """
            {"session":" prod ","path":"/tmp/配置.txt","content":"中🙂","overwrite":false}
            """);

        Assert.Equal("prod", intent.Session);
        Assert.Equal(7, intent.ContentByteLength);
        Assert.False(intent.Overwrite);
        Assert.True(intent.IsWrite);
        Assert.Contains("/tmp/配置.txt", intent.Summary, StringComparison.Ordinal);
        Assert.Contains("7 字节", intent.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain("中🙂", intent.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void TransferAndDeleteIntentPreserveSourceTargetAndFlags()
    {
        var upload = SftpToolIntent.Parse("sftp_upload", """
            {"session":"s","local_path":"C:\\a.bin","remote_path":"/a.bin","overwrite":false}
            """);
        var download = SftpToolIntent.Parse("sftp_download", """
            {"session":"s","local_path":"C:\\b.bin","remote_path":"/b.bin"}
            """);
        var delete = SftpToolIntent.Parse("sftp_delete", """
            {"session":"s","path":"/empty","directory":true}
            """);

        Assert.Equal("C:\\a.bin", upload.LocalPath);
        Assert.Equal("/a.bin", upload.RemotePath);
        Assert.False(upload.Overwrite);
        Assert.True(download.Overwrite);
        Assert.True(delete.Directory);
        Assert.Contains("删除目录", delete.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("""{"session":"s"}""")]
    [InlineData("""{"session":"s","path":"/x","content":3}""")]
    [InlineData("""{"session":"s","path":"/x","content":"x","extra":1}""")]
    [InlineData("""{"session":"s","session":"t","path":"/x","content":"x"}""")]
    [InlineData("""{"session":"s","path":"/x","directory":"true"}""")]
    [InlineData("""{"session":"s","path":"/x","content":"x","overwrite":1}""")]
    [InlineData("""{"session":"s","path":"/x\u0000"}""")]
    public void MalformedOrAmbiguousIntentFailsClosed(string arguments)
    {
        var tool = arguments.Contains("content", StringComparison.Ordinal) ? "sftp_write" : "sftp_list";
        Assert.Throws<InvalidOperationException>(() => SftpToolIntent.Parse(tool, arguments));
    }

    [Fact]
    public async Task ExecuteRejectsMalformedJsonBeforeTouchingSessionContext()
    {
        var call = new ToolCall
        {
            Function = new FunctionCall { Name = "sftp_write", Arguments = "{" },
        };

        var result = await SftpTools.ExecuteAsync(call, null!, CancellationToken.None);

        Assert.Contains("操作未执行", result, StringComparison.Ordinal);
    }
}
