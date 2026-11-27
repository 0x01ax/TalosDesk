using System.IO;
using System.Security.Cryptography;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// SFTP 续传:只有 endpoint、规范路径、源 SHA256 与半成品 SHA256 全部匹配才接续。
/// 没有 ticket、ticket 过期或任一项不匹配时安全全量重传,绝不只按长度判断。
/// </summary>
[Collection("KnownHosts")]
public class SftpResumeTests
{
    private static SshOptions Options(StubSftp stub) => new()
    {
        Host = "127.0.0.1",
        Port = stub.Port,
        User = "root",
        Password = StubSftp.Password,
        KnownFingerprint = TestHostKey.Fingerprint,
    };

    /// <summary>跨块边界的确定性内容:70000 字节 > 两个 32KB 块。</summary>
    private static byte[] Payload() => Enumerable.Range(0, 70000).Select(i => (byte)(i % 251)).ToArray();

    private static string TempFile() =>
        Path.Combine(Path.GetTempPath(), "talos-resume-" + Guid.NewGuid().ToString("N") + ".bin");

    private static SftpClient Open(StubSftp stub, TransferTicketStore store) =>
        SftpClient.Open(Options(stub).ToConnectOptions(), null, CancellationToken.None, store);

    private static string Sha256(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static TransferTicket CreateDownloadTicket(SftpClient client, TransferTicketStore store,
        string remotePath, string localPath, byte[] source, int offset, EndpointIdentity? endpoint = null)
    {
        localPath = Path.GetFullPath(localPath);
        var ticket = new TransferTicket(Guid.NewGuid().ToString("N"), TransferTicket.Download,
            endpoint ?? client.Endpoint, remotePath, localPath, localPath + ".talos-part",
            source.Length, Sha256(source), offset, Sha256(source[..offset]), DateTime.UtcNow);
        store.Put(ticket);
        return ticket;
    }

    private static TransferTicket CreateUploadTicket(StubSftp stub, SftpClient client,
        TransferTicketStore store, string remotePath, string localPath, byte[] source, int offset,
        EndpointIdentity? endpoint = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var name = $".talos-resume-{id}.part";
        File.WriteAllBytes(stub.RootPath(name), source[..offset]);
        var ticket = new TransferTicket(id, TransferTicket.Upload, endpoint ?? client.Endpoint,
            remotePath, Path.GetFullPath(localPath), "/" + name, source.Length, Sha256(source),
            offset, Sha256(source[..offset]), DateTime.UtcNow);
        store.Put(ticket);
        return ticket;
    }

    private static void DeleteLocalArtifacts(params string[] paths)
    {
        foreach (var path in paths)
        {
            foreach (var candidate in new[] { path, path + ".talos-part" })
            {
                if (File.Exists(candidate))
                    File.Delete(candidate);
            }
        }
    }

    [ParamikoFact]
    public void StatReportsSizeAndMissingPathReturnsNull()
    {
        using var stub = StubSftp.Start();
        stub.WriteFile("sized.bin", "0123456789");
        stub.MakeDirectory("adir");
        using var client = Open(stub, TransferTicketStore.CreateInMemory());

        var file = client.Stat("/sized.bin");
        Assert.NotNull(file);
        Assert.Equal(10, file!.Size);
        Assert.False(file.IsDirectory);

        var dir = client.Stat("/adir");
        Assert.NotNull(dir);
        Assert.True(dir!.IsDirectory);
        Assert.Null(client.Stat("/not-there.bin"));
    }

    [ParamikoFact]
    public void DownloadResumeFetchesOnlyTheMissingTail()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        WriteRemoteBytes(stub, "big.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local + ".talos-part", full[..30000]);
            using var client = Open(stub, store);
            CreateDownloadTicket(client, store, "/big.bin", local, full, 30000);
            long firstReport = -1;

            // 重复分隔符必须规范化为同一个远端路径,才能命中 ticket。
            client.Download("//big.bin", local, done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.True(firstReport > 30000, $"续传不该从头报进度,首次报告 {firstReport}");
            Assert.False(File.Exists(local + ".talos-part"));
            Assert.Null(store.Find(TransferTicket.Download, client.Endpoint, "/big.bin", Path.GetFullPath(local)));
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void DownloadResumeOnCompleteFileOnlyPublishesCheckpoint()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        WriteRemoteBytes(stub, "done.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllText(local, "old-target");
            File.WriteAllBytes(local + ".talos-part", full);
            using var client = Open(stub, store);
            CreateDownloadTicket(client, store, "/done.bin", local, full, full.Length);
            var reports = new List<long>();

            client.Download("/done.bin", local, reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.Equal(new[] { (long)full.Length }, reports);
            Assert.Null(store.Find(TransferTicket.Download, client.Endpoint, "/done.bin", Path.GetFullPath(local)));
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void DownloadWithoutTicketRestartsFromZero()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        WriteRemoteBytes(stub, "no-ticket.bin", full);
        var local = TempFile();

        try
        {
            File.WriteAllBytes(local + ".talos-part", full[..5000]);
            using var client = Open(stub, TransferTicketStore.CreateInMemory());
            var reports = new List<long>();

            client.Download("/no-ticket.bin", local, reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.Equal(BlockSize, reports[0]);
            Assert.False(File.Exists(local + ".talos-part"));
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void UploadResumeWritesOnlyTheMissingTail()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        stub.WriteFile("half.bin", "old-target");
        var local = TempFile();
        var back = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local, full);
            using var client = Open(stub, store);
            CreateUploadTicket(stub, client, store, "/half.bin", local, full, 30000);
            long firstReport = -1;

            client.Upload(local, "/half.bin", done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            client.Download("/half.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
            Assert.True(firstReport > 30000, $"续传不该从头报进度,首次报告 {firstReport}");
            Assert.Null(store.Find(TransferTicket.Upload, client.Endpoint, "/half.bin", Path.GetFullPath(local)));
            Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-resume-*.part"));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [ParamikoFact]
    public void UploadResumeOnCompletePartialOnlyPublishes()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        stub.WriteFile("whole.bin", "old-target");
        var local = TempFile();
        var back = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local, full);
            using var client = Open(stub, store);
            CreateUploadTicket(stub, client, store, "/whole.bin", local, full, full.Length);
            var reports = new List<long>();

            client.Upload(local, "/whole.bin", reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(new[] { (long)full.Length }, reports);
            client.Download("/whole.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
            Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-resume-*.part"));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [ParamikoFact]
    public void UploadWithoutTicketRestartsFromZero()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        WriteRemoteBytes(stub, "stale.bin", full);
        var local = TempFile();
        var back = TempFile();

        try
        {
            File.WriteAllBytes(local, full[..1000]);
            using var client = Open(stub, TransferTicketStore.CreateInMemory());
            var reports = new List<long>();

            client.Upload(local, "/stale.bin", reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(new[] { 1000L }, reports);
            client.Download("/stale.bin", back, null, CancellationToken.None);
            Assert.Equal(full[..1000], File.ReadAllBytes(back));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [ParamikoFact]
    public void ChangedDownloadSourceInvalidatesTicketEvenWhenLengthMatches()
    {
        using var stub = StubSftp.Start();
        var oldSource = Payload();
        var newSource = oldSource.ToArray();
        newSource[^1] ^= 0xFF;
        WriteRemoteBytes(stub, "changed.bin", newSource);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local + ".talos-part", oldSource[..30000]);
            using var client = Open(stub, store);
            CreateDownloadTicket(client, store, "/changed.bin", local, oldSource, 30000);
            var reports = new List<long>();

            client.Download("/changed.bin", local, reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(newSource, File.ReadAllBytes(local));
            Assert.Equal(BlockSize, reports[0]);
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void CorruptDownloadPartialInvalidatesTicket()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        WriteRemoteBytes(stub, "corrupt.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            var partial = full[..30000];
            partial[100] ^= 0xFF;
            File.WriteAllBytes(local + ".talos-part", partial);
            using var client = Open(stub, store);
            CreateDownloadTicket(client, store, "/corrupt.bin", local, full, 30000);
            var reports = new List<long>();

            client.Download("/corrupt.bin", local, reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.Equal(BlockSize, reports[0]);
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoTheory]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("user")]
    [InlineData("fingerprint")]
    [InlineData("path")]
    public void DownloadTicketBindingMismatchRestarts(string mismatch)
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        WriteRemoteBytes(stub, "bound.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local + ".talos-part", full[..30000]);
            using var client = Open(stub, store);
            var endpoint = mismatch switch
            {
                "host" => client.Endpoint with { Host = "other-host" },
                "port" => client.Endpoint with { Port = client.Endpoint.Port == 22 ? 2222 : 22 },
                "user" => client.Endpoint with { User = "other" },
                "fingerprint" => client.Endpoint with { HostKeyFingerprint = "SHA256:different" },
                _ => client.Endpoint,
            };
            var remotePath = mismatch == "path" ? "/other.bin" : "/bound.bin";
            CreateDownloadTicket(client, store, remotePath, local, full, 30000, endpoint);
            var reports = new List<long>();

            client.Download("/bound.bin", local, reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.Equal(BlockSize, reports[0]);
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoTheory]
    [InlineData("host")]
    [InlineData("port")]
    [InlineData("user")]
    [InlineData("fingerprint")]
    [InlineData("path")]
    public void UploadTicketBindingMismatchRestarts(string mismatch)
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        stub.WriteFile("bound-upload.bin", "old-target");
        var local = TempFile();
        var back = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local, full);
            using var client = Open(stub, store);
            var endpoint = mismatch switch
            {
                "host" => client.Endpoint with { Host = "other-host" },
                "port" => client.Endpoint with { Port = client.Endpoint.Port == 22 ? 2222 : 22 },
                "user" => client.Endpoint with { User = "other" },
                "fingerprint" => client.Endpoint with { HostKeyFingerprint = "SHA256:different" },
                _ => client.Endpoint,
            };
            var remotePath = mismatch == "path" ? "/other-upload.bin" : "/bound-upload.bin";
            CreateUploadTicket(stub, client, store, remotePath, local, full, 30000, endpoint);
            var reports = new List<long>();

            client.Upload(local, "/bound-upload.bin", reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(BlockSize, reports[0]);
            client.Download("/bound-upload.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [ParamikoFact]
    public void CorruptUploadPartialInvalidatesTicket()
    {
        using var stub = StubSftp.Start();
        var full = Payload();
        stub.WriteFile("corrupt-upload.bin", "old-target");
        var local = TempFile();
        var back = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local, full);
            using var client = Open(stub, store);
            var ticket = CreateUploadTicket(stub, client, store, "/corrupt-upload.bin", local, full, 30000);
            var partial = stub.RootPath(Path.GetFileName(ticket.PartialPath));
            var corrupt = File.ReadAllBytes(partial);
            corrupt[100] ^= 0xFF;
            File.WriteAllBytes(partial, corrupt);
            var reports = new List<long>();

            client.Upload(local, "/corrupt-upload.bin", reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(BlockSize, reports[0]);
            client.Download("/corrupt-upload.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
            Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-resume-*.part"));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [ParamikoFact]
    public void ChangedUploadSourceInvalidatesTicketEvenWhenLengthMatches()
    {
        using var stub = StubSftp.Start();
        var oldSource = Payload();
        var newSource = oldSource.ToArray();
        newSource[^1] ^= 0xFF;
        stub.WriteFile("changed-upload.bin", "old-target");
        var local = TempFile();
        var back = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local, oldSource);
            using var client = Open(stub, store);
            CreateUploadTicket(stub, client, store, "/changed-upload.bin", local, oldSource, 30000);
            File.WriteAllBytes(local, newSource);
            var reports = new List<long>();

            client.Upload(local, "/changed-upload.bin", reports.Add, CancellationToken.None, resume: true);

            Assert.Equal(BlockSize, reports[0]);
            client.Download("/changed-upload.bin", back, null, CancellationToken.None);
            Assert.Equal(newSource, File.ReadAllBytes(back));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [ParamikoFact]
    public void ResumeWithoutCheckFileExtensionStreamsStrongHashes()
    {
        using var stub = StubSftp.Start(noHash: true);
        var full = Payload();
        WriteRemoteBytes(stub, "stream-hash.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local + ".talos-part", full[..30000]);
            using var client = Open(stub, store);
            Assert.False(client.Extensions.Contains("check-file"));
            CreateDownloadTicket(client, store, "/stream-hash.bin", local, full, 30000);
            long firstReport = -1;

            client.Download("/stream-hash.bin", local, done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.True(firstReport > 30000);
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void ResumeWhenAdvertisedCheckFileIsUnsupportedStreamsStrongHashes()
    {
        using var stub = StubSftp.Start(hashUnsupported: true);
        var full = Payload();
        WriteRemoteBytes(stub, "runtime-fallback.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local + ".talos-part", full[..30000]);
            using var client = Open(stub, store);
            Assert.Contains("check-file", client.Extensions);
            CreateDownloadTicket(client, store, "/runtime-fallback.bin", local, full, 30000);
            long firstReport = -1;

            client.Download("/runtime-fallback.bin", local, done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.True(firstReport > 30000);
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void FailedDownloadKeepsCheckpointAndCanResume()
    {
        using var stub = StubSftp.Start(readFailureAfter: 2);
        var full = Payload();
        WriteRemoteBytes(stub, "interrupted.bin", full);
        var local = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllText(local, "old-target");
            using var client = Open(stub, store);
            Assert.Throws<SftpException>(() =>
                client.Download("/interrupted.bin", local, null, CancellationToken.None));

            Assert.Equal("old-target", File.ReadAllText(local));
            Assert.Equal(2 * BlockSize, new FileInfo(local + ".talos-part").Length);
            var checkpoint = store.Find(TransferTicket.Download, client.Endpoint,
                "/interrupted.bin", Path.GetFullPath(local));
            Assert.NotNull(checkpoint);
            Assert.Equal(2 * BlockSize, checkpoint.Offset);
            Assert.Null(checkpoint.SourceSha256);

            long firstReport = -1;
            client.Download("/interrupted.bin", local, done => { if (firstReport < 0) firstReport = done; },
                CancellationToken.None, resume: true);

            Assert.Equal(full, File.ReadAllBytes(local));
            Assert.True(firstReport > 2 * BlockSize);
            Assert.Null(store.Find(TransferTicket.Download, client.Endpoint,
                "/interrupted.bin", Path.GetFullPath(local)));
        }
        finally
        {
            DeleteLocalArtifacts(local);
        }
    }

    [ParamikoFact]
    public void FailedUploadKeepsCheckpointAndCanResume()
    {
        using var stub = StubSftp.Start(writeFailureAfter: 2);
        var full = Payload();
        stub.WriteFile("interrupted-upload.bin", "old-target");
        var local = TempFile();
        var back = TempFile();
        var store = TransferTicketStore.CreateInMemory();

        try
        {
            File.WriteAllBytes(local, full);
            using var client = Open(stub, store);
            Assert.Throws<SftpException>(() =>
                client.Upload(local, "/interrupted-upload.bin", null, CancellationToken.None));

            Assert.Equal("old-target", File.ReadAllText(stub.RootPath("interrupted-upload.bin")));
            var checkpoint = store.Find(TransferTicket.Upload, client.Endpoint,
                "/interrupted-upload.bin", Path.GetFullPath(local));
            Assert.NotNull(checkpoint);
            Assert.Equal(2 * BlockSize, checkpoint.Offset);
            Assert.Equal(Sha256(full), checkpoint.SourceSha256);
            Assert.Equal(2 * BlockSize, new FileInfo(stub.RootPath(Path.GetFileName(checkpoint.PartialPath))).Length);

            long firstReport = -1;
            client.Upload(local, "/interrupted-upload.bin",
                done => { if (firstReport < 0) firstReport = done; }, CancellationToken.None, resume: true);

            Assert.True(firstReport > 2 * BlockSize);
            client.Download("/interrupted-upload.bin", back, null, CancellationToken.None);
            Assert.Equal(full, File.ReadAllBytes(back));
            Assert.Empty(Directory.EnumerateFiles(stub.RootPath("."), ".talos-resume-*.part"));
        }
        finally
        {
            DeleteLocalArtifacts(local, back);
        }
    }

    [Fact]
    public void TicketStoreRejectsNonCanonicalAndTamperedPaths()
    {
        var store = TransferTicketStore.CreateInMemory();
        var endpoint = new EndpointIdentity("127.0.0.1", 22, "root", "SHA256:test");
        var local = Path.GetFullPath(TempFile());
        var id = Guid.NewGuid().ToString("N");
        var valid = new TransferTicket(id, TransferTicket.Download, endpoint, "/file.bin", local,
            local + ".talos-part", 10, Sha256(new byte[10]), 0,
            "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855", DateTime.UtcNow);
        store.Put(valid);

        store.Put(valid with { Id = Guid.NewGuid().ToString("N"), RemotePath = "//file.bin" });
        store.Put(valid with { Id = Guid.NewGuid().ToString("N"), PartialPath = local + ".other" });
        store.Put(valid with { Id = Guid.NewGuid().ToString("N"), Offset = 11 });
        store.Put(valid with { Id = Guid.NewGuid().ToString("N"), PartialSha256 = "not-a-hash" });

        Assert.Single(store.Tickets);
        Assert.Same(valid, store.Find(TransferTicket.Download, endpoint, "/file.bin", local));
        DeleteLocalArtifacts(local);
    }

    [Fact]
    public void TicketStoreKeepsOnlyTheNewest256Checkpoints()
    {
        var store = TransferTicketStore.CreateInMemory();
        var endpoint = new EndpointIdentity("127.0.0.1", 22, "root", "SHA256:test");
        var local = Path.GetFullPath(TempFile());

        for (var i = 0; i < 257; i++)
        {
            var ticket = new TransferTicket(Guid.NewGuid().ToString("N"), TransferTicket.Download,
                endpoint, $"/file-{i}.bin", local, local + ".talos-part", 0, Sha256(Array.Empty<byte>()),
                0, Sha256(Array.Empty<byte>()), DateTime.UtcNow.AddSeconds(i));
            store.Put(ticket);
        }

        Assert.Equal(256, store.Tickets.Count);
        Assert.Null(store.Find(TransferTicket.Download, endpoint, "/file-0.bin", local));
        DeleteLocalArtifacts(local);
    }

    [Fact]
    public void TransferRecordCanCarryTicketIdWithoutBreakingLegacyFactory()
    {
        var legacy = TransferRecord.Create("legacy", "下载");
        var bound = TransferRecord.Create("bound", "下载", 100, "ticket-id");

        Assert.Equal("", legacy.TicketId);
        Assert.Equal("ticket-id", bound.TicketId);
    }

    private const int BlockSize = 32 * 1024;

    /// <summary>二进制内容直接落到假服务端根目录。</summary>
    private static void WriteRemoteBytes(StubSftp stub, string name, byte[] bytes) =>
        File.WriteAllBytes(stub.RootPath(name), bytes);
}
