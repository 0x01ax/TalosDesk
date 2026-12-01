using System.Buffers.Binary;
using System.IO;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace TalosDesk.Tunnel;

/// <summary>
/// v2ray 的 gRPC(gun)传输:一条 HTTP/2 双向流做字节管道,每条消息是
/// 「1 字节压缩标志 + 4 字节大端长度 + 数据」。
///
/// 【分工】路径、帧、流控交给 SocketsHttpHandler 才靠得住;TLS 则由内置实现铺
/// (与其它传输同一个来源),我们只接管「连接从哪来」。
/// SocketsHttpHandler 没有「只换 TLS 不换别的」的口子,所以让它误以为自己是明文 h2c:
/// 对「http + Version 2.0 + RequestVersionExact」的请求它直接发 h2 帧(prior knowledge),
/// 而 h2 的帧格式在裸 TCP 与 TLS 上是同一套,外面那层 TLS 是透明的。
/// </summary>
public static class GrpcClientStream
{
    public static async Task<Stream> ConnectAsync(TunnelNode node, CancellationToken ct)
    {
        var authorityHost = !string.IsNullOrWhiteSpace(node.HostHeader) ? node.HostHeader
            : !string.IsNullOrWhiteSpace(node.Sni) ? node.Sni
            : node.Server;

        var defaultPort = node.UseTls ? 443 : 80;
        var authority = node.Port == defaultPort ? authorityHost : $"{authorityHost}:{node.Port}";
        var service = node.ServiceName.Trim('/');
        var url = $"http://{authority}/{service}/Tun";

        var handler = new SocketsHttpHandler
        {
            // 工具内不走系统代理:连哪条路由节点自己决定,系统代理会把隧道再套一层。
            UseProxy = false,
            ConnectTimeout = TunnelDialer.DefaultTimeout,
            ConnectCallback = async (_, token) =>
            {
                var client = new TcpClient { NoDelay = true };
                try
                {
                    await client.ConnectAsync(node.Server, node.Port, token).ConfigureAwait(false);
                    Stream stream = client.GetStream();
                    if (node.UseTls)
                    {
                        // 与其它传输同一套 TLS:同步握手,丢到线程池里跑。
                        stream = await Task
                            .Run(() => BouncyCastleTlsStream.Wrap(stream, node), token)
                            .ConfigureAwait(false);
                    }
                    return new OwnedStream(stream, client);
                }
                catch
                {
                    client.Dispose();
                    throw;
                }
            },
        };

        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var upload = new Pipe();

        try
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new GrpcUploadContent(upload.Reader),
            };
            request.Headers.TryAddWithoutValidation("te", "trailers");

            var response = await http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var body = await SafeReadAsync(response, ct).ConfigureAwait(false);
                response.Dispose();
                throw new TunnelException($"gRPC 传输被拒:{(int)response.StatusCode} {body}");
            }

            var download = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            return new GrpcMessageStream(download, upload.Writer, response, http);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            http.Dispose();
            throw new TunnelException($"gRPC 传输握手失败:{ex.Message}", ex);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    private static async Task<string> SafeReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return text.Length > 200 ? text[..200] : text;
        }
        catch (Exception)
        {
            return "";
        }
    }

    /// <summary>把 Pipe 里的字节作为请求体往上发。长度未知 → 走流式(chunked / h2 DATA)。</summary>
    private sealed class GrpcUploadContent : HttpContent
    {
        private readonly PipeReader _reader;

        public GrpcUploadContent(PipeReader reader)
        {
            _reader = reader;
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/grpc");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => await SerializeToStreamAsync(stream, context, CancellationToken.None).ConfigureAwait(false);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            while (true)
            {
                var result = await _reader.ReadAsync(ct).ConfigureAwait(false);
                var buffer = result.Buffer;
                foreach (var segment in buffer)
                    await stream.WriteAsync(segment, ct).ConfigureAwait(false);

                _reader.AdvanceTo(buffer.End);

                if (result.IsCompleted)
                    break;
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    /// <summary>gRPC 消息 ↔ 字节流。读写两侧各自维护消息边界。</summary>
    private sealed class GrpcMessageStream : Stream
    {
        private readonly Stream _download;
        private readonly PipeWriter _upload;
        private readonly IDisposable?[] _owners;
        private readonly SemaphoreSlim _writeGate = new(1, 1);

        private byte[] _payload = Array.Empty<byte>();
        private int _payloadPos;

        public GrpcMessageStream(Stream download, PipeWriter upload, params IDisposable?[] owners)
        {
            _download = download;
            _upload = upload;
            _owners = owners;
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

        public override void Flush() => _upload.FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
        public override Task FlushAsync(CancellationToken ct) => _upload.FlushAsync(ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0)
                return 0;

            while (_payloadPos >= _payload.Length)
            {
                if (!await ReadMessageAsync(ct).ConfigureAwait(false))
                    return 0;
            }

            var take = Math.Min(buffer.Length, _payload.Length - _payloadPos);
            _payload.AsMemory(_payloadPos, take).CopyTo(buffer);
            _payloadPos += take;
            return take;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            if (buffer.Length == 0)
                return;

            await _writeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var header = new byte[5];
                header[0] = 0; // 不压缩
                BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(1), (uint)buffer.Length);
                await _upload.WriteAsync(header, ct).ConfigureAwait(false);
                await _upload.WriteAsync(buffer, ct).ConfigureAwait(false);
                await _upload.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeGate.Release();
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        private async Task<bool> ReadMessageAsync(CancellationToken ct)
        {
            var header = new byte[5];
            if (!await ReadExactAsync(header, ct).ConfigureAwait(false))
                return false;

            var length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(1));
            if (length > 16 * 1024 * 1024)
                throw new TunnelException($"gRPC 消息长度异常:{length}");

            _payload = new byte[length];
            _payloadPos = 0;
            return length == 0 || await ReadExactAsync(_payload, ct).ConfigureAwait(false);
        }

        private async Task<bool> ReadExactAsync(Memory<byte> buffer, CancellationToken ct)
        {
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await _download.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
                if (n == 0)
                    return false;
                read += n;
            }
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { _upload.Complete(); } catch (Exception) { /* 已经结束 */ }
                try { _download.Dispose(); } catch (Exception) { /* 已经断了 */ }
                foreach (var owner in _owners)
                {
                    try { owner?.Dispose(); } catch (Exception) { /* 已经断了 */ }
                }
            }
            base.Dispose(disposing);
        }
    }
}
