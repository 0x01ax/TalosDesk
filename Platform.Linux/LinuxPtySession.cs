using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.Sessions;

namespace TalosDesk.Terminal;

/// <summary>
/// Linux 本机终端:伪终端(PTY)+ fork/exec 起一个登录交互 shell。
///
/// 形态对齐 Windows 的 <see cref="ConPtySession"/>:对外同样是输出原始字节的
/// <see cref="Output"/> 与 <see cref="Exited"/>,上层 <c>VtScreen</c> 不区分两端。
///
/// 【为什么 fork 之后只调 libc】子进程里碰托管堆(哪怕只是拼字符串)都可能撞上
/// 别的线程在 fork 瞬间正持有的运行时锁。所以参数/环境/路径全部在 fork 前
/// 分配为非托管内存,子进程只做 setsid / ioctl / dup2 / chdir / execve,
/// 任何一步失败一律 <c>_exit(127)</c>,不抛异常、不返回。
/// </summary>
public sealed class LinuxPtySession : ITerminalSession
{
    private const string LibC = "libc";

    // Linux 通用值(x86/x64/arm64 一致)。
    private const int O_RDWR = 0x2;
    private const int O_NOCTTY = 0x100;
    private const nuint TIOCSCTTY = 0x540E;
    private const nuint TIOCSWINSZ = 0x5414;
    private const int EINTR = 4;
    private const int SIGHUP = 1;
    private const int SIGKILL = 9;

    private readonly object _writeLock = new();
    private readonly int _masterFd;
    private readonly int _pid;
    private readonly string _shell;
    private volatile bool _disposed;
    private volatile bool _exited;

    /// <summary>终端输出,原始字节。</summary>
    public event Action<byte[]>? Output;

    /// <summary>子进程退出,带退出码(被信号杀掉按 shell 惯例给 128 + 信号号)。</summary>
    public event Action<int>? Exited;

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int ProcessId => _pid;
    public bool IsAlive => !_disposed && !_exited;

    /// <summary>实际拉起的 shell 路径(解析 <c>$SHELL</c> / 兜底后的结果)。</summary>
    public string Shell => _shell;

    /// <param name="shell">首选 shell;为空或不存在时按 <c>$SHELL</c> → /bin/bash → /bin/sh 解析。</param>
    /// <param name="workingDirectory">起始目录;为空或不存在时退回家目录。</param>
    public LinuxPtySession(string? shell, string? workingDirectory, int cols, int rows)
    {
        Cols = Math.Clamp(cols, 20, 500);
        Rows = Math.Clamp(rows, 5, 300);
        _shell = ResolveShell(shell);

        var master = posix_openpt(O_RDWR | O_NOCTTY);
        if (master < 0)
            throw PError("posix_openpt");

        var slave = -1;
        var allocations = new List<IntPtr>();
        var launched = false;
        try
        {
            if (grantpt(master) != 0)
                throw PError("grantpt");
            if (unlockpt(master) != 0)
                throw PError("unlockpt");

            var nameBuffer = new byte[256];
            if (ptsname_r(master, nameBuffer, (nuint)nameBuffer.Length) != 0)
                throw PError("ptsname_r");
            var slavePath = DecodeNullTerminated(nameBuffer);

            slave = open(slavePath, O_RDWR | O_NOCTTY);
            if (slave < 0)
                throw PError($"open {slavePath}");

            var cwdPtr = AllocUtf8(ResolveWorkingDirectory(workingDirectory), allocations);
            var pathPtr = AllocUtf8(_shell, allocations);
            var argvPtr = AllocStringArray(BuildArgv(), allocations);
            var envPtr = AllocStringArray(BuildEnvp(), allocations);

            var pid = fork();
            if (pid == 0)
            {
                // ---- 子进程:不碰托管堆,只调 libc ----
                _ = setsid();

                // 新会话还没有控制终端:把这个从端设成控制终端,fail 了也继续(交互 shell 仍能跑)。
                _ = ioctl_ptr(slave, TIOCSCTTY, IntPtr.Zero);

                if (dup2(slave, 0) < 0 || dup2(slave, 1) < 0 || dup2(slave, 2) < 0)
                    _exit(127);
                if (slave > 2)
                    _ = close(slave);

                _ = close(master);
                _ = chdir(cwdPtr);
                _ = execve_ptr(pathPtr, argvPtr, envPtr);
                _exit(127);

                // _exit 不会返回;execve 成功则镜像已被替换。留一句防止误读成子进程会往下走。
                while (true)
                {
                }
            }

            if (pid < 0)
                throw PError("fork");

            _masterFd = master;
            _pid = pid;
            launched = true;

            // 父进程不再持从端:子端全关后 master 上的 read 才会返回 0/EIO。
            _ = close(slave);
            slave = -1;

            SetWinSize(master, Cols, Rows);
        }
        finally
        {
            foreach (var ptr in allocations)
                Marshal.FreeHGlobal(ptr);

            if (!launched)
            {
                if (slave >= 0)
                    _ = close(slave);
                _ = close(master);
            }
        }

        StartReader();
        StartWaiter();
    }

