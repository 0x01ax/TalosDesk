using System.Buffers.Binary;
using System.IO;
using System.Reflection;
using System.Text;
using TalosDesk.Net;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 不依赖外部进程的 SSH 协议与连接层健壮性回归测试:
/// 断链原因透传、EXT_INFO 消费、重协商在途报文暂存回放、远端 CLOSE 后释放底层资源与 HostLink、
/// 畸形报文只断链不逃逸后台线程异常、窗口饱和扣减、通道号核对、PK_OK 校验与 OTP 防误填。
/// </summary>
public class SshRobustnessTests
{
    private const uint LocalWindowSize = 2 * 1024 * 1024;

    [Fact]
    public void ReadMessageSurfacesDisconnectReason()
    {
        using var stream = new DuplexStream();
        using var transport = new SshTransport(stream);
        stream.Feed(Frame(new SshWriter().Byte(1).UInt32(11).String("disk full bye").String("").ToArray()));

        var ex = Assert.Throws<SshException>(() => transport.ReadMessage());
        Assert.Contains("disk full bye", ex.Message);
        Assert.Contains("11", ex.Message);
    }

    [Fact]
    public void ReadMessageConsumesExtInfoAndDoesNotLeakItToCaller()
    {
        using var stream = new DuplexStream();
        using var transport = new SshTransport(stream);
        stream.Feed(Frame(new SshWriter()
            .Byte(7).UInt32(1).String("server-sig-algs").String("rsa-sha2-512,rsa-sha2-256").ToArray()));
        stream.Feed(Frame(new SshWriter().Byte(52).ToArray()));

        var message = transport.ReadMessage();

        Assert.Equal(52, message[0]);
        Assert.NotNull(transport.ServerSigAlgs);
        Assert.Equal(new[] { "rsa-sha2-512", "rsa-sha2-256" }, transport.ServerSigAlgs);
    }

    [Fact]
    public void RekeyDefersInflightChannelMessagesAndReplaysThem()
    {
        using var stream = new DuplexStream();
        using var transport = new SshTransport(stream);
        var inflightData = new SshWriter().Byte(94).UInt32(1).String("inflight-payload").ToArray();
        var inflightAdjust = new SshWriter().Byte(93).UInt32(1).UInt32(4096).ToArray();
        stream.Feed(
            Frame(inflightData),
            Frame(inflightAdjust),
            Frame(new SshWriter().Byte(31).String("dummy-kex-reply").ToArray()));

        var reply = (byte[])Invoke(transport, "ReadKexPacket", 31, "KEX_REPLY", true, CancellationToken.None)!;
        Assert.Equal(31, reply[0]);

        var first = transport.ReadMessage();
        var second = transport.ReadMessage();
        Assert.Equal(94, first[0]);
        Assert.Equal("inflight-payload", Encoding.UTF8.GetString(new SshReader(first, 1 + 4).String()));
        Assert.Equal(93, second[0]);
    }

