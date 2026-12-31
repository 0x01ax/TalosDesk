using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// 服务进程访问桌面工作进程的连接工厂：选定已登录的交互会话，在该会话内以用户身份拉起 TalosDesk --worker，
/// 经受限本机随机管道建立连接；关闭界面或客户端断开都不影响工作进程存活，断流后自动重新拉起。
/// </summary>
internal sealed class TalosSessionWorkerConnection : ITalosWorkerConnection
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private int _sessionId, _pid;
    private string _userName = "";
    private long _lastNoSessionLog;

    public string MonitorId => "";
    public int SessionId { get { lock (_gate) return _sessionId; } }
    public string UserName { get { lock (_gate) return _userName; } }
    public bool IsRunning { get { lock (_gate) return _pid != 0; } }

    /// <summary>会话状态变化时唤醒等待中的选会话循环（不阻塞调用方）。</summary>
    public void Nudge()
    {
        lock (_gate)
        {
            if (_nudge.CurrentCount != 0) return;
            try { _nudge.Release(); } catch (SemaphoreFullException) { }
        }
    }

    public void OnSessionEnded(int sessionId)
    {
        lock (_gate)
        {
            if (_sessionId != sessionId) return;
            _sessionId = 0; _userName = ""; _pid = 0;
        }
    }

    public async Task<Stream> OpenAsync(CancellationToken token)
    {
        var (sessionId, userName, _) = await WaitForSessionAsync(token).ConfigureAwait(false);
        lock (_gate) { _sessionId = sessionId; _userName = userName; }
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe) || !Path.GetFileNameWithoutExtension(exe).StartsWith("TalosDesk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前进程不能拉起桌面工作进程");
        var pipeName = TalosWorkerHost.PipePrefix + Guid.NewGuid().ToString("N");
        // 必须显式给管道缓冲：默认 0 是「写读 rendezvous」，写方要等对端读走才返回；
        // 服务端先发 Configure、工作进程先发 Hello 时双方互等写完成，5 秒超时后管道被丢弃，工作进程陷入重建循环。
        var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 65536, 65536, TalosPipeAcl.Create());
        IntPtr process;
        int pid;
        try { (process, pid) = StartWorker(exe, sessionId, pipeName); }
        catch
        {
            pipe.Dispose();
            throw;
        }
        lock (_gate) _pid = pid;
        AppLog.Write($"TalosLink 已拉起桌面工作进程：pid {pid}，会话 {sessionId}，用户 {userName}");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await pipe.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            AbortWorker(process); pipe.Dispose(); throw;
        }
        catch (OperationCanceledException)
        {
            AbortWorker(process); pipe.Dispose();
            throw new IOException("桌面工作进程未在限定时间内连通");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
        {
            AbortWorker(process); pipe.Dispose();
            throw new IOException("桌面工作进程连接失败：" + ex.Message, ex);
        }
        return new WorkerPipeStream(pipe, process, pid, () => ClearProcess(pid));
    }

    private void ClearProcess(int pid)
    {
        lock (_gate) if (_pid == pid) _pid = 0;
    }

    private async Task<(int SessionId, string UserName, int State)> WaitForSessionAsync(CancellationToken token)
    {
        var logged = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var target = TalosSessionManager.SelectTarget(TalosSessionReattach.EnumerateSessions(), TalosSessionManager.ActiveConsoleSessionId());
            if (target is { } found)
            {
                if (!logged) AppLog.Write($"TalosLink 选定交互会话 {found.SessionId}（{found.UserName}，状态 {found.State}）");
                return found;
            }
            if (!logged)
            {
                logged = true;
                var now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastNoSessionLog) >= 60_000)
                {
                    Interlocked.Exchange(ref _lastNoSessionLog, now);
                    AppLog.Write("TalosLink 等待已登录的交互会话");
                }
            }
            // 超时只用于重新核对 WTS 会话；会话事件会经 Nudge 立即唤醒。
            await _nudge.WaitAsync(TimeSpan.FromSeconds(2), token).ConfigureAwait(false);
        }
    }

    private static (IntPtr Process, int Pid) StartWorker(string exe, int sessionId, string pipeName)
    {
        EnableProcessPrivileges();
        if (!WTSQueryUserToken((uint)sessionId, out var userToken))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法获取交互会话用户令牌");
        try
        {
            var env = IntPtr.Zero;
            try
            {
                if (!CreateEnvironmentBlock(out env, userToken, false)) env = IntPtr.Zero;
                var desktop = Marshal.StringToHGlobalUni("winsta0\\default");
                try
                {
                    var command = new StringBuilder($"\"{exe}\" {TalosWorkerHost.Switch} {sessionId} {pipeName}");
                    var startup = new StartupInfo { Cb = Marshal.SizeOf<StartupInfo>(), Desktop = desktop };
                    const uint flags = 0x00000400 | 0x08000000; // CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW
                    if (!CreateProcessAsUserW(userToken, null, command, IntPtr.Zero, IntPtr.Zero, false, flags, env,
                        Path.GetDirectoryName(exe), ref startup, out var info))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "创建桌面工作进程失败");
                    if (info.Thread != IntPtr.Zero) CloseHandle(info.Thread);
                    return (info.Process, info.ProcessId);
                }
                finally { Marshal.FreeHGlobal(desktop); }
            }
            finally { if (env != IntPtr.Zero) DestroyEnvironmentBlock(env); }
        }
        finally { CloseHandle(userToken); }
    }

    private static void AbortWorker(IntPtr process)
    {
        if (process == IntPtr.Zero) return;
        TerminateProcess(process, 1);
        CloseHandle(process);
    }

    /// <summary>LocalSystem 默认持有但可能处于禁用态的两个特权：显式启用后 CreateProcessAsUser 才稳定成功。</summary>
    private static void EnableProcessPrivileges()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x28, out var token)) return; // TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY
        try
        {
            EnablePrivilege(token, "SeAssignPrimaryTokenPrivilege");
            EnablePrivilege(token, "SeIncreaseQuotaPrivilege");
        }
        finally { CloseHandle(token); }
    }

    private static void EnablePrivilege(IntPtr token, string name)
    {
        if (!LookupPrivilegeValueW(null, name, out var luid)) return;
        var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 }; // SE_PRIVILEGE_ENABLED
        AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>工作进程管道流：连同进程句柄一起生命周期管理，释放时先关管道让工作进程自行退出，超时才强制结束。</summary>
    private sealed class WorkerPipeStream : Stream
    {
        private readonly NamedPipeServerStream _inner;
        private IntPtr _process;
        private readonly int _pid;
        private readonly Action _onClosed;
        private int _disposed;

        public WorkerPipeStream(NamedPipeServerStream inner, IntPtr process, int pid, Action onClosed)
        {
            _inner = inner; _process = process; _pid = pid; _onClosed = onClosed;
        }

        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken token) => _inner.FlushAsync(token);
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken token) => _inner.ReadAsync(buffer, offset, count, token);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => _inner.ReadAsync(buffer, token);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => _inner.WriteAsync(buffer, offset, count, token);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => _inner.WriteAsync(buffer, token);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try { _inner.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
                var process = Interlocked.Exchange(ref _process, IntPtr.Zero);
                if (process != IntPtr.Zero)
                {
                    if (WaitForSingleObject(process, 500) != 0) TerminateProcess(process, 1);
                    CloseHandle(process);
                }
                _onClosed();
            }
            base.Dispose(disposing);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Cb; public IntPtr Reserved; public IntPtr Desktop; public IntPtr Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, CbReserved2; public IntPtr Reserved2;
        public IntPtr StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation { public IntPtr Process; public IntPtr Thread; public int ProcessId; public int ThreadId; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public int Count; public Luid Luid; public int Attributes; }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessAsUserW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? applicationName, StringBuilder commandLine,
        IntPtr processAttributes, IntPtr threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);

    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? system, string name, out Luid luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll,
        ref TokenPrivileges newState, int bufferLength, IntPtr previousState, IntPtr returnLength);

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(IntPtr process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
}