    public void Write(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        Write(Encoding.UTF8.GetBytes(text));
    }

    public void Write(byte[] data)
    {
        if (_disposed || data.Length == 0)
            return;

        lock (_writeLock)
        {
            var offset = 0;
            while (offset < data.Length && !_disposed)
            {
                nint written;
                unsafe
                {
                    fixed (byte* p = &data[offset])
                        written = write(_masterFd, p, (nuint)(data.Length - offset));
                }

                if (written > 0)
                {
                    offset += (int)written;
                    continue;
                }

                if (written < 0 && Marshal.GetLastPInvokeError() == EINTR)
                    continue;

                // 管道写失败只可能是子进程已经没了,不往上抛 —— 退出由 Exited 通知。
                break;
            }
        }
    }

    public void Resize(int cols, int rows)
    {
        cols = Math.Clamp(cols, 20, 500);
        rows = Math.Clamp(rows, 5, 300);
        if (_disposed || (cols == Cols && rows == Rows))
            return;

        Cols = cols;
        Rows = rows;
        SetWinSize(_masterFd, cols, rows);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        // 关标签要把 shell 及其子进程一起收掉:整个会话群发 SIGHUP,
        // 一秒后还没退出(比如 shell 里忽略了 SIGHUP)再兜底 SIGKILL。
        // _exited 已置位说明 waitpid 已收割,pid 可能被系统复用,不能盲杀。
        var pid = _pid;
        if (pid <= 0)
            return;

        _ = kill(-pid, SIGHUP);
        _ = kill(pid, SIGHUP);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Thread.Sleep(1000);
            if (!_exited)
                _ = kill(-pid, SIGKILL);
        });
    }

    // ---- 读 / 等退出 ----

    private void StartReader()
    {
        var thread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "pty-reader",
        };
        thread.Start();
    }

    private unsafe void ReadLoop()
    {
        var buffer = new byte[8192];
        try
        {
            while (!_disposed)
            {
                nint count;
                fixed (byte* p = buffer)
                    count = read(_masterFd, p, (nuint)buffer.Length);

                if (count > 0)
                {
                    var chunk = new byte[(int)count];
                    Buffer.BlockCopy(buffer, 0, chunk, 0, (int)count);
                    try
                    {
                        Output?.Invoke(chunk);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write($"[PTY] 输出回调异常: {ex.Message}");
                    }

                    continue;
                }

                if (count < 0 && Marshal.GetLastPInvokeError() == EINTR)
                    continue;

                // 0 或 -1(EIO,Linux 上从端全关后 master 的常态):会话结束。
                break;
            }
        }
        finally
        {
            // master 只由读线程关闭:Dispose 不关它,避免两边对同一个 fd 双关
            // (一旦号被复用,第二次 close 会关到别人的句柄)。
            _ = close(_masterFd);
        }
    }

    private void StartWaiter()
    {
        var pid = _pid;
        var thread = new Thread(() => WaitForExit(pid))
        {
            IsBackground = true,
            Name = "pty-waiter",
        };
        thread.Start();
    }

    private void WaitForExit(int pid)
    {
        int status;
        while (true)
        {
            var result = waitpid(pid, out status, 0);
            if (result == pid)
                break;
            if (result < 0 && Marshal.GetLastPInvokeError() == EINTR)
                continue;

            // 理论上不会走到(pid 不该被别人收割):给一个非零码收场,别让标签永远挂着。
            status = 127 << 8;
            break;
        }

        _exited = true;
        if (_disposed)
            return;

        var code = ExitCodeOf(status);
        try
        {
            Exited?.Invoke(code);
        }
        catch (Exception ex)
        {
            AppLog.Write($"[PTY] 退出回调异常: {ex.Message}");
        }
    }

    /// <summary>waitpid 的 status 拆成退出码:正常退出取高 8 位,被信号杀掉按 128 + 信号号。</summary>
    private static int ExitCodeOf(int status)
    {
        // WIFEXITED: 低 7 位为 0;WEXITSTATUS = (status >> 8) & 0xff。
        if ((status & 0x7F) == 0)
            return (status >> 8) & 0xFF;

        var signal = status & 0x7F;
        return signal == 0x7F ? 1 : 128 + signal;
    }

    // ---- 启动参数 ----

    private static string ResolveShell(string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested) && File.Exists(requested))
            return requested;

        var env = Environment.GetEnvironmentVariable("SHELL");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;

        return File.Exists("/bin/bash") ? "/bin/bash" : "/bin/sh";
    }

    private static string ResolveWorkingDirectory(string? workingDirectory)
    {
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
            return workingDirectory;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
            return home;

        return "/";
    }

    private List<string> BuildArgv()
    {
        var args = new List<string> { _shell };
        // 登录交互 shell:bash / zsh 等要 -l 才会读 profile,提示符与 PATH 才像用户平时开终端。
        if (IsLoginShell(Path.GetFileName(_shell)))
            args.Add("-l");
        return args;
    }

    private static bool IsLoginShell(string name) => name is
        "bash" or "zsh" or "dash" or "ksh" or "mksh" or "ash" or "fish";

    /// <summary>
    /// 子进程环境:继承当前进程全部变量,TERM 固定 xterm-256color;
    /// 语言相关的变量一个都没设时兜底 C.UTF-8,免得中文全成问号。
    /// </summary>
    private static List<string> BuildEnvp()
    {
        var list = new List<string>();
        var hasTerm = false;
        var hasLang = false;

        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key?.ToString() ?? "";
            if (key.Length == 0 || key.Contains('='))
                continue;

            var value = entry.Value?.ToString() ?? "";
            if (key == "TERM")
            {
                list.Add("TERM=xterm-256color");
                hasTerm = true;
                continue;
            }

            if (key is "LANG" or "LC_ALL" or "LC_CTYPE" && value.Length > 0)
                hasLang = true;

            list.Add($"{key}={value}");
        }

        if (!hasTerm)
            list.Add("TERM=xterm-256color");
        if (!hasLang)
            list.Add("LANG=C.UTF-8");

        return list;
    }

    // ---- 非托管内存(必须在 fork 前备好) ----

    private static IntPtr AllocUtf8(string text, List<IntPtr> allocations)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var ptr = Marshal.AllocHGlobal(bytes.Length + 1);
        allocations.Add(ptr);
        Marshal.Copy(bytes, 0, ptr, bytes.Length);
        Marshal.WriteByte(ptr, bytes.Length, 0);
        return ptr;
    }

    private static IntPtr AllocStringArray(IReadOnlyList<string> items, List<IntPtr> allocations)
    {
        var array = Marshal.AllocHGlobal((items.Count + 1) * IntPtr.Size);
        allocations.Add(array);
        for (var i = 0; i < items.Count; i++)
            Marshal.WriteIntPtr(array, i * IntPtr.Size, AllocUtf8(items[i], allocations));

        Marshal.WriteIntPtr(array, items.Count * IntPtr.Size, IntPtr.Zero);
        return array;
    }

    private static string DecodeNullTerminated(byte[] buffer)
    {
        var length = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, length < 0 ? buffer.Length : length);
    }

    private static void SetWinSize(int fd, int cols, int rows)
    {
        var size = new WinSize { Row = (ushort)rows, Col = (ushort)cols };
        _ = ioctl_winsize(fd, TIOCSWINSZ, ref size);
    }

    private static IOException PError(string what)
    {
        var errno = Marshal.GetLastPInvokeError();
        var message = Marshal.PtrToStringUTF8(strerror(errno)) ?? "";
        return new IOException($"{what} 失败: {message} (errno={errno})");
    }

    // ---- P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort Row;
        public ushort Col;
        public ushort XPixel;
        public ushort YPixel;
    }

    [DllImport(LibC, SetLastError = true)]
    private static extern int posix_openpt(int flags);

    [DllImport(LibC, SetLastError = true)]
    private static extern int grantpt(int fd);

    [DllImport(LibC, SetLastError = true)]
    private static extern int unlockpt(int fd);

    [DllImport(LibC, SetLastError = true)]
    private static extern int ptsname_r(int fd, byte[] buf, nuint buflen);

    [DllImport(LibC, SetLastError = true)]
    private static extern int open(string pathname, int flags);

    [DllImport(LibC, SetLastError = true)]
    private static extern int close(int fd);

    [DllImport(LibC, SetLastError = true)]
    private static extern int fork();

    [DllImport(LibC, SetLastError = true)]
    private static extern int setsid();

    [DllImport(LibC, SetLastError = true)]
    private static extern int dup2(int oldfd, int newfd);

    [DllImport(LibC, SetLastError = true)]
    private static extern int chdir(IntPtr path);

    [DllImport(LibC, EntryPoint = "execve", SetLastError = true)]
    private static extern int execve_ptr(IntPtr path, IntPtr argv, IntPtr envp);

    [DllImport(LibC, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_ptr(int fd, nuint request, IntPtr arg);

    [DllImport(LibC, EntryPoint = "ioctl", SetLastError = true)]
    private static extern int ioctl_winsize(int fd, nuint request, ref WinSize size);

    [DllImport(LibC, EntryPoint = "_exit")]
    private static extern void _exit(int status);

    [DllImport(LibC, EntryPoint = "read", SetLastError = true)]
    private static extern unsafe nint read(int fd, byte* buf, nuint count);

    [DllImport(LibC, EntryPoint = "write", SetLastError = true)]
    private static extern unsafe nint write(int fd, byte* buf, nuint count);

    [DllImport(LibC, SetLastError = true)]
    private static extern int waitpid(int pid, out int status, int options);

    [DllImport(LibC, SetLastError = true)]
    private static extern int kill(int pid, int sig);

    [DllImport(LibC)]
    private static extern IntPtr strerror(int errnum);
}
