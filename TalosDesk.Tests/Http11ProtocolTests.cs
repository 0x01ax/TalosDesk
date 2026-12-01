using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 自研 HTTP/1.1 的验收:报文形状、三种响应体、以及「HttpClient 套我们的 handler」能不能
/// 像原来一样拿到 SSE 流和错误体。这几个点错了,上层看到的就是「模型一直不吐字」或
/// 「报错信息是乱码」,很难往协议层想。
/// </summary>
public sealed class Http11ProtocolTests
{
    private static async Task<(Http11Head Head, byte[] Leftover)> ReadHeadAsync(string raw)
    {
        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw));
        return await Http11Protocol.ReadHeadAsync(stream, CancellationToken.None);
    }

    private static async Task<string> ReadAllAsync(Stream body)
    {
        var buffer = new byte[64];
        var text = new StringBuilder();

        while (true)
        {
            var read = await body.ReadAsync(buffer, 0, buffer.Length);
            if (read == 0)
                return text.ToString();

            text.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
    }

    [Fact]
    public async Task HeadKeepsStatusHeadersAndBodyBytes()
    {
        var (head, leftover) = await ReadHeadAsync(
            "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nRetry-After: 7\r\n\r\n{\"a\":1}");

        Assert.Equal(200, head.StatusCode);
        Assert.Equal("OK", head.Reason);
        Assert.Equal("application/json", head.Find("content-type"));
        Assert.Equal("7", head.Find("retry-after"));
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(leftover));
    }

    [Fact]
    public async Task HeadWithoutReasonPhraseIsAccepted()
    {
        var (head, _) = await ReadHeadAsync("HTTP/1.1 204\r\n\r\n");

        Assert.Equal(204, head.StatusCode);
        Assert.Equal("", head.Reason);
    }

    [Fact]
    public async Task ChunkedBodyJoinsChunksAndDropsTrailer()
    {
        var raw = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n"
                  + "4\r\nWiki\r\n5\r\npedia\r\n0\r\nX-Trailer: 1\r\n\r\n";

        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw));
        var (head, leftover) = await Http11Protocol.ReadHeadAsync(stream, CancellationToken.None);
        using var body = Http11Protocol.CreateBody(stream, head, leftover);

        Assert.Equal("Wikipedia", await ReadAllAsync(body));
    }

    [Fact]
    public async Task ChunkSizeLineAcceptsExtension()
    {
        var raw = "HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n3;name=value\r\nabc\r\n0\r\n\r\n";

        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw));
        var (head, leftover) = await Http11Protocol.ReadHeadAsync(stream, CancellationToken.None);
        using var body = Http11Protocol.CreateBody(stream, head, leftover);

        Assert.Equal("abc", await ReadAllAsync(body));
    }

    [Fact]
    public async Task FixedBodyStopsAtContentLengthWithoutWaitingForEof()
    {
        // 底层故意留着 3 个字节不给:定长流若去等 EOF,这里会一直读下去。
        var raw = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nokEXTRA";

        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw));
        var (head, leftover) = await Http11Protocol.ReadHeadAsync(stream, CancellationToken.None);
        using var body = Http11Protocol.CreateBody(stream, head, leftover);

        Assert.Equal("ok", await ReadAllAsync(body));
    }

    [Fact]
    public async Task BodyWithoutLengthReadsUntilEof()
    {
        var raw = "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\n\r\nhello";

        using var stream = new MemoryStream(Encoding.ASCII.GetBytes(raw));
        var (head, leftover) = await Http11Protocol.ReadHeadAsync(stream, CancellationToken.None);
        using var body = Http11Protocol.CreateBody(stream, head, leftover);

        Assert.Equal("hello", await ReadAllAsync(body));
    }

    [Fact]
    public async Task HandlerStreamsChunkedSseAndSendsRequestBody()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var head = await ServerSide.ReadHeadAsync(stream);
            var requestBody = await ServerSide.ReadBodyAsync(stream, head);

            await ServerSide.WriteAsync(stream,
                "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\n\r\n");

            foreach (var piece in new[] { "data: {\"x\":1}\n\n", "data: [DONE]\n\n" })
            {
                var bytes = Encoding.UTF8.GetBytes(piece);
                await ServerSide.WriteAsync(stream, $"{bytes.Length:X}\r\n");
                await ServerSide.WriteRawAsync(stream, bytes);
                await ServerSide.WriteAsync(stream, "\r\n");
            }

            await ServerSide.WriteAsync(stream, "0\r\n\r\n");
            return (Head: head, Body: requestBody);
        });

        using var http = new HttpClient(new BuiltInHttpHandler(PlainDial));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/chat/completions")
        {
            Content = new StringContent("{\"hi\":1}", Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer sk-test");

        using var response = await http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        var text = await reader.ReadToEndAsync();
        Assert.Contains("[DONE]", text);

        var seen = await server.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("POST /v1/chat/completions HTTP/1.1", seen.Head);
        Assert.Contains("Host: 127.0.0.1", seen.Head);
        Assert.Contains("Authorization: Bearer sk-test", seen.Head);
        Assert.Contains("Connection: close", seen.Head);
        Assert.Equal("{\"hi\":1}", seen.Body);
    }

    [Fact]
    public async Task HandlerSurfacesErrorBodyAndRetryAfter()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            await ServerSide.ReadHeadAsync(stream);
            await ServerSide.WriteAsync(stream,
                "HTTP/1.1 429 Too Many Requests\r\n"
                + "Content-Type: application/json\r\n"
                + "Content-Length: 9\r\n"
                + "Retry-After: 3\r\n\r\n");
            await ServerSide.WriteAsync(stream, "{\"e\":429}");

            // 故意不关连接:定长体必须在 9 个字节处结束,而不是等我们断开。
            await Task.Delay(1500);
        });

        using var http = new HttpClient(new BuiltInHttpHandler(PlainDial));
        using var response = await http
            .GetAsync($"http://127.0.0.1:{port}/models")
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);

        Assert.True(response.Headers.TryGetValues("Retry-After", out var values));
        Assert.Equal("3", Assert.Single(values));

        Assert.Equal("{\"e\":429}", await response.Content.ReadAsStringAsync());
        await server.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task FollowsRedirectAndSwitchesPostToGet()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var server = Task.Run(async () =>
        {
            var seen = new List<(string Head, string Body)>();

            // 第一跳:告诉客户端去 /next
            using (var client = await listener.AcceptTcpClientAsync())
            using (var stream = client.GetStream())
            {
                var head = await ServerSide.ReadHeadAsync(stream);
                var body = await ServerSide.ReadBodyAsync(stream, head);
                seen.Add((head, body));
                await ServerSide.WriteAsync(stream,
                    $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{port}/next\r\nContent-Length: 0\r\n\r\n");
            }

            // 第二跳:302 之后 POST 应该降成 GET,且不再带 body 与 Content-Type
            using (var client = await listener.AcceptTcpClientAsync())
            using (var stream = client.GetStream())
            {
                var head = await ServerSide.ReadHeadAsync(stream);
                var body = await ServerSide.ReadBodyAsync(stream, head);
                seen.Add((head, body));
                await ServerSide.WriteAsync(stream,
                    "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 2\r\n\r\nok");
            }

            return seen;
        });

        using var http = new HttpClient(new BuiltInHttpHandler(PlainDial));
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/start")
        {
            Content = new StringContent("payload", Encoding.UTF8, "application/json"),
        };

        using var response = await http.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ok", await response.Content.ReadAsStringAsync());

        var seen = await server.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, seen.Count);

        Assert.Contains("POST /start HTTP/1.1", seen[0].Head);
        Assert.Equal("payload", seen[0].Body);

        Assert.Contains("GET /next HTTP/1.1", seen[1].Head);
        Assert.Equal("", seen[1].Body);
        Assert.DoesNotContain("Content-Type", seen[1].Head);
    }

    [Fact]
    public async Task DropsCredentialsWhenRedirectLeavesHost()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 127.0.0.1 → localhost:端口相同但主机名不同,足够触发「换域名就别带凭据」。
        var server = Task.Run(async () =>
        {
            var heads = new List<string>();

            using (var client = await listener.AcceptTcpClientAsync())
            using (var stream = client.GetStream())
            {
                heads.Add(await ServerSide.ReadHeadAsync(stream));
                await ServerSide.WriteAsync(stream,
                    $"HTTP/1.1 302 Found\r\nLocation: http://localhost:{port}/elsewhere\r\nContent-Length: 0\r\n\r\n");
            }

            using (var client = await listener.AcceptTcpClientAsync())
            using (var stream = client.GetStream())
            {
                heads.Add(await ServerSide.ReadHeadAsync(stream));
                await ServerSide.WriteAsync(stream,
                    "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n");
            }

            return heads;
        });

        using var http = new HttpClient(new BuiltInHttpHandler(PlainDial));
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/v1/models");
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer sk-secret");

        using var response = await http.SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var heads = await server.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("Authorization: Bearer sk-secret", heads[0]);
        Assert.DoesNotContain("Authorization", heads[1]);
    }

    [Fact]
    public async Task StopsFollowingAfterMaxHops()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        // 永远回 302:客户端跟满 5 跳后应该把最后一个 302 原样交上去。
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < 6; i++)
            {
                using var client = await listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                await ServerSide.ReadHeadAsync(stream);
                await ServerSide.WriteAsync(stream,
                    $"HTTP/1.1 302 Found\r\nLocation: /loop\r\nContent-Length: 0\r\n\r\n");
            }
        });

        using var http = new HttpClient(new BuiltInHttpHandler(PlainDial));
        using var response = await http
            .GetAsync($"http://127.0.0.1:{port}/loop")
            .WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        await server.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>测试用拨号:明文 TCP,不碰代理与 TLS。</summary>
    private static Task<Stream> PlainDial(string host, int port, bool secure, CancellationToken ct) =>
        Task.Run<Stream>(async () =>
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(host, port, ct);
                return new OwnedStream(client.GetStream(), client);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }, ct);

    /// <summary>本地假服务端:只认这几种报文,够验我们的客户端。</summary>
    private static class ServerSide
    {
        public static async Task<string> ReadHeadAsync(Stream stream)
        {
            var head = new StringBuilder();

            while (true)
            {
                var one = new byte[1];
                var read = await stream.ReadAsync(one, 0, 1);
                if (read == 0)
                    return head.ToString();

                head.Append((char)one[0]);
                if (head.Length >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n')
                    return head.ToString();
            }
        }

        public static async Task<string> ReadBodyAsync(Stream stream, string head)
        {
            var length = 0;
            foreach (var line in head.Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    length = int.Parse(line["Content-Length:".Length..].Trim());
            }

            var body = new byte[length];
            var at = 0;
            while (at < length)
            {
                var read = await stream.ReadAsync(body, at, length - at);
                if (read == 0)
                    break;
                at += read;
            }

            return Encoding.UTF8.GetString(body, 0, at);
        }

        public static Task WriteAsync(Stream stream, string text) =>
            WriteRawAsync(stream, Encoding.ASCII.GetBytes(text));

        public static async Task WriteRawAsync(Stream stream, byte[] bytes)
        {
            await stream.WriteAsync(bytes, 0, bytes.Length);
            await stream.FlushAsync();
        }
    }
}
