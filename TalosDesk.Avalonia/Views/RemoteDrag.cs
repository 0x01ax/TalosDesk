using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace TalosDesk.Views;

/// <summary>拖拽里带的那份远端信息(远端条目在本机并不存在,只能打包带走)。</summary>
internal sealed record RemoteDragPayload(string FullPath, string Name, bool IsDirectory, long Size);

/// <summary>
/// 本机 / 远端两栏之间的拖拽载荷。
///
/// 【为什么单独拿出来】
/// SFTP 页面和会话底部那条文件面板各有一栏,两边互拖是常态 ——
/// 格式必须对得上。以前各写一份常量,改一处忘一处就成了「拖过去没反应」。
///
/// 【远端条目为什么不用文件路径】
/// 远端的东西在本机并不存在,给不出一个能直接读的本地路径,
/// 所以把「远端路径 + 名字 + 大小」打包带走,落到本机那一栏再照它去远端取。
/// </summary>
internal static class RemoteDrag
{
    /// <summary>远端条目(可能一次好几个,单个也包成数组,两栏共用一种形状)。</summary>
    public static readonly DataFormat<RemoteDragPayload[]> Entries =
        DataFormat.CreateInProcessFormat<RemoteDragPayload[]>("TalosDesk.RemoteEntries");

    /// <summary>本机路径。文件格式之外另存一份,拖拽落点判定才不依赖平台实现。</summary>
    public static readonly DataFormat<string[]> LocalPaths =
        DataFormat.CreateInProcessFormat<string[]>("TalosDesk.LocalPaths");

    private const double DragThreshold = 4;

    /// <summary>拖拽起手的阈值 —— 太松的话双击时手抖一下就成了拖拽,双击进目录就废了。</summary>
    public static double Threshold => DragThreshold;

    /// <summary>这份拖拽数据里有没有本机文件(自己拖的看 LocalPaths,资源管理器来的看文件格式)。</summary>
    public static bool HasLocalFiles(IDataTransfer? data)
    {
        if (data is null)
            return false;

        return data.Contains(LocalPaths) || data.TryGetFiles() is { Length: > 0 };
    }

    /// <summary>取这份拖拽数据里的本机路径。</summary>
    public static string[] LocalFilesOf(IDataTransfer? data)
    {
        if (data is null)
            return Array.Empty<string>();

        if (data.TryGetValue(LocalPaths) is { Length: > 0 } paths)
            return paths;

        var files = data.TryGetFiles();
        if (files is null)
            return Array.Empty<string>();

        var result = new List<string>(files.Length);
        foreach (var item in files)
        {
            if (item.TryGetLocalPath() is { Length: > 0 } path)
                result.Add(path);
        }

        return result.ToArray();
    }

    /// <summary>取这份拖拽数据里的远端条目。</summary>
    public static RemoteDragPayload[] EntriesOf(IDataTransfer? data) =>
        data?.TryGetValue(Entries) ?? Array.Empty<RemoteDragPayload>();

    /// <summary>把远端条目包成拖拽数据。</summary>
    public static DataTransfer PackRemote(RemoteDragPayload[] payloads)
    {
        var item = new DataTransferItem();
        if (payloads.Length > 0)
        {
            item.Set(Entries, payloads);
            // 拖到本机别的程序里时,至少能拿到一行路径。
            item.SetText(payloads[0].FullPath);
        }

        var transfer = new DataTransfer();
        transfer.Add(item);
        return transfer;
    }

    /// <summary>
    /// 把本机路径包成拖拽数据。
    ///
    /// 除了自己的 LocalPaths,还要按文件格式放进去 —— 拖到资源管理器才认。
    /// 那一步要问平台要 IStorageItem,所以是异步的。
    /// </summary>
    public static async Task<DataTransfer> PackLocalAsync(string[] paths, IStorageProvider? storage)
    {
        var transfer = new DataTransfer();

        var main = new DataTransferItem();
        main.Set(LocalPaths, paths);
        if (paths.Length > 0)
            main.SetText(paths[0]);
        transfer.Add(main);

        if (storage is null)
            return transfer;

        foreach (var path in paths)
        {
            try
            {
                // 目录和文件是两个接口,得显式落到共同的 IStorageItem 上。
                IStorageItem? item = Directory.Exists(path)
                    ? await storage.TryGetFolderFromPathAsync(path)
                    : await storage.TryGetFileFromPathAsync(path);
                if (item is null)
                    continue;

                var fileItem = new DataTransferItem();
                fileItem.SetFile(item);
                transfer.Add(fileItem);
            }
            catch
            {
                // 拿不到 IStorageItem 只是拖不进资源管理器,自己这一对内拖不受影响。
            }
        }

        return transfer;
    }
}
