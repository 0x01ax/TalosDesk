using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;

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
/// 全局传输流水。
///
/// 【为什么要一份全局的】
/// 文件传输现在有两个地方在做:工作区里的「文件传输」页面,和会话底部的文件面板。
/// 各自记各自的流水,用户就没有一个地方能看到「刚才都传了什么」。
/// 左边竖条上的「传输」那一格读的就是这份流水。
///
/// 【只是一份流水,不是队列】
/// 它不负责调度,只负责记账。所以谁在传、传到哪,都还是各自那两条连接管。
///
/// 【★ 为什么改集合必须回到 UI 线程】
/// 传输是在后台线程跑的(见 <c>SftpClient.Download</c> 里的 Task.Run)。
/// 而 <see cref="Records"/> 是个 <see cref="ObservableCollection"/>,
/// 订阅它的 <c>TransfersPanel</c> 收到通知后会直接重建 WPF 元素。
///
/// 之前 <see cref="Report"/> / <see cref="Finish"/> 是从后台线程直接改集合的,
/// 于是:
///   1. 集合的 <c>CollectionChanged</c> 在后台线程派发,
///      <c>TransfersPanel.Rebuild</c> 就在后台线程上摸 <c>List.Children</c> ——
///      WPF 直接抛「另一个线程拥有这个对象」;
///   2. 那个异常顺着 <c>progress</c> 回调从 <c>client.Download</c> 里冒出来,
///      被当成「下载失败」catch 住 —— 于是用户看到的是「下载失败」,
///      真实原因却是进度条更新时摸错了线程。
///
/// 所以这里统一把集合改动调度回 UI 线程。
/// </summary>
public static class TransferJournal
{
    /// <summary>最近多少条。多了没意义 —— 用户看的是刚才那几个。</summary>
    private const int Max = 100;

    /// <summary>流水本体。</summary>
    public static ObservableCollection<TransferRecord> Records { get; } = new();

    /// <summary>
    /// 在 UI 线程上做一件事。
    ///
    /// 已经在 UI 线程就直接做 —— 调度一次虽然也对,但多绕一圈,
    /// 而且「已经加载完再改集合」的时序会变,不好推理。
    /// </summary>
    private static void OnUiThread(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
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

    /// <summary>
    /// 更新一条记录的进度。键相同就算同一次传输。
    ///
    /// 【★ 为什么按 Id 找,不按整条记录找】
    /// 记录是 <c>record</c>(值相等语义)。进度一更新,集合里那条就换成了
    /// 「进度不同」的另一个实例 —— 用整条记录去找,第二次就找不到了:
    /// <c>IndexOf</c> 返回 -1,于是进度不再更新、<c>Finish</c> 变成空操作,
    /// 传输在流水里永远停在「进行中」。
    /// </summary>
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
