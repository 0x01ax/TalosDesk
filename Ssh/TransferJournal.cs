using System.Collections.ObjectModel;

namespace TalosDesk.Ssh;

/// <summary>一次文件传输的记录。</summary>
/// <param name="Title">一句话说明(往哪传、传什么)。</param>
/// <param name="Direction">上传 / 下载。</param>
/// <param name="StartedAt">开始时间。</param>
/// <param name="Bytes">总字节数(还在传的时候是已传的)。</param>
/// <param name="Total">总字节数,未知时是 0。</param>
/// <param name="State">进行中 / 完成 / 失败。</param>
/// <param name="Error">失败原因。</param>
public sealed record TransferRecord(
    string Title,
    string Direction,
    DateTime StartedAt,
    long Bytes,
    long Total,
    string State,
    string Error = "")
{
    /// <summary>传输方向:上传 / 下载。</summary>
    public bool IsUpload => Direction == "上传";

    /// <summary>百分比(0~100)。总量未知时给 0。</summary>
    public int Percent => Total > 0 ? (int)Math.Min(100, Bytes * 100 / Total) : 0;

    /// <summary>给界面用的一行摘要。</summary>
    public string Summary => State switch
    {
        "完成" => $"{HumanSize(Bytes)}",
        "失败" => Error,
        _ => Total > 0 ? $"{Percent}%  {HumanSize(Bytes)} / {HumanSize(Total)}" : HumanSize(Bytes),
    };

    internal static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };
}

/// <summary>
/// 全局传输流水。
///
/// 【为什么要一份全局的】
/// 文件传输现在有两个地方在做:工作区里的「文件传输」页面,和会话底部的文件面板。
/// 各自记各自的流水,用户就没有一个地方能看到「刚才都传了什么」。
/// 左边竖条上的「传输」那一格读的就是这份流水。
///
/// 【只是一份流水,不是队列】
/// 它不负责调度,只负责记账。所以谁在传、传到哪,都还是各自那两条连接管。
/// </summary>
public static class TransferJournal
{
    /// <summary>最近多少条。多了没意义 —— 用户看的是刚才那几个。</summary>
    private const int Max = 100;

    /// <summary>流水本体。</summary>
    public static ObservableCollection<TransferRecord> Records { get; } = new();

    /// <summary>开始一次传输,返回这条记录的键(用来更新进度)。</summary>
    public static TransferRecord Start(string title, string direction, long total = 0)
    {
        var record = new TransferRecord(title, direction, DateTime.Now, 0, total, "进行中");
        Records.Insert(0, record);

        while (Records.Count > Max)
            Records.RemoveAt(Records.Count - 1);

        return record;
    }

    /// <summary>更新一条记录的进度。键相同就算同一次传输。</summary>
    public static void Report(TransferRecord record, long done, long total)
    {
        var index = Records.IndexOf(record);
        if (index < 0)
            return;

        Records[index] = record with { Bytes = done, Total = total, State = "进行中" };
    }

    /// <summary>标记一条记录结束。</summary>
    public static void Finish(TransferRecord record, bool ok, string error = "")
    {
        var index = Records.IndexOf(record);
        if (index < 0)
            return;

        Records[index] = record with { State = ok ? "完成" : "失败", Error = error };
    }

    /// <summary>清掉已经结束的记录。</summary>
    public static void ClearFinished()
    {
        for (var i = Records.Count - 1; i >= 0; i--)
        {
            if (Records[i].State != "进行中")
                Records.RemoveAt(i);
        }
    }
}
