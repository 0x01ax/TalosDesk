using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace TalosDesk.Rdp;

/// <summary>
/// rdpdr 文件系统设备的后端:把服务端下发的设备 I/O 请求(IRP)映射到本地磁盘,做**只读**浏览。
///
/// 职责边界:<see cref="RdpRdpdr"/> 只管字节怎么摆,这里管"这条 CREATE 开的是哪个本地路径、
/// 这个目录下一条是什么、这段偏移读出哪些字节"。RdpClient 收到 IRP 后整条交进来,拿到
/// (ioStatus, output) 再包成完成响应发回。
///
/// 安全:① 只读 —— 任何 WRITE/SET/DELETE 一律回写保护,绝不落盘;② 每个设备的根在宣告时就定死
/// (如 id1→"C:\"),解析后的绝对路径必须仍落在该根之内,挡掉 "..\\.." 往盘外钻;③ 只在
/// driveRedirection 打开时构造,生产端默认不建这个对象。
/// </summary>
public sealed class RdpRdpdrDrive : IDisposable
{
    // 设备 id → 本地根路径(带尾分隔符),建对象时按宣告顺序定好,之后只读。
    private readonly Dictionary<uint, string> _roots = new();

    // 服务端分配的 FileId → 打开的句柄。单线程(接收线程串行处理通道数据),无需加锁。
    private readonly Dictionary<uint, Handle> _handles = new();
    private uint _nextFileId = 1;

    public RdpRdpdrDrive(IReadOnlyDictionary<uint, string> deviceRoots)
    {
        foreach (var (id, root) in deviceRoots)
            _roots[id] = root.EndsWith('\\') || root.EndsWith('/') ? root : root + "\\";
    }

    private sealed class Handle
    {
        public string FullPath = string.Empty;
        public bool IsDir;
        public FileStream? Stream;                       // 文件读
        public List<RdpRdpdr.DirEntry>? Entries;         // 目录枚举快照
        public int Cursor;                               // 枚举游标(下一条)
    }

    /// <summary>
    /// 处理一条 IRP,产出完成所需的 IoStatus 与 OutputBuffer。
    /// 返回 false 表示连请求头都解析不动(极少),交调用方回通用错误。
    /// </summary>
    public bool TryHandle(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = Array.Empty<byte>();

        switch (irp.Major)
        {
            case RdpRdpdr.MjCreate:
                return HandleCreate(irp, out ioStatus, out output);
            case RdpRdpdr.MjClose:
                return HandleClose(irp, out ioStatus, out output);
            case RdpRdpdr.MjRead:
                return HandleRead(irp, out ioStatus, out output);
            case RdpRdpdr.MjQueryVolumeInformation:
                return HandleQueryVolume(irp, out ioStatus, out output);
            case RdpRdpdr.MjQueryInformation:
                return HandleQueryInformation(irp, out ioStatus, out output);
            case RdpRdpdr.MjDirectoryControl:
                return HandleDirectoryControl(irp, out ioStatus, out output);
            case RdpRdpdr.MjDeviceControl:
                output = RdpRdpdr.BuildDeviceControlResponse();
                return true;
            case RdpRdpdr.MjLockControl:
            case RdpRdpdr.MjFlushBuffers:
                output = new byte[4];   // Length=0,按成功静音(照 FreeRDP silent_ignore)
                return true;
            case RdpRdpdr.MjWrite:
            case RdpRdpdr.MjSetInformation:
            case RdpRdpdr.MjSetVolumeInformation:
                ioStatus = StatusMediaWriteProtected;   // 只读导出
                output = new byte[4];
                return true;
            default:
                ioStatus = RdpRdpdr.StatusNotSupported;
                output = new byte[4];
                return true;
        }
    }

    private bool HandleCreate(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = Array.Empty<byte>();

        if (!RdpRdpdr.TryReadCreate(irp.Extra, out var req))
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return false;
        }

        var full = Resolve(irp.DeviceId, req.Path);
        if (full is null)
        {
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            output = RdpRdpdr.BuildCreateResponse(0, 0);
            return true;
        }

        var isDir = Directory.Exists(full);
        var isFile = !isDir && File.Exists(full);
        if (!isDir && !isFile)
        {
            // 打开不存在的路径:回"对象名不存在",Explorer 靠它做存在性判断。不建句柄。
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            output = RdpRdpdr.BuildCreateResponse(0, 0);
            return true;
        }

