using System.IO.Pipes;
using System.Text.Json;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// 系统服务的本机管道宿主：每连接一问一答（单行 JSON），固定注册一个公开实例名并循环接受连接；
/// 管道访问控制只允许 SYSTEM/管理员完全控制与已登录用户读写。
/// </summary>
internal sealed class TalosServiceIpcServer : IAsyncDisposable
{
    private readonly TalosServiceCore _core;
    private readonly CancellationTokenSource _stop = new();
    private readonly System.IO.Pipes.PipeSecurity _security = TalosPipeAcl.Create();
    private NamedPipeServerStream? _current;
    private Task _loop = Task.CompletedTask;

    public TalosServiceIpcServer(TalosServiceCore core) => _core = core;

    public void Start(CancellationToken token)
    {
        _loop = Task.Run(() => RunAsync(token));
    }

    private async Task RunAsync(CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        var stopToken = linked.Token;
        try
        {
            while (!stopToken.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = NamedPipeServerStreamAcl.Create(TalosServiceProtocol.PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous, 0, 0, _security);
                    Volatile.Write(ref _current, pipe);
                    await pipe.WaitForConnectionAsync(stopToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { DisposeQuiet(pipe); break; }
                catch (ObjectDisposedException) when (stopToken.IsCancellationRequested) { DisposeQuiet(pipe); break; }
                catch (IOException) when (stopToken.IsCancellationRequested) { DisposeQuiet(pipe); break; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or InvalidOperationException)
                {
                    DisposeQuiet(pipe);
                    if (stopToken.IsCancellationRequested) break;
                    AppLog.Write($"TalosLink 服务管道异常：{ex.GetType().Name} {ex.Message}");
                    try { await Task.Delay(1000, stopToken).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                    continue;
                }
                var accepted = pipe!;
                Interlocked.CompareExchange(ref _current, null, accepted);
                _ = HandleClientAsync(accepted);
            }
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 服务管道循环结束：{ex.GetType().Name} {ex.Message}");
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        using (pipe)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var line = await TalosServiceProtocol.ReadLineAsync(pipe, timeout.Token).ConfigureAwait(false);
                TalosServiceReply reply;
                if (line is null)
                {
                    reply = new TalosServiceReply { Ok = false, Error = "请求无效", Status = _core.Snapshot() };
                }
                else
                {
                    TalosServiceRequest? request;
                    try { request = JsonSerializer.Deserialize<TalosServiceRequest>(line, TalosServiceProtocol.Json); }
                    catch (JsonException) { request = null; }
                    if (request is null)
                    {
                        reply = new TalosServiceReply { Ok = false, Error = "请求格式错误", Status = _core.Snapshot() };
                    }
                    else
                    {
                        try { reply = await _core.HandleAsync(request, timeout.Token).ConfigureAwait(false); }
                        catch (OperationCanceledException)
                        {
                            reply = new TalosServiceReply { Ok = false, Error = "操作超时", Status = _core.Snapshot() };
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            AppLog.Write($"TalosLink 服务处理请求失败（{request.Op}）：{ex.GetType().Name} {ex.Message}");
                            reply = new TalosServiceReply { Ok = false, Error = "服务处理失败：" + ex.Message, Status = _core.Snapshot() };
                        }
                    }
                }
                using var writeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await TalosServiceProtocol.WriteReplyAsync(pipe, reply, writeTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or UnauthorizedAccessException or InvalidOperationException)
            {
                // 客户端断开或超时，直接结束本连接。
            }
        }
    }

    private static void DisposeQuiet(NamedPipeServerStream? pipe)
    {
        if (pipe is null) return;
        try { pipe.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        DisposeQuiet(Interlocked.Exchange(ref _current, null));
        try { await _loop.ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
        _stop.Dispose();
    }
}
