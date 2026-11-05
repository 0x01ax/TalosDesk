using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using TalosDesk.Sessions;

namespace TalosDesk.Terminal;

/// <summary>
/// 一个 ConPTY 会话:Win10 1809 起的系统能力,不用装 node-pty / pywinpty 这类东西。
///
/// 管道按 UTF-8 传字节,和子进程的代码页无关 —— 这是伪控制台自己的约定。
/// 上层拿到的是原始字节,由 <see cref="VtScreen"/> 负责解释成屏幕。
/// </summary>
public sealed class ConPtySession : ITerminalSession
{
    private const uint EXTENDED_STARTUPINFO_PRESENT = 0x00080000;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const int PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE = 0x00020016;

    private readonly IntPtr _hpc;
    private readonly SafeFileHandle _writePipe; // 我们写 → 子进程 stdin
    private readonly SafeFileHandle _readPipe;  // 子进程 stdout → 我们读
    private readonly SafeFileHandle _ptyIn;
    private readonly SafeFileHandle _ptyOut;
    private IntPtr _process;
    private string _commandLine;

    private volatile bool _disposed;

    /// <summary>终端输出,原始字节。</summary>
    public event Action<byte[]>? Output;

    /// <summary>子进程退出,带退出码。</summary>
    public event Action<int>? Exited;

    public int Cols { get; private set; }
    public int Rows { get; private set; }
    public int ProcessId { get; private set; }
    public bool IsAlive => !_disposed && _process != IntPtr.Zero;
    public string CommandLine => _commandLine;