        var id = _nextFileId++;
        var handle = new Handle { FullPath = full, IsDir = isDir };
        if (isFile)
        {
            try
            {
                handle.Stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            catch
            {
                ioStatus = RdpRdpdr.StatusAccessDenied;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
        }
        _handles[id] = handle;

        output = RdpRdpdr.BuildCreateResponse(id, FileOpened);
        return true;
    }

    private bool HandleClose(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = RdpRdpdr.BuildCloseResponse();
        if (_handles.TryGetValue(irp.FileId, out var handle))
        {
            handle.Stream?.Dispose();
            _handles.Remove(irp.FileId);
        }
        return true;
    }

    private bool HandleRead(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (!_handles.TryGetValue(irp.FileId, out var handle) || handle.Stream is null)
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }
        if (!RdpRdpdr.TryReadRead(irp.Extra, out var req))
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }

        try
        {
            var len = (int)Math.Min(req.Length, 0x00080000u);   // 单次上限 512KB,免得一个请求撑爆内存
            var buffer = new byte[len];
            handle.Stream.Seek((long)req.Offset, SeekOrigin.Begin);
            var read = FillFrom(handle.Stream, buffer, len);
            output = RdpRdpdr.BuildReadResponse(read == len ? buffer : buffer.AsSpan(0, read));
        }
        catch
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            output = new byte[4];
        }
        return true;
    }

    // 把 read 补满 len(FileStream 偶发短读),返回实际读到的字节数。
    private static int FillFrom(Stream s, byte[] buffer, int len)
    {
        var total = 0;
        while (total < len)
        {
            var n = s.Read(buffer, total, len - total);
            if (n <= 0)
                break;
            total += n;
        }
        return total;
    }

    private bool HandleQueryVolume(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (!RdpRdpdr.TryReadFsInfoClass(irp.Extra, out var cls))
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }

        // 卷大小从设备根所在盘真实取;取不到就报 0,不影响浏览。
        var root = _roots.TryGetValue(irp.DeviceId, out var r) ? r : "C:\\";
        ulong total = 0, free = 0;
        uint sectors = 1, bytesPerSector = 512;
        try
        {
            var di = new DriveInfo(Path.GetPathRoot(root) ?? root);
            if (di.IsReady)
            {
                total = (ulong)di.TotalSize;
                free = (ulong)di.TotalFreeSpace;
            }
        }
        catch
        {
            // 保留 0 值
        }

        var built = RdpRdpdr.BuildVolumeInformation(cls, total, free, sectors, bytesPerSector, "NTFS");
        if (built.Length == 0)
        {
            ioStatus = StatusInvalidInfoClass;
            output = new byte[4];
            return true;
        }
        output = built;
        return true;
    }

    private bool HandleQueryInformation(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (!RdpRdpdr.TryReadFsInfoClass(irp.Extra, out var cls)
            || !_handles.TryGetValue(irp.FileId, out var handle))
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }

        try
        {
            var info = handle.IsDir
                ? new DirectoryInfo(handle.FullPath)
                : (FileSystemInfo)new FileInfo(handle.FullPath);
            if (!info.Exists)
            {
                ioStatus = RdpRdpdr.StatusObjectNameNotFound;
                output = new byte[4];
                return true;
            }
            long size = handle.IsDir ? 0 : new FileInfo(handle.FullPath).Length;
            output = RdpRdpdr.BuildFileInformation(cls,
                ToFileTime(info.CreationTimeUtc), ToFileTime(info.LastAccessTimeUtc),
                ToFileTime(info.LastWriteTimeUtc), (uint)info.Attributes,
                (ulong)size, 0, handle.IsDir, false);
            if (output.Length == 0)
                ioStatus = StatusInvalidInfoClass;
        }
        catch
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            output = new byte[4];
        }
        return true;
    }

    private bool HandleDirectoryControl(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (irp.Minor != RdpRdpdr.MnQueryDirectory)
        {
            ioStatus = RdpRdpdr.StatusNotSupported;   // 目录变更通知不做
            return true;
        }
        if (!RdpRdpdr.TryReadQueryDirectory(irp.Extra, out var req)
            || !_handles.TryGetValue(irp.FileId, out var handle) || !handle.IsDir)
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }

        // InitialQuery≠0:重新起一轮枚举,建快照并把游标归零;之后每次取一条。
        if (req.InitialQuery != 0)
        {
            handle.Entries = Enumerate(handle.FullPath, req.Pattern);
            handle.Cursor = 0;
        }

        if (handle.Entries is null || handle.Cursor >= handle.Entries.Count)
        {
            ioStatus = RdpRdpdr.StatusNoMoreFiles;
            output = new byte[4];
            return true;
        }

        var entry = handle.Entries[handle.Cursor++];
        output = RdpRdpdr.BuildDirectoryEntry(req.FsInformationClass, entry);
        if (output.Length == 0)
        {
            ioStatus = StatusInvalidInfoClass;
            output = new byte[4];
        }
        return true;
    }

    // 枚举一个目录:先给 "."、".."(照 Windows FindFirstFile),再给匹配 pattern 的真实条目。
    private static List<RdpRdpdr.DirEntry> Enumerate(string dirFull, string pattern)
    {
        var list = new List<RdpRdpdr.DirEntry>();
        var dir = new DirectoryInfo(dirFull);
        if (!dir.Exists)
            return list;

        list.Add(MakeEntry(dir, "."));
        if (dir.Parent is not null)
            list.Add(MakeEntry(dir.Parent, ".."));

        var glob = string.IsNullOrWhiteSpace(pattern)
            ? "*"
            : Path.GetFileName(pattern.TrimEnd('\\', '/'));
        if (string.IsNullOrEmpty(glob))
            glob = "*";

        try
        {
            foreach (var e in dir.EnumerateFileSystemInfos(glob))
                if (e.Name != "." && e.Name != "..")
                    list.Add(MakeEntry(e, e.Name));
        }
        catch
        {
            // 权限/枚举异常:就回目前已有的(通常只剩 . 和 ..),别让整条通道崩。
        }
        return list;
    }

    private static RdpRdpdr.DirEntry MakeEntry(FileSystemInfo e, string displayName)
    {
        ulong size = 0;
        if (e is FileInfo fi && fi.Exists)
            size = (ulong)fi.Length;
        return new RdpRdpdr.DirEntry(
            ToFileTime(e.CreationTimeUtc), ToFileTime(e.LastAccessTimeUtc), ToFileTime(e.LastWriteTimeUtc),
            size, size, (uint)e.Attributes, displayName);
    }

    // 把设备根 + RDP 相对路径解析成受限的绝对路径;越界(含 ".."跑出根)返回 null。
    private string? Resolve(uint deviceId, string rdpPath)
    {
        if (!_roots.TryGetValue(deviceId, out var root))
            return null;

        var rel = rdpPath.Replace('/', '\\').TrimStart('\\');
        if (rel.Length == 0)
            return root;   // 开根目录

        string combined;
        try
        {
            combined = Path.GetFullPath(Path.Combine(root, rel));
        }
        catch
        {
            return null;   // 非法路径字符
        }

        var rootFull = Path.GetFullPath(root);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar.ToString()))
            rootFull += Path.DirectorySeparatorChar;

        // 必须严格在根之内(或等于根);用带尾分隔符比较,挡掉 "C:\evil" 匹配前缀 "C:\e"。
        if (!combined.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(combined.TrimEnd(Path.DirectorySeparatorChar),
                rootFull.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return null;

        return combined;
    }

    // DateTime(UTC)→ FILETIME(自 1601 的 100ns)。Kind 非 UTC 时 ToFileTimeUtc 会先换算。
    private static long ToFileTime(DateTime utc)
    {
        try
        {
            return utc.ToFileTimeUtc();
        }
        catch
        {
            return 0;   // 时间非法(如 1601 前)时给 0,别抛
        }
    }

    // 只读浏览常用固定值
    private const byte FileOpened = 1;                              // CREATE 的 Information
    private const uint StatusInvalidInfoClass = 0xC0000003;        // STATUS_INVALID_INFO_CLASS
    private const uint StatusMediaWriteProtected = 0xC00000A2;     // 只读导出,写请求一律挡

    public void Dispose()
    {
        foreach (var h in _handles.Values)
            h.Stream?.Dispose();
        _handles.Clear();
    }
}
