using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// rdpdr 文件系统设备的后端:把服务端下发的设备 I/O 请求(IRP)映射到本地磁盘。
/// 默认**只读**浏览(<c>writable=false</c>):任何 WRITE/SET/DELETE 一律回写保护。
/// 显式打开 <c>writable=true</c> 后才处理写入、截断、改属性/时间、改名与删除。
///
/// 职责边界:<see cref="RdpRdpdr"/> 只管字节怎么摆,这里管"这条 CREATE 开的是哪个本地路径、
/// 这个目录下一条是什么、这段偏移读出哪些字节"。RdpClient 收到 IRP 后整条交进来,拿到
/// (ioStatus, output) 再包成完成响应发回。
///
/// 安全:① 每个设备的根在宣告时就定死(如 id1→"C:\"),解析后的绝对路径必须仍落在该根之内,
/// 挡掉 "..\.." 往盘外钻;改名同样走这条校验;② 只在 driveRedirection 打开时构造,
/// 可写还要再开一道开关。
/// </summary>
public sealed class RdpRdpdrDrive : IDisposable
{
    // 设备 id → 本地根路径(带尾分隔符),建对象时按宣告顺序定好,之后只读。
    private readonly Dictionary<uint, string> _roots = new();

    // 服务端分配的 FileId → 打开的句柄。单线程(接收线程串行处理通道数据),无需加锁。
    private readonly Dictionary<uint, Handle> _handles = new();
    private readonly bool _writable;
    private uint _nextFileId = 1;

    /// <param name="deviceRoots">设备 id → 本地根目录。</param>
    /// <param name="writable">false(默认)时是只读导出;true 时允许写入/改属性/改名/删除。</param>
    public RdpRdpdrDrive(IReadOnlyDictionary<uint, string> deviceRoots, bool writable = false)
    {
        _writable = writable;
        foreach (var (id, root) in deviceRoots)
            _roots[id] = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    }

    private sealed class Handle
    {
        public string FullPath = string.Empty;
        public bool IsDir;
        public FileStream? Stream;                       // 文件读写
        public List<RdpRdpdr.DirEntry>? Entries;         // 目录枚举快照
        public int Cursor;                               // 枚举游标(下一条)
        public bool DeletePending;                       // SET_DISPOSITION 标记,关闭时删
        public bool DeleteOnClose;                       // CREATE 时带的 FILE_DELETE_ON_CLOSE
    }

    /// <summary>
    /// 处理一条 I/O 请求。返回 false 表示连请求头都解析不动(极少),交调用方回通用错误。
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
            case RdpRdpdr.MjWrite:
                return HandleWrite(irp, out ioStatus, out output);
            case RdpRdpdr.MjQueryVolumeInformation:
                return HandleQueryVolume(irp, out ioStatus, out output);
            case RdpRdpdr.MjQueryInformation:
                return HandleQueryInformation(irp, out ioStatus, out output);
            case RdpRdpdr.MjSetInformation:
                return HandleSetInformation(irp, out ioStatus, out output);
            case RdpRdpdr.MjDirectoryControl:
                return HandleDirectoryControl(irp, out ioStatus, out output);
            case RdpRdpdr.MjDeviceControl:
                output = RdpRdpdr.BuildDeviceControlResponse();
                return true;
            case RdpRdpdr.MjLockControl:
                output = new byte[4];   // Length=0,按成功静音(照 FreeRDP silent_ignore)
                return true;
            case RdpRdpdr.MjFlushBuffers:
                if (_writable && _handles.TryGetValue(irp.FileId, out var flushHandle))
                {
                    try
                    {
                        flushHandle.Stream?.Flush();
                    }
                    catch
                    {
                        // 落盘失败不当成协议错误,写入本身已回报成功
                    }
                }
                output = new byte[4];   // Length=0,按成功静音(照 FreeRDP silent_ignore)
                return true;
            case RdpRdpdr.MjSetVolumeInformation:
                if (!_writable)
                {
                    ioStatus = RdpRdpdr.StatusMediaWriteProtected;   // 只读导出
                    output = new byte[4];
                    return true;
                }
                output = new byte[4];   // 改卷标不落盘,按成功静音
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
        var wantsDir = (req.CreateOptions & RdpRdpdr.CreateOptionDirectoryFile) != 0;
        var createOnly = req.Disposition == RdpRdpdr.DispositionCreate;

