using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.TalosLink;

/// <summary>系统服务状态快照：界面通过本机管道轮询，不直接接触监听端口、设备身份与捕获资源。</summary>
public sealed class TalosServiceStatus
{
    public bool Installed { get; set; }
    public bool Running { get; set; }
    public bool Sharing { get; set; }
    public string AssistCode { get; set; } = "";
    public string VerifyCode { get; set; } = "";
    public bool RotateVerifyOnUse { get; set; }
    public bool LongTermVerify { get; set; }
    public int Port { get; set; }
    public string Fingerprint { get; set; } = "";
    public bool AllowPublic { get; set; }
    public bool Connected { get; set; }
    public bool HasPeer { get; set; }
    public bool RelayReady { get; set; }
    public bool ClipboardEnabled { get; set; }
    public int Mode { get; set; }
    public string StatusText { get; set; } = "";
    public int DesktopState { get; set; }
    public int DesktopEpoch { get; set; }
    public int DesktopGeneration { get; set; }
    public string DesktopDetail { get; set; } = "";
    public bool WorkerRunning { get; set; }
    public int WorkerSessionId { get; set; }
    public string CodecFallbackReason { get; set; } = "";
    public int ActiveCodec { get; set; } = 1;
    public string EncoderBackend { get; set; } = "";
    public int TargetBitrate { get; set; }
    public long Captured { get; set; }
    public long Sent { get; set; }
    public long Decoded { get; set; }
    public long Submitted { get; set; }
    public long Bytes { get; set; }
    public int TargetFramesPerSecond { get; set; }
}

/// <summary>界面发往服务的一条操作请求；Op 取值见 TalosServiceClient.Ops。</summary>
public sealed class TalosServiceRequest
{
    public string Op { get; set; } = "";
    public string Value { get; set; } = "";
    public bool Flag { get; set; }
    public string Flag2 { get; set; } = "";
    public TalosRelaySettings? Relay { get; set; }
}

public sealed class TalosServiceReply
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public TalosServiceStatus? Status { get; set; }
}

/// <summary>服务与界面共用的单行 JSON 协议细节（UTF-8 无 BOM，每连接一问一答）。</summary>
internal static class TalosServiceProtocol
{
    internal const string PipeName = "TalosDesk.Service.v1";
    internal const int MaxMessageBytes = 64 * 1024;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal static async Task<string?> ReadLineAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[MessageBuffer];
        using var line = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, token).ConfigureAwait(false);
            if (read == 0) return line.Length == 0 ? null : Encoding.UTF8.GetString(line.ToArray());
            var newline = Array.IndexOf(buffer, (byte)'\n', 0, read);
            var count = newline >= 0 ? newline : read;
            if (line.Length + count > MaxMessageBytes) return null;
            line.Write(buffer, 0, count);
            if (newline >= 0) return Encoding.UTF8.GetString(line.ToArray());
        }
    }
    private const int MessageBuffer = 4096;

    internal static async Task WriteReplyAsync(Stream stream, TalosServiceReply reply, CancellationToken token)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply, Json) + "\n");
        await stream.WriteAsync(bytes, token).ConfigureAwait(false);
        await stream.FlushAsync(token).ConfigureAwait(false);
    }
}

/// <summary>界面访问系统服务的短连接客户端：服务未安装/未运行时查询返回 null，界面自动回退进程内共享。</summary>
public static class TalosServiceClient
{
    public const string PipeName = TalosServiceProtocol.PipeName;

    /// <summary>界面与服务共用的操作名；服务端按小写比较。</summary>
    public static class Ops
    {
        public const string Status = "status";
        /// <summary>Value=验证码(空则沿用当前)，Flag=allowPublic，Flag2="rotate"/"keep"(空按长期模式决定)，Relay=中继设置。</summary>
        public const string Start = "start";
        public const string Stop = "stop";
        /// <summary>Value=6 位验证码；长期模式同步落盘。</summary>
        public const string VerifyCode = "verify-code";
        /// <summary>Flag=longTerm，Value=长期码(可空)。</summary>
        public const string VerifyMode = "verify-mode";
        public const string AllowPublic = "allow-public";
        /// <summary>Relay=中继设置(共享中拒绝修改)。</summary>
        public const string Relay = "relay";
        public const string Clipboard = "clipboard";
        public const string Downgrade = "downgrade";
        public const string Disconnect = "disconnect";
    }

    public static async Task<TalosServiceStatus?> QueryAsync(int timeoutMilliseconds = 350, CancellationToken token = default)
    {
        var reply = await ExchangeAsync(new TalosServiceRequest { Op = Ops.Status }, timeoutMilliseconds, token).ConfigureAwait(false);
        return reply is { Ok: true } ? reply.Status : null;
    }

    public static async Task<TalosServiceReply> SendAsync(TalosServiceRequest request, int timeoutMilliseconds = 3000, CancellationToken token = default)
    {
        return await ExchangeAsync(request, timeoutMilliseconds, token).ConfigureAwait(false)
            ?? new TalosServiceReply { Ok = false, Error = "TalosLink 服务未运行" };
    }

    private static async Task<TalosServiceReply?> ExchangeAsync(TalosServiceRequest request, int timeoutMilliseconds, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(timeoutMilliseconds);
            using var pipe = new NamedPipeClientStream(".", TalosServiceProtocol.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request, TalosServiceProtocol.Json);
            await pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            await pipe.WriteAsync(new byte[] { (byte)'\n' }, timeout.Token).ConfigureAwait(false);
            await pipe.FlushAsync(timeout.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            while (true)
            {
                var read = await pipe.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                if (read == 0) break;
                var newline = Array.IndexOf(chunk, (byte)'\n', 0, read);
                var count = newline >= 0 ? newline : read;
                buffer.Write(chunk, 0, count);
                if (newline >= 0 || buffer.Length > TalosServiceProtocol.MaxMessageBytes) break;
            }
            if (buffer.Length == 0) return null;
            return JsonSerializer.Deserialize<TalosServiceReply>(buffer.ToArray(), TalosServiceProtocol.Json);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException
            or JsonException or NotSupportedException or System.ComponentModel.Win32Exception or TimeoutException)
        { return null; }
    }
}
