using System.Collections.ObjectModel;
using Avalonia.Threading;

namespace TalosDesk.Ssh;

/// <summary>一次文件传输的记录。</summary>
/// <param name="Id">这次传输的稳定标识。</param>
/// <param name="Title">一句话说明(往哪传、传什么)。</param>
/// <param name="Direction">上传 / 下载。</param>
/// <param name="StartedAt">开始时间。</param>
/// <param name="Bytes">总字节数(还在传的时候是已传的)。</param>
/// <param name="Total">总字节数,未知时是 0。</param>
/// <param name="State">进行中 / 完成 / 失败。</param>
/// <param name="Error">失败原因。</param>
/// <param name="TicketId">关联的强校验续传 checkpoint;没有 checkpoint 时为空。</param>
public sealed record TransferRecord(
    string Id,
    string Title,
    string Direction,
    DateTime StartedAt,
    long Bytes,
    long Total,
    string State,
    string Error = "",
    string TicketId = "")
{
    /// <summary>开一条新记录。</summary>
    public static TransferRecord Create(string title, string direction, long total = 0, string ticketId = "") =>
        new(Guid.NewGuid().ToString("N"), title, direction, DateTime.Now, 0, total, "进行中", "", ticketId);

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
/// 全局传输流水(对齐 WPF 壳 Ssh/TransferJournal.cs)。
///
/// 它不负责调度,只负责记账:谁在传、传到哪,都还是各自那两条连接管。
/// 传输在后台线程跑,而 Records 是 ObservableCollection,订阅它的 TransfersPanel
/// 收到通知后会直接重建控件 —— 所以集合改动统一回到 UI 线程上做。
/// </summary>
public static class TransferJournal
{
    /// <summary>最近多少条。多了没意义 —— 用户看的是刚才那几个。</summary>
    private const int Max = 100;

    /// <summary>流水本体。</summary>
    public static ObservableCollection<TransferRecord> Records { get; } = new();

    /// <summary>在 UI 线程上做一件事;已经在 UI 线程就直接做。</summary>
    private static void OnUiThread(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return;
        }

        Dispatcher.UIThread.Post(action);
    }

    /// <summary>开始一次传输,返回这条记录的键(用来更新进度)。</summary>
    public static TransferRecord Start(string title, string direction, long total = 0, string ticketId = "")
    {
        var record = TransferRecord.Create(title, direction, total, ticketId);
        OnUiThread(() =>
        {
            Records.Insert(0, record);

            while (Records.Count > Max)
                Records.RemoveAt(Records.Count - 1);
        });

        return record;
    }

    /// <summary>更新一条记录的进度。按 Id 找到记录再改。</summary>
    public static void Report(TransferRecord record, long done, long total)
    {
        Update(record, r => r with { Bytes = done, Total = total, State = "进行中" });
    }

    /// <summary>把传输记录关联到 checkpoint;记录已结束时仍保留这个审计标识。</summary>
    public static void BindTicket(TransferRecord record, string ticketId)
    {
        if (string.IsNullOrWhiteSpace(ticketId))
            return;
        Update(record, r => r with { TicketId = ticketId });
    }

    /// <summary>标记一条记录结束。</summary>
    public static void Finish(TransferRecord record, bool ok, string error = "")
    {
        Update(record, r => r with { State = ok ? "完成" : "失败", Error = error });
    }

    /// <summary>按 Id 找出一条记录,套上改动写回去。</summary>
    private static void Update(TransferRecord record, Func<TransferRecord, TransferRecord> change)
    {
        OnUiThread(() =>
        {
            for (var i = 0; i < Records.Count; i++)
            {
                if (Records[i].Id != record.Id)
                    continue;

                Records[i] = change(Records[i]);
                return;
            }
        });
    }

    /// <summary>清掉已经结束的记录。</summary>
    public static void ClearFinished()
    {
        OnUiThread(() =>
        {
            for (var i = Records.Count - 1; i >= 0; i--)
            {
                if (Records[i].State != "进行中")
                    Records.RemoveAt(i);
            }
        });
    }
}