        if (!isDir && !isFile)
        {
            if (!_writable || req.Disposition == RdpRdpdr.DispositionOpen)
            {
                // 打开不存在的路径:回"对象名不存在",Explorer 靠它做存在性判断。不建句柄。
                ioStatus = RdpRdpdr.StatusObjectNameNotFound;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }

            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
            {
                ioStatus = RdpRdpdr.StatusObjectPathNotFound;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }

            try
            {
                if (wantsDir)
                {
                    Directory.CreateDirectory(full);
                    isDir = true;
                }
                else
                {
                    using (File.Create(full)) { }
                    isFile = true;
                }
            }
            catch (UnauthorizedAccessException)
            {
                ioStatus = RdpRdpdr.StatusAccessDenied;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
            catch (IOException)
            {
                ioStatus = RdpRdpdr.StatusUnsuccessful;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
        }
        else
        {
            if (createOnly)
            {
                // FILE_CREATE:已存在就撞名
                ioStatus = RdpRdpdr.StatusObjectNameCollision;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
            if (isDir && (req.CreateOptions & RdpRdpdr.CreateOptionNonDirectoryFile) != 0)
            {
                ioStatus = RdpRdpdr.StatusFileIsADirectory;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
            if (isFile && wantsDir)
            {
                ioStatus = RdpRdpdr.StatusNotADirectory;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
        }

        var id = _nextFileId++;
        var handle = new Handle
        {
            FullPath = full,
            IsDir = isDir,
            DeleteOnClose = _writable && (req.CreateOptions & RdpRdpdr.CreateOptionDeleteOnClose) != 0,
        };
        if (isFile)
        {
            try
            {
                if (_writable && WantsWrite(in req))
                {
                    handle.Stream = new FileStream(full, FileMode.Open, FileAccess.ReadWrite,
                        FileShare.ReadWrite | FileShare.Delete);
                    if (req.Disposition is RdpRdpdr.DispositionOverwrite
                        or RdpRdpdr.DispositionOverwriteIf or RdpRdpdr.DispositionSupersede)
                        handle.Stream.SetLength(0);
                }
                else
                {
                    handle.Stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                }
            }
            catch (UnauthorizedAccessException)
            {
                ioStatus = RdpRdpdr.StatusAccessDenied;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
            catch (IOException)
            {
                ioStatus = RdpRdpdr.StatusSharingViolation;
                output = RdpRdpdr.BuildCreateResponse(0, 0);
                return true;
            }
        }
        _handles[id] = handle;

        output = RdpRdpdr.BuildCreateResponse(id, FileOpened);
        return true;
    }

    private static bool WantsWrite(in RdpRdpdr.CreateRequest req)
    {
        const uint mask = RdpRdpdr.AccessGenericWrite | RdpRdpdr.AccessGenericAll |
                          RdpRdpdr.AccessFileWriteData | RdpRdpdr.AccessFileAppendData |
                          RdpRdpdr.AccessDelete;
        return (req.DesiredAccess & mask) != 0 ||
               req.Disposition is RdpRdpdr.DispositionOverwrite
                   or RdpRdpdr.DispositionOverwriteIf or RdpRdpdr.DispositionSupersede;
    }

    private bool HandleClose(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = RdpRdpdr.BuildCloseResponse();
        if (_handles.TryGetValue(irp.FileId, out var handle))
        {
            try
            {
                handle.Stream?.Dispose();
            }
            catch
            {
                // 关句柄失败无从补救,下面照常收尾
            }
            handle.Stream = null;
            _handles.Remove(irp.FileId);

            if (handle.DeletePending || handle.DeleteOnClose)
                TryDeleteOnClose(handle);
        }
        return true;
    }

    private static void TryDeleteOnClose(Handle handle)
    {
        try
        {
            if (handle.IsDir)
            {
                if (Directory.Exists(handle.FullPath) &&
                    !Directory.EnumerateFileSystemEntries(handle.FullPath).Any())
                    Directory.Delete(handle.FullPath);
            }
            else if (File.Exists(handle.FullPath))
            {
                File.Delete(handle.FullPath);
            }
        }
        catch
        {
            // 删除失败(只读/被占用)不报错:关闭本身是成功的
        }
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

    private bool HandleWrite(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (!_writable)
        {
            ioStatus = RdpRdpdr.StatusMediaWriteProtected;
            return true;
        }
        if (!RdpRdpdr.TryReadWrite(irp.Extra, out var req))
        {
            ioStatus = RdpRdpdr.StatusInvalidParameter;
            return true;
        }
        if (!_handles.TryGetValue(irp.FileId, out var handle) || handle.IsDir)
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }
        if (handle.Stream is null || !handle.Stream.CanWrite)
        {
            ioStatus = RdpRdpdr.StatusAccessDenied;
            return true;
        }
        if (req.Data.Length > 0x00800000 || req.Offset > long.MaxValue)
        {
            ioStatus = RdpRdpdr.StatusInvalidParameter;
            return true;
        }

        try
        {
            handle.Stream.Seek((long)req.Offset, SeekOrigin.Begin);
            handle.Stream.Write(req.Data, 0, req.Data.Length);
            output = RdpRdpdr.BuildWriteResponse((uint)req.Data.Length);
        }
        catch (IOException ex) when (IsDiskFull(ex))
        {
            ioStatus = RdpRdpdr.StatusDiskFull;
            output = new byte[4];
        }
        catch (UnauthorizedAccessException)
        {
            ioStatus = RdpRdpdr.StatusAccessDenied;
            output = new byte[4];
        }
        catch
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            output = new byte[4];
        }
        return true;
    }

    private static bool IsDiskFull(IOException ex)
    {
        // Windows ERROR_DISK_FULL=112 / ERROR_HANDLE_DISK_FULL=39;Unix ENOSPC=28
        var code = ex.HResult & 0xFFFF;
        return code is 112 or 39 or 28;
    }

    private bool HandleSetInformation(in RdpRdpdr.IoRequest irp, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (!_writable)
        {
            ioStatus = RdpRdpdr.StatusMediaWriteProtected;
            return true;
        }
        if (!RdpRdpdr.TryReadSetInformation(irp.Extra, out var req) ||
            !_handles.TryGetValue(irp.FileId, out var handle))
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            return true;
        }

        try
        {
            switch (req.InformationClass)
            {
                case RdpRdpdr.FileInfoBasic:
                    return ApplyBasicInformation(handle, req.Data, out ioStatus, out output);

                case RdpRdpdr.FileInfoEndOfFile:
                {
                    if (req.Data.Length < 8)
                    {
                        ioStatus = RdpRdpdr.StatusInvalidParameter;
                        break;
                    }
                    if (handle.IsDir)
                    {
                        ioStatus = RdpRdpdr.StatusFileIsADirectory;
                        break;
                    }
                    if (handle.Stream is null || !handle.Stream.CanWrite)
                    {
                        ioStatus = RdpRdpdr.StatusAccessDenied;
                        break;
                    }
                    var eof = BinaryPrimitives.ReadInt64LittleEndian(req.Data);
                    if (eof < 0)
                    {
                        ioStatus = RdpRdpdr.StatusInvalidParameter;
                        break;
                    }
                    handle.Stream.SetLength(eof);
                    output = RdpRdpdr.BuildSetInformationResponse();
                    break;
                }

                case RdpRdpdr.FileInfoAllocation:
                    if (req.Data.Length < 8)
                    {
                        ioStatus = RdpRdpdr.StatusInvalidParameter;
                        break;
                    }
                    // 分配大小只是预占提示,不改 EOF:直接成功
                    output = RdpRdpdr.BuildSetInformationResponse();
                    break;

                case RdpRdpdr.FileInfoDisposition:
                {
                    var delete = req.Data.Length == 0 || req.Data[0] != 0;
                    if (delete)
                    {
                        if (handle.IsDir)
                        {
                            if (Directory.Exists(handle.FullPath) &&
                                Directory.EnumerateFileSystemEntries(handle.FullPath).Any())
                            {
                                ioStatus = RdpRdpdr.StatusDirectoryNotEmpty;
                                break;
                            }
                        }
                        else
                        {
                            if (File.Exists(handle.FullPath) &&
                                (File.GetAttributes(handle.FullPath) & FileAttributes.ReadOnly) != 0)
                            {
                                ioStatus = RdpRdpdr.StatusAccessDenied;
                                break;
                            }
                            try
                            {
                                handle.Stream?.Flush();
                            }
                            catch
                            {
                                // 刷盘失败留给真正写入时再报
                            }
                        }
                    }
                    handle.DeletePending = delete;
                    output = RdpRdpdr.BuildSetInformationResponse();
                    break;
                }

                case RdpRdpdr.FileInfoRename:
                    return ApplyRename(irp.DeviceId, handle, req.Data, out ioStatus, out output);

                default:
                    ioStatus = RdpRdpdr.StatusNotSupported;
                    break;
            }
        }
        catch (UnauthorizedAccessException)
        {
            ioStatus = RdpRdpdr.StatusAccessDenied;
            output = new byte[4];
        }
        catch (DirectoryNotFoundException)
        {
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            output = new byte[4];
        }
        catch (FileNotFoundException)
        {
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            output = new byte[4];
        }
        catch (IOException)
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            output = new byte[4];
        }
        catch
        {
            ioStatus = RdpRdpdr.StatusUnsuccessful;
            output = new byte[4];
        }
        return true;
    }

    // FILE_BASIC_INFORMATION:4×FILETIME(36 字节里的前 32)+ Attributes(4)。
    // 时间 0 或 -1 表示"不改";ChangeTime 非 0 时按 FreeRDP 的做法顶替 LastWriteTime。
    private bool ApplyBasicInformation(Handle handle, byte[] data, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];
        if (data.Length < 36)
        {
            ioStatus = RdpRdpdr.StatusInvalidParameter;
            return true;
        }

        var creation = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(0));
        var lastAccess = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(8));
        var lastWrite = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(16));
        var change = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(24));
        var attrs = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(32));

        if (change is not 0 and not -1)
            lastWrite = change;

        if (handle.IsDir)
        {
            if (Directory.Exists(handle.FullPath))
            {
                if (TryFileTime(creation, out var ct))
                    TrySetTime(() => Directory.SetCreationTimeUtc(handle.FullPath, ct));
                if (TryFileTime(lastAccess, out var at))
                    TrySetTime(() => Directory.SetLastAccessTimeUtc(handle.FullPath, at));
                if (TryFileTime(lastWrite, out var wt))
                    TrySetTime(() => Directory.SetLastWriteTimeUtc(handle.FullPath, wt));
            }
        }
        else if (File.Exists(handle.FullPath))
        {
            if (TryFileTime(creation, out var ct))
                TrySetTime(() => File.SetCreationTimeUtc(handle.FullPath, ct));
            if (TryFileTime(lastAccess, out var at))
                TrySetTime(() => File.SetLastAccessTimeUtc(handle.FullPath, at));
            if (TryFileTime(lastWrite, out var wt))
                TrySetTime(() => File.SetLastWriteTimeUtc(handle.FullPath, wt));
        }
        else
        {
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            return true;
        }

        // 属性位:只落常见的几位;平台不支持的位吞掉异常。
        if (attrs != 0)
        {
            try
            {
                var current = handle.IsDir
                    ? new DirectoryInfo(handle.FullPath).Attributes
                    : File.GetAttributes(handle.FullPath);
                var wanted = FileAttributes.Normal;
                if ((attrs & RdpRdpdr.FileAttrReadonly) != 0) wanted |= FileAttributes.ReadOnly;
                if ((attrs & RdpRdpdr.FileAttrHidden) != 0) wanted |= FileAttributes.Hidden;
                if ((attrs & RdpRdpdr.FileAttrSystem) != 0) wanted |= FileAttributes.System;
                if ((attrs & 0x00000020) != 0) wanted |= FileAttributes.Archive;   // FILE_ATTRIBUTE_ARCHIVE
                if ((current & FileAttributes.Directory) != 0) wanted |= FileAttributes.Directory;
                File.SetAttributes(handle.FullPath, wanted);
            }
            catch (PlatformNotSupportedException)
            {
                // Unix 上隐藏位之类的概念不同,忽略
            }
            catch (UnauthorizedAccessException)
            {
                ioStatus = RdpRdpdr.StatusAccessDenied;
                return true;
            }
            catch (IOException)
            {
                // 属性设置失败不改写操作本身的结果
            }
        }

        output = RdpRdpdr.BuildSetInformationResponse();
        return true;
    }

    private static void TrySetTime(Action set)
    {
        try
        {
            set();
        }
        catch
        {
            // 某些文件系统/平台不支持改某个时间,忽略
        }
    }

    private static bool TryFileTime(long ft, out DateTime utc)
    {
        utc = default;
        if (ft == 0 || ft == -1)
            return false;
        try
        {
            utc = DateTime.FromFileTimeUtc(ft);
            return true;
        }
        catch
        {
            return false;
        }
    }

    // FILE_RENAME_INFORMATION:ReplaceIfExists(1) + RootDirectory(1) + FileNameLength(4) + UTF-16 新名。
    private bool ApplyRename(uint deviceId, Handle handle, byte[] data, out uint ioStatus, out byte[] output)
    {
        ioStatus = RdpRdpdr.StatusSuccess;
        output = new byte[4];

        if (data.Length < 6)
        {
            ioStatus = RdpRdpdr.StatusInvalidParameter;
            return true;
        }
        var replace = data[0] != 0;
        var nameLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(2));
        if (nameLength <= 0 || nameLength % 2 != 0 || 6 + nameLength > data.Length)
        {
            ioStatus = RdpRdpdr.StatusInvalidParameter;
            return true;
        }

        var newName = Encoding.Unicode.GetString(data, 6, nameLength).TrimEnd('\0');
        var target = Resolve(deviceId, newName);
        if (target is null)
        {
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            return true;
        }
        if (string.Equals(target.TrimEnd('\\'), handle.FullPath.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            output = RdpRdpdr.BuildSetInformationResponse();
            return true;
        }
        if (!string.Equals(Path.GetPathRoot(target), Path.GetPathRoot(handle.FullPath), StringComparison.OrdinalIgnoreCase))
        {
            ioStatus = RdpRdpdr.StatusObjectNameNotFound;
            return true;
        }
        var parent = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent))
        {
            ioStatus = RdpRdpdr.StatusObjectPathNotFound;
            return true;
        }

        try
        {
            if (Directory.Exists(target) || File.Exists(target))
            {
                if (!replace)
                {
                    ioStatus = RdpRdpdr.StatusObjectNameCollision;
                    return true;
                }
                if (handle.IsDir)
                {
                    ioStatus = RdpRdpdr.StatusObjectNameCollision;
                    return true;
                }
            }

            var old = handle.FullPath;
            if (handle.IsDir)
                Directory.Move(old, target);
            else
                File.Move(old, target, replace);
            handle.FullPath = target;
            output = RdpRdpdr.BuildSetInformationResponse();
        }
        catch (UnauthorizedAccessException)
        {
            ioStatus = RdpRdpdr.StatusAccessDenied;
            output = new byte[4];
        }
        catch (IOException)
        {
            ioStatus = RdpRdpdr.StatusSharingViolation;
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
                (ulong)size, 0, handle.IsDir, handle.DeletePending);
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

        var rel = rdpPath.Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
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
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootFull, comparison)
            && !string.Equals(combined.TrimEnd(Path.DirectorySeparatorChar),
                rootFull.TrimEnd(Path.DirectorySeparatorChar), comparison))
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

    public void Dispose()
    {
        foreach (var h in _handles.Values)
            h.Stream?.Dispose();
        _handles.Clear();
    }
}
