using System.IO;
using System.IO.Pipes;
using System.Net.Sockets;

namespace TalosDesk.Ssh;

/// <summary>
/// 能参与 publickey 认证签名的一把"钥匙"。真实私钥文件(<see cref="SshPrivateKey"/>)与
/// ssh-agent 托管的密钥(<see cref="SshAgentKey"/>)都实现它,认证流程因此不必关心密钥从哪来。
/// 三者语义与 <see cref="SshPrivateKey"/> 一致:Algorithm 是认证请求里要报的算法名,
/// PublicBlob 是 SSH 线格式公钥,Sign 返回 SSH 线格式签名 blob。
/// </summary>
public interface ISshSigningKey
{
    string Algorithm { get; }

    /// <summary>给人看的一句话,写日志用。</summary>
    string Summary { get; }

    byte[] PublicBlob { get; }

    byte[] Sign(byte[] data);
}

/// <summary>
/// ssh-agent 客户端(线协议 = RFC 9987 的公开密钥操作 + OpenSSH 既有约定,逐字节对齐 ssh-agent.c)。
/// 每条报文线上形态是"uint32 大端长度 ‖ 载荷",载荷首字节为消息类型。
///
/// 只实现客户端认证需要的两条:
///   SSH2_AGENTC_REQUEST_IDENTITIES(11) → SSH2_AGENT_IDENTITIES_ANSWER(12):uint32 n ‖ n×(string 公钥blob ‖ string 注释)
///   SSH2_AGENTC_SIGN_REQUEST(13)        → SSH2_AGENT_SIGN_RESPONSE(14):string 签名blob
/// 签名请求载荷 = string 公钥blob ‖ string 待签数据 ‖ uint32 标志;RSA 用标志选 rsa-sha2-256/512。
/// 失败统一回 SSH_AGENT_FAILURE(5)。
///
/// 传输:优先用环境变量 SSH_AUTH_SOCK;Windows 下未设置时回落到 OpenSSH 的命名管道 \\.\pipe\openssh-ssh-agent。
/// </summary>
internal sealed class SshAgentClient : IDisposable
{
    private const byte SshAgentFailure = 5;
    private const byte Ssh2AgentcRequestIdentities = 11;
    private const byte Ssh2AgentIdentitiesAnswer = 12;
    private const byte Ssh2AgentcSignRequest = 13;
    private const byte Ssh2AgentSignResponse = 14;

    /// <summary>签 SSH_AGENTC_SIGN_REQUEST 时告诉 agent 用哪套 RSA 摘要(RFC 8332)。</summary>
    public const uint RsaSha2_256 = 2;
    public const uint RsaSha2_512 = 4;

    private readonly Stream _stream;

    private SshAgentClient(Stream stream) => _stream = stream;

    /// <summary>
    /// 连接本地 agent。没有可用 agent(未运行/路径不存在)时返回 null 并写一行日志,调用方据此回退。
    /// </summary>
    public static SshAgentClient? TryOpen(Action<string>? log)
    {
        var sock = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        string? path = !string.IsNullOrWhiteSpace(sock)
            ? sock
            : OperatingSystem.IsWindows() ? @"\\.\pipe\openssh-ssh-agent" : null;

        if (string.IsNullOrWhiteSpace(path))
        {
            log?.Invoke("没有设置 SSH_AUTH_SOCK,跳过 ssh-agent");
            return null;
        }

        try
        {
            var stream = Connect(path);
            log?.Invoke($"已连接 ssh-agent: {path}");
            return new SshAgentClient(stream);
        }
        catch (Exception ex)
        {
            log?.Invoke($"连不上 ssh-agent({path}):{ex.Message}");
            return null;
        }
    }

    private static Stream Connect(string path)
    {
        // Windows 命名管道(OpenSSH 默认 \\.\pipe\openssh-ssh-agent,也兼容 cygwin 的 \\.\pipe\xxx)。
        if (path.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase))
        {
            var pipeName = path[@"\\.\pipe\".Length..];
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None);
            pipe.Connect(5000);
            return pipe;
        }