    public ConPtySession(string commandLine, string? workingDirectory, int cols, int rows)
    {
        Cols = Math.Clamp(cols, 20, 500);
        Rows = Math.Clamp(rows, 5, 300);
        _commandLine = commandLine;

        // 每建出一对管道就先记到字段上:后面任何一步失败,SafeAbort 才找得到它们。
        CreatePipeRetry(out var ptyIn, out var ourWrite, "stdin");
        _ptyIn = ptyIn;
        _writePipe = ourWrite;
        try
        {
            CreatePipeRetry(out var ourRead, out var ptyOut, "stdout");
            _ptyOut = ptyOut;
            _readPipe = ourRead;
        }
        catch
        {
            SafeAbort();
            throw;
        }

        var size = new COORD { X = (short)Cols, Y = (short)Rows };
        // 先接局部变量再赋值:失败时 _hpc 保持 0,SafeAbort 就不会拿着一个无效句柄去 ClosePseudoConsole。
        var hr = CreatePseudoConsole(size, _ptyIn.DangerousGetHandle(), _ptyOut.DangerousGetHandle(), 0, out var hpc);
        _hpc = hr == 0 ? hpc : IntPtr.Zero;
        if (hr != 0)
        {
            SafeAbort();
            throw new Win32Exception(hr, "CreatePseudoConsole 失败(需要 Win10 1809 以上)");
        }

        IntPtr attrList = IntPtr.Zero;
        try
        {
            IntPtr needed = IntPtr.Zero;
            // 第一次调用只问要多大,返回 false + ERROR_INSUFFICIENT_BUFFER 是正常流程。
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref needed);
            attrList = Marshal.AllocHGlobal(needed);
            if (!InitializeProcThreadAttributeList(attrList, 1, 0, ref needed))
                throw Win32("InitializeProcThreadAttributeList");

            if (!UpdateProcThreadAttribute(attrList, 0, (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                    _hpc, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw Win32("UpdateProcThreadAttribute");

            var si = new STARTUPINFOEX();
            si.StartupInfo.cb = (uint)Marshal.SizeOf<STARTUPINFOEX>();
            si.lpAttributeList = attrList;

            // bInheritHandles 必须是 false:pseudoconsole 句柄走属性列表传,不能靠继承。
            if (!CreateProcessW(null, _commandLine, IntPtr.Zero, IntPtr.Zero, false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
                    IntPtr.Zero, workingDirectory, ref si, out var pi))
                throw Win32($"CreateProcess 失败: {_commandLine}");

            _process = pi.hProcess;
            ProcessId = (int)pi.dwProcessId;
            CloseHandle(pi.hThread);
        }
        catch
        {
            // 伪控制台已经建出来了,不关掉就是永久泄漏(它不是可终结的托管对象)。
            SafeAbort();
            throw;
        }
        finally
        {
            if (attrList != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attrList);
                Marshal.FreeHGlobal(attrList);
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
        try
        {
            // 管道写失败只可能是子进程已经没了,不值得往上抛 —— 退出由 Exited 通知。
            _ = WriteFile(_writePipe, data, data.Length, out _, IntPtr.Zero);
        }
        catch
        {
            // ignore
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
        var size = new COORD { X = (short)cols, Y = (short)rows };
        _ = ResizePseudoConsole(_hpc, size);
    }

    private void StartReader()
    {
        var thread = new Thread(() =>
        {
            var buffer = new byte[8192];
            while (!_disposed)
            {
                int read;
                if (!ReadFile(_readPipe, buffer, buffer.Length, out read, IntPtr.Zero) || read <= 0)
                    break;
                var chunk = new byte[read];
                Buffer.BlockCopy(buffer, 0, chunk, 0, read);
                Output?.Invoke(chunk);
            }
        })
        {
            IsBackground = true,
            Name = "conpty-reader",
        };
        thread.Start();
    }

    private void StartWaiter()
    {
        var process = _process;
        var thread = new Thread(() =>
        {
            _ = WaitForSingleObject(process, 0xFFFFFFFF);
            _ = GetExitCodeProcess(process, out var code);
            if (!_disposed)
                Exited?.Invoke((int)code);
        })
        {
            IsBackground = true,
            Name = "conpty-waiter",
        };
        thread.Start();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        SafeAbort();
    }

    /// <summary>
    /// 关掉已建出来的东西。构造中途失败和正常退出走同一条路 ——
    /// 先杀进程再关伪控制台(反过来 ClosePseudoConsole 会等客户端自然退出,可能挂住),
    /// 最后关管道。字段可能还没赋值,所以一律判空。
    /// </summary>
    private void SafeAbort()
    {
        if (_process != IntPtr.Zero)
        {
            try { _ = TerminateProcess(_process, 1); } catch { /* ignore */ }
            try { CloseHandle(_process); } catch { /* ignore */ }
            _process = IntPtr.Zero;
        }
        if (_hpc != IntPtr.Zero)
        {
            try { ClosePseudoConsole(_hpc); } catch { /* ignore */ }
        }

        try { _writePipe?.Dispose(); } catch { /* ignore */ }
        try { _readPipe?.Dispose(); } catch { /* ignore */ }
        try { _ptyIn?.Dispose(); } catch { /* ignore */ }
        try { _ptyOut?.Dispose(); } catch { /* ignore */ }
    }

    private static Win32Exception Win32(string what) =>
        new(Marshal.GetLastWin32Error(), what);

    /// <summary>
    /// 建匿名管道。实测从受限进程环境(沙箱、安全软件钩子)里拉起时,
    /// CreatePipe 会返回错误 5。安全软件的拦截往往持续一小会儿才放行,
    /// 所以重试窗口给到 2 秒左右 —— 原来只等 0.4 秒,拦得稍久一点终端就直接开不起来。
    /// </summary>
    private static void CreatePipeRetry(out SafeFileHandle read, out SafeFileHandle write, string end)
    {
        const int attempts = 10;
        var error = 0;

        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (CreatePipe(out var createdRead, out var createdWrite, IntPtr.Zero, 0))
            {
                read = createdRead;
                write = createdWrite;
                return;
            }

            error = Marshal.GetLastWin32Error();
            if (attempt == 0)
                AppLog.Write($"[终端管道] CreatePipe({end}) 失败 error={error},开始重试");
            if (attempt < attempts - 1)
                Thread.Sleep(200);
        }

        read = null!;
        write = null!;

        // 光一个错误码分不清是安全软件拦的,还是进程本身在受限上下文里。
        var diag = DescribeEnvironment();
        AppLog.Write($"[终端管道] CreatePipe({end}) 放弃 error={error} {diag}");
        throw new Win32Exception(error,
            error == 5
                ? $"CreatePipe({end}) 被拒绝:可能被安全软件拦截,或进程句柄配额耗尽 [{diag}]"
                : $"CreatePipe({end}) 失败 error={error} [{diag}]");
    }

    /// <summary>
    /// 失败现场的判断依据:句柄数能排除配额问题,完整性级别能看出是不是跑在沙箱里,
    /// 父进程能直接指出是谁拉起来的。这些值本身不重要,重要的是下次复现时不用再靠猜。
    /// </summary>
    internal static string DescribeEnvironment()
    {
        var sb = new StringBuilder();
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            sb.Append($"句柄={self.HandleCount} 线程={self.Threads.Count} ");
        }
        catch
        {
            sb.Append("句柄=? ");
        }

        sb.Append($"提权={(IsElevated() ? "是" : "否")} 完整性={IntegrityLevel()} ");
        sb.Append($"父进程={ParentName()} 用户={Environment.UserDomainName}\\{Environment.UserName}");
        return sb.ToString();
    }

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(identity)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>令牌完整性级别。沙箱/AppContainer 里跑起来的进程会掉到「低」。</summary>
    private static string IntegrityLevel()
    {
        IntPtr token = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out token))
                return "?";
            _ = GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var needed);
            if (needed <= 0)
                return "?";
            buffer = Marshal.AllocHGlobal(needed);
            if (!GetTokenInformation(token, TokenIntegrityLevel, buffer, needed, out _))
                return "?";