    [Fact]
    public void StrictKexRejectsInflightChannelDataDuringRekey()
    {
        using var stream = new DuplexStream();
        using var transport = new SshTransport(stream);
        typeof(SshTransport).GetField("_strictKex", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(transport, true);
        stream.Feed(
            Frame(new SshWriter().Byte(94).UInt32(1).String("forbidden").ToArray()),
            Frame(new SshWriter().Byte(31).ToArray()));

        var ex = Assert.Throws<TargetInvocationException>(() =>
            Invoke(transport, "ReadKexPacket", 31, "KEX_REPLY", true, CancellationToken.None));
        Assert.IsType<SshException>(ex.InnerException);
    }

    [Fact]
    public async Task RemoteCloseReleasesTransportAndHostLinkExactlyOnce()
    {
        using var stream = new DuplexStream();
        var transport = new SshTransport(stream);
        var owner = new CountingDisposable();
        var link = new HostLink(stream, "test", owner);
        var closed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var connection = NewConnection(link, transport, _ => { });
        connection.Closed += code => closed.TrySetResult(code);
        connection.Start();

        // 远端发来本通道(recipient=1)的 CHANNEL_CLOSE(97)。
        stream.Feed(Frame(new SshWriter().Byte(97).UInt32(1).ToArray()));

        Assert.True(await closed.Task.WaitAsync(TimeSpan.FromSeconds(5)) == -1);
        await SpinUntilAsync(() => owner.DisposeCount == 1 && stream.Disposed, TimeSpan.FromSeconds(5));

        connection.Dispose();
        connection.Dispose();
        Assert.Equal(1, owner.DisposeCount);
        Assert.True(stream.Disposed);
    }

    [Fact]
    public async Task MalformedChannelDataClosesCleanlyWithoutEscapingReadThread()
    {
        using var stream = new DuplexStream();
        var transport = new SshTransport(stream);
        var owner = new CountingDisposable();
        var link = new HostLink(stream, "test", owner);
        var closed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var connection = NewConnection(link, transport, _ => { });
        connection.Closed += code => closed.TrySetResult(code);
        connection.Start();

        // string 长度声称 50000 字节,但报文里只有几个字节 → SshReader 抛 InvalidDataException(非 IOException)。
        stream.Feed(Frame(new SshWriter().Byte(94).UInt32(1).UInt32(50000).ToArray()));

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await SpinUntilAsync(() => owner.DisposeCount == 1 && stream.Disposed, TimeSpan.FromSeconds(5));
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public void ChannelMessagesValidateRecipientAndUnknownRequestsFail()
    {
        using var stream = new DuplexStream();
        using var transport = new SshTransport(stream);
        var output = new List<byte[]>();
        using var connection = NewConnection(new HostLink(stream, "test"), transport, data => output.Add(data));
        SetField(connection, "_channelOpen", true);
        SetField(connection, "_remoteChannel", 9u);

        Invoke(connection, "HandleSessionMessage",
            new SshWriter().Byte(94).UInt32(2).String("wrong-channel").ToArray());
        Assert.Empty(output);

        Invoke(connection, "HandleSessionMessage",
            new SshWriter().Byte(94).UInt32(1).String("right-channel").ToArray());
        Assert.Single(output);
        Assert.Equal("right-channel", Encoding.UTF8.GetString(output[0]));

        Invoke(connection, "HandleSessionMessage",
            new SshWriter().Byte(98).UInt32(1).String("unsupported-request").Bool(true).ToArray());
        var written = WrittenPayloads(stream.Written);
        Assert.Contains(written, p => p[0] == 100 && new SshReader(p, 1).UInt32() == 9u);

        Invoke(connection, "HandleSessionMessage",
            new SshWriter().Byte(98).UInt32(1).String("exit-status").Bool(false).UInt32(3).ToArray());
        Assert.Equal(3, GetField<int>(connection, "_exitCode"));
    }

    [Fact]
    public void ConsumeWindowSaturatesInsteadOfUnderflowing()
    {
        using var stream = new DuplexStream();
        using var transport = new SshTransport(stream);
        using var connection = NewConnection(new HostLink(stream, "test"), transport, _ => { });
        SetField(connection, "_remoteChannel", 0u);
        SetField(connection, "_localWindowLeft", 50u);

        Invoke(connection, "ConsumeWindow", 100000);

        Assert.Equal(LocalWindowSize, GetField<uint>(connection, "_localWindowLeft"));
    }

    [Fact]
    public void AnswerPromptsFillsPasswordButRefusesOtpPrompt()
    {
        // 纯密码提示:正常回填。
        using (var stream = new DuplexStream())
        using (var transport = new SshTransport(stream))
        {
            var message = new SshWriter().Byte(60).String("login").String("").String("")
                .UInt32(1).String("Password:").Bool(false).ToArray();
            InvokeStatic("AnswerPrompts", transport, message, "s3cr3t-pw", (Action<byte[]>)(_ => { }), CancellationToken.None);
            var reply = Assert.Single(WrittenPayloads(stream.Written));
            Assert.Equal(61, reply[0]);
            var reader = new SshReader(reply, 1);
            Assert.Equal(1u, reader.UInt32());
            Assert.Equal("s3cr3t-pw", reader.Text());
        }

        // 密码 + 回显的 OTP 提示:必须明确报错,绝不能把账户密码填进 OTP 框。
        using (var stream = new DuplexStream())
        using (var transport = new SshTransport(stream))
        {
            var message = new SshWriter().Byte(60).String("2FA").String("").String("")
                .UInt32(2)
                .String("Password:").Bool(false)
                .String("Verification code:").Bool(true)
                .ToArray();
            var ex = Assert.Throws<TargetInvocationException>(() =>
                InvokeStatic("AnswerPrompts", transport, message, "account-password", (Action<byte[]>)(_ => { }), CancellationToken.None));
            var inner = Assert.IsType<SshException>(ex.InnerException);
            Assert.Contains("Verification code", inner.Message);
            Assert.Empty(WrittenPayloads(stream.Written));
        }
    }

    [Fact]
    public void TryPublicKeyValidatesPkOkEchoBeforeSigning()
    {
        var blob = new SshWriter().String("ssh-rsa").UInt32(65537).String(new byte[32]).ToArray();
        var otherBlob = new SshWriter().String("ssh-rsa").UInt32(65537).String(new byte[] { 1 }).ToArray();
        var key = new FakeSigningKey(blob);

        // 回显 blob 不一致:只发探测,不发带签名请求。
        using (var stream = new DuplexStream())
        using (var transport = new SshTransport(stream))
        {
            stream.Feed(Frame(new SshWriter().Byte(60).String("rsa-sha2-256").String(otherBlob).ToArray()));
            var ok = (bool)InvokeStatic("TryPublicKey", transport, "root", key, (Action<byte[]>)(_ => { }), null!, CancellationToken.None)!;
            Assert.False(ok);
            Assert.Single(WrittenPayloads(stream.Written));
        }

        // 算法名回显为底层 ssh-rsa 且 blob 一致时也允许继续,签名完成后认证通过。
        using (var stream = new DuplexStream())
        using (var transport = new SshTransport(stream))
        {
            stream.Feed(
                Frame(new SshWriter().Byte(60).String("ssh-rsa").String(blob).ToArray()),
                Frame(new SshWriter().Byte(52).ToArray()));
            var ok = (bool)InvokeStatic("TryPublicKey", transport, "root", key, (Action<byte[]>)(_ => { }), null!, CancellationToken.None)!;
            Assert.True(ok);
            var sent = WrittenPayloads(stream.Written);
            Assert.Equal(2, sent.Count);
            Assert.Equal(50, sent[1][0]);
        }
    }

    [Fact]
    public void PasswordRejectedWithRemainingPublicKeyFallsBackToDefaultKeyAndAuthenticates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "talos-fallback-ok-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevAuthSock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        try
        {
            var keyPath = Path.Combine(tempDir, "id_rsa");
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
                File.WriteAllText(keyPath, rsa.ExportRSAPrivateKeyPem());
            var key = SshPrivateKey.Load(keyPath, "");

            using var stream = new DuplexStream();
            using var transport = new SshTransport(stream);
            stream.Feed(
                Frame(new SshWriter().Byte(6).String("ssh-userauth").ToArray()),
                AuthFailure("publickey,password"),
                AuthFailure("publickey,password"),
                Frame(new SshWriter().Byte(60).String(key.Algorithm).String(key.PublicBlob).ToArray()),
                Frame(new SshWriter().Byte(52).ToArray()));

            // SSH_AUTH_SOCK 指向不存在的 socket,保证测试只验证默认密钥分支而不依赖本机真实 agent。
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", Path.Combine(tempDir, "no-agent.sock"));
            SshConnection.Authenticate(transport, new SshConnectOptions
            {
                Host = "192.0.2.10",
                User = "admin",
                Password = "typed-password",
            }, _ => { }, null, CancellationToken.None, tempDir);

            // 标准两步公钥流程:不带签名探测(false)拿到 PK_OK 后再发带签名请求(true)。
            Assert.Equal(new[] { "none", "password", "publickey", "publickey" }, SentAuthMethods(stream));
            var pkSignatureFlags = new List<bool>();
            foreach (var payload in WrittenPayloads(stream.Written))
            {
                if (payload[0] != 50)
                    continue;
                var r = new SshReader(payload, 1);
                r.Text();
                r.Text();
                if (r.Text() == "publickey")
                    pkSignatureFlags.Add(r.Bool());
            }
            Assert.Equal(new[] { false, true }, pkSignatureFlags);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", prevAuthSock);
            try { Directory.Delete(tempDir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void PasswordAcceptedDoesNotSendFallbackPublicKeyProbes()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "talos-fallback-skip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevAuthSock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        try
        {
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
                File.WriteAllText(Path.Combine(tempDir, "id_rsa"), rsa.ExportRSAPrivateKeyPem());

            using var stream = new DuplexStream();
            using var transport = new SshTransport(stream);
            stream.Feed(
                Frame(new SshWriter().Byte(6).String("ssh-userauth").ToArray()),
                AuthFailure("publickey,password"),
                Frame(new SshWriter().Byte(52).ToArray()));

            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", Path.Combine(tempDir, "no-agent.sock"));
            SshConnection.Authenticate(transport, new SshConnectOptions
            {
                Host = "192.0.2.10",
                User = "admin",
                Password = "typed-password",
            }, _ => { }, null, CancellationToken.None, tempDir);

            Assert.Equal(new[] { "none", "password" }, SentAuthMethods(stream));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", prevAuthSock);
            try { Directory.Delete(tempDir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void PasswordAndDefaultPublicKeyBothRejectedKeepsOriginalFailureMessage()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "talos-fallback-rej-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevAuthSock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        try
        {
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
                File.WriteAllText(Path.Combine(tempDir, "id_rsa"), rsa.ExportRSAPrivateKeyPem());

            using var stream = new DuplexStream();
            using var transport = new SshTransport(stream);
            stream.Feed(
                Frame(new SshWriter().Byte(6).String("ssh-userauth").ToArray()),
                AuthFailure("publickey,password"),
                AuthFailure("publickey,password"),
                AuthFailure("publickey,password"));

            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", Path.Combine(tempDir, "no-agent.sock"));
            var ex = Assert.Throws<SshException>(() => SshConnection.Authenticate(transport, new SshConnectOptions
            {
                Host = "192.0.2.10",
                User = "admin",
                Password = "wrong-password",
            }, _ => { }, null, CancellationToken.None, tempDir));

            Assert.Equal("认证失败,服务端可接受的方式: publickey, password", ex.Message);
            Assert.Equal(new[] { "none", "password", "publickey" }, SentAuthMethods(stream));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", prevAuthSock);
            try { Directory.Delete(tempDir, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void PassphraseProtectedDefaultKeyIsSkippedWithoutSendingItsPublicKeyRequest()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "talos-fallback-enc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var prevAuthSock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        try
        {
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            {
                var pem = rsa.ExportEncryptedPkcs8PrivateKeyPem(
                    "key-secret",
                    new System.Security.Cryptography.PbeParameters(
                        System.Security.Cryptography.PbeEncryptionAlgorithm.Aes256Cbc,
                        System.Security.Cryptography.HashAlgorithmName.SHA256, 10_000));
                File.WriteAllText(Path.Combine(tempDir, "id_rsa"), pem);
            }

            using var stream = new DuplexStream();
            using var transport = new SshTransport(stream);
            stream.Feed(
                Frame(new SshWriter().Byte(6).String("ssh-userauth").ToArray()),
                AuthFailure("publickey,password"),
                AuthFailure("publickey,password"));

            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", Path.Combine(tempDir, "no-agent.sock"));
            var ex = Assert.Throws<SshException>(() => SshConnection.Authenticate(transport, new SshConnectOptions
            {
                Host = "192.0.2.10",
                User = "admin",
                Password = "typed-password",
            }, _ => { }, null, CancellationToken.None, tempDir));

            Assert.Equal("认证失败,服务端可接受的方式: publickey, password", ex.Message);
            Assert.Equal(new[] { "none", "password" }, SentAuthMethods(stream));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", prevAuthSock);
            try { Directory.Delete(tempDir, true); } catch (Exception) { }
        }
    }

    // ---- helpers ----

    private static byte[] AuthFailure(string methods) =>
        Frame(new SshWriter().Byte(51).String(methods).Bool(false).ToArray());

    private static List<string> SentAuthMethods(DuplexStream stream)
    {
        var methods = new List<string>();
        foreach (var payload in WrittenPayloads(stream.Written))
        {
            if (payload[0] != 50)
                continue;
            var reader = new SshReader(payload, 1);
            reader.Text();
            reader.Text();
            methods.Add(reader.Text());
        }
        return methods;
    }

    private static SshConnection NewConnection(HostLink link, SshTransport transport, Action<byte[]> output)
    {
        var ctor = typeof(SshConnection).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            new[] { typeof(HostLink), typeof(SshTransport), typeof(Action<byte[]>), typeof(Action<string>), typeof(TimeSpan) },
            null)!;
        return (SshConnection)ctor.Invoke(new object?[] { link, transport, output, null, TimeSpan.Zero });
    }

    private static object? Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, args);

    private static object? InvokeStatic(string name, params object?[] args) =>
        typeof(SshConnection).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, args);

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static T GetField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static byte[] Frame(byte[] payload)
    {
        var padding = 8 - (payload.Length + 5) % 8;
        if (padding < 4)
            padding += 8;
        var length = payload.Length + padding + 1;
        var packet = new byte[4 + length];
        BinaryPrimitives.WriteUInt32BigEndian(packet, (uint)length);
        packet[4] = (byte)padding;
        Buffer.BlockCopy(payload, 0, packet, 5, payload.Length);
        return packet;
    }

    private static List<byte[]> WrittenPayloads(byte[] data)
    {
        var result = new List<byte[]>();
        var offset = 0;
        while (offset + 5 <= data.Length)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset, 4));
            if (length < 1 || offset + 4 + length > data.Length)
                break;
            var payload = new byte[length - 1 - data[offset + 4]];
            Buffer.BlockCopy(data, offset + 5, payload, 0, payload.Length);
            result.Add(payload);
            offset += 4 + length;
        }
        return result;
    }

    private static async Task SpinUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("条件在超时时间内未满足");
                return;
            }
            await Task.Delay(20);
        }
    }

    private sealed class CountingDisposable : IDisposable
    {
        private int _count;
        public int DisposeCount => Volatile.Read(ref _count);
        public void Dispose() => Interlocked.Increment(ref _count);
    }

    private sealed class FakeSigningKey(byte[] publicBlob) : ISshSigningKey
    {
        public string Algorithm => "rsa-sha2-256";
        public string Summary => "fake-rsa";
        public byte[] PublicBlob => publicBlob;
        public byte[] Sign(byte[] data) => new SshWriter().String("rsa-sha2-256").String(new byte[64]).ToArray();
    }

    /// <summary>读写分离的内存流:写入记录到独立缓冲,读取阻塞等待 Feed 投递字节。</summary>
    private sealed class DuplexStream : Stream
    {
        private readonly object _sync = new();
        private readonly Queue<byte> _incoming = new();
        private readonly MemoryStream _outgoing = new();
        private bool _disposed;

        public bool Disposed
        {
            get { lock (_sync) return _disposed; }
        }

        public byte[] Written
        {
            get { lock (_sync) return _outgoing.ToArray(); }
        }

        public void Feed(params byte[][] packets)
        {
            lock (_sync)
            {
                foreach (var packet in packets)
                    foreach (var b in packet)
                        _incoming.Enqueue(b);
                Monitor.PulseAll(_sync);
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            lock (_sync)
            {
                while (_incoming.Count == 0 && !_disposed)
                    Monitor.Wait(_sync);
                if (_incoming.Count == 0)
                    return 0;

                var n = Math.Min(count, _incoming.Count);
                for (var i = 0; i < n; i++)
                    buffer[offset + i] = _incoming.Dequeue();
                return n;
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_sync)
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(DuplexStream));
                _outgoing.Write(buffer, offset, count);
            }
        }

        protected override void Dispose(bool disposing)
        {
            lock (_sync)
            {
                _disposed = true;
                Monitor.PulseAll(_sync);
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