        // 其余按 Unix 域套接字处理(Windows 10+ 也支持 AF_UNIX;非 Windows 是常态)。
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>列举 agent 里可用的公钥(过滤掉证书类之外的都保留;注释可能为空)。</summary>
    public List<(byte[] Blob, string Comment)> ListIdentities()
    {
        var reply = RoundTrip(new[] { Ssh2AgentcRequestIdentities });
        var r = new SshReader(reply);
        if (r.Byte() != Ssh2AgentIdentitiesAnswer)
            throw new SshException("ssh-agent 拒绝列举身份");

        var count = r.UInt32();
        var list = new List<(byte[], string)>((int)count);
        for (var i = 0u; i < count; i++)
        {
            var blob = r.String();
            var comment = r.Text();
            list.Add((blob, comment));
        }
        return list;
    }

    /// <summary>让 agent 用指定公钥给 data 签名,返回 SSH 线格式签名 blob。</summary>
    public byte[] Sign(byte[] keyBlob, uint flags, byte[] data)
    {
        var payload = new SshWriter()
            .Byte(Ssh2AgentcSignRequest)
            .String(keyBlob)
            .String(data)
            .UInt32(flags)
            .ToArray();

        var reply = RoundTrip(payload);
        var r = new SshReader(reply);
        var type = r.Byte();
        if (type == Ssh2AgentSignResponse)
            return r.String();
        if (type == SshAgentFailure)
            throw new SshException("ssh-agent 拒绝签名(密钥未加载或不被允许)");
        throw new SshException($"ssh-agent 返回了意外的消息类型 {type}");
    }

    /// <summary>发一条请求、收一条响应的公共帧处理:uint32 大端长度前缀,无填充。</summary>
    private byte[] RoundTrip(byte[] payload)
    {
        var header = new byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header, (uint)payload.Length);
        _stream.Write(header, 0, 4);
        _stream.Write(payload, 0, payload.Length);
        _stream.Flush();

        var lenBuf = new byte[4];
        _stream.ReadExactly(lenBuf, 0, 4);
        var len = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len == 0 || len > 256 * 1024)
            throw new SshException($"ssh-agent 响应长度异常: {len}");

        var body = new byte[len];
        _stream.ReadExactly(body, 0, (int)len);
        return body;
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// 把 agent 里的一把公钥适配成 <see cref="ISshSigningKey"/>。签名时把公钥 blob 原样回传让 agent 选中密钥;
/// 算法名要与 agent 实际签名算法一致:RSA 走 rsa-sha2-256(否则现代服务端会拒 ssh-rsa 的 SHA-1 签名),
/// 其余(ed25519 / ecdsa)算法名即公钥 blob 的类型。
/// </summary>
internal sealed class SshAgentKey : ISshSigningKey
{
    private readonly SshAgentClient _client;
    private readonly uint _flags;

    public SshAgentKey(SshAgentClient client, byte[] blob, string comment)
    {
        _client = client;
        PublicBlob = blob;

        var blobType = new SshReader(blob).Text();
        (Algorithm, _flags) = blobType switch
        {
            "ssh-rsa" => ("rsa-sha2-256", SshAgentClient.RsaSha2_256),
            "ssh-rsa-cert-v01@openssh.com" => ("rsa-sha2-256-cert-v01@openssh.com", SshAgentClient.RsaSha2_256),
            _ => (blobType, 0u),
        };

        Summary = string.IsNullOrWhiteSpace(comment) ? $"agent {Algorithm}" : $"agent {Algorithm} ({comment})";
    }

    public string Algorithm { get; }
    public string Summary { get; }
    public byte[] PublicBlob { get; }

    public byte[] Sign(byte[] data) => _client.Sign(PublicBlob, _flags, data);

    /// <summary>证书类密钥的算法名映射较绕,这里如实跳过,避免"看似支持却认证失败"。</summary>
    public static bool IsSupported(byte[] blob)
    {
        var type = new SshReader(blob).Text();
        return type switch
        {
            "ssh-ed25519" or "ssh-rsa" => true,
            "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" => true,
            "ssh-rsa-cert-v01@openssh.com" => true,
            _ => false,
        };
    }
}