            var label = Marshal.PtrToStructure<TOKEN_MANDATORY_LABEL>(buffer);
            var countPtr = GetSidSubAuthorityCount(label.Label.Sid);
            if (countPtr == IntPtr.Zero)
                return "?";
            var count = Marshal.ReadByte(countPtr);
            if (count == 0)
                return "?";
            var ridPtr = GetSidSubAuthority(label.Label.Sid, (uint)(count - 1));
            if (ridPtr == IntPtr.Zero)
                return "?";

            return Marshal.ReadInt32(ridPtr) switch
            {
                < 0x1000 => "不可信",
                < 0x2000 => "低(沙箱/AppContainer 常见)",
                < 0x3000 => "中",
                < 0x4000 => "高",
                _ => "系统",
            };
        }
        catch
        {
            return "?";
        }
        finally
        {
            if (buffer != IntPtr.Zero)
                Marshal.FreeHGlobal(buffer);
            if (token != IntPtr.Zero)
                CloseHandle(token);
        }
    }

    /// <summary>父进程名。从 IDE、终端、沙箱包装器里启动的,从这里一眼能看出来。</summary>
    private static string ParentName()
    {
        var snapshot = IntPtr.Zero;
        try
        {
            snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                return "?";

            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (!Process32FirstW(snapshot, ref entry))
                return "?";

            var self = (uint)Environment.ProcessId;
            var parentId = 0u;
            do
            {
                if (entry.th32ProcessID == self)
                {
                    parentId = entry.th32ParentProcessID;
                    break;
                }
            }
            while (Process32NextW(snapshot, ref entry));

            if (parentId == 0)
                return "?";
            try
            {
                using var parent = System.Diagnostics.Process.GetProcessById((int)parentId);
                return $"{parent.ProcessName}({parentId})";
            }
            catch
            {
                return $"pid={parentId}";
            }
        }
        catch
        {
            return "?";
        }
        finally
        {
            if (snapshot != IntPtr.Zero && snapshot != new IntPtr(-1))
                CloseHandle(snapshot);
        }
    }

    // ---- P/Invoke ----

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFO
    {
        public uint cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public uint dwX;
        public uint dwY;
        public uint dwXSize;
        public uint dwYSize;
        public uint dwXCountChars;
        public uint dwYCountChars;
        public uint dwFillAttribute;
        public uint dwFlags;
        public ushort wShowWindow;
        public ushort cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct STARTUPINFOEX
    {
        public STARTUPINFO StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int CreatePseudoConsole(COORD size, IntPtr hInput, IntPtr hOutput, uint flags, out IntPtr phPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern int ResizePseudoConsole(IntPtr hPC, COORD size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void ClosePseudoConsole(IntPtr hPC);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CreatePipe(out SafeFileHandle hReadPipe, out SafeFileHandle hWritePipe,
        IntPtr lpPipeAttributes, uint nSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(SafeFileHandle hFile, byte[] lpBuffer, int nBytesToRead,
        out int lpBytesRead, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool WriteFile(SafeFileHandle hFile, byte[] lpBuffer, int nBytesToWrite,
        out int lpBytesWritten, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles, uint dwCreationFlags,
        IntPtr lpEnvironment, string? lpCurrentDirectory, ref STARTUPINFOEX lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr lpAttributeList, int dwAttributeCount,
        int dwFlags, ref IntPtr lpSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool UpdateProcThreadAttribute(IntPtr lpAttributeList, uint dwFlags, IntPtr attribute,
        IntPtr lpValue, IntPtr cbSize, IntPtr lpPreviousValue, IntPtr lpReturnSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern void DeleteProcThreadAttributeList(IntPtr lpAttributeList);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr hProcess, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr hProcess, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    // ---- 失败现场诊断用(只读,不参与终端功能) ----

    private const int TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct SID_AND_ATTRIBUTES
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_MANDATORY_LABEL
    {
        public SID_AND_ATTRIBUTES Label;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, int desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);
}
