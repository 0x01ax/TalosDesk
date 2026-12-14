using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TalosDesk.Agent.Knowledge;
using TalosDesk.Sessions;

namespace TalosDesk.Agent;

/// <summary>
/// 审批层:模型裁判(带现场上下文与缓存)、本轮授权复用、审批卡片。
/// 判定口径本身在 ApprovalPolicy/CommandJudge,这里只负责「问、记、展示」。
/// </summary>
public partial class AgentPanel : UserControl
{

    /// <summary>会话级裁判缓存:同一条命令不重复问;失败不缓存,网络恢复后还能再判。</summary>
    private readonly JudgeCache _judgeCache = new();

    /// <summary>本回合已放行/已拒绝的操作:同一条命令重复出现时不再弹第二次卡。</summary>
    private readonly HashSet<string> _grantedThisTurn = new(StringComparer.Ordinal);
    private readonly HashSet<string> _deniedThisTurn = new(StringComparer.Ordinal);

    /// <summary>授权复用键:同一工具 + 同一参数算同一次操作。</summary>
    private static string ApprovalKey(string toolName, string? payload) =>
        toolName + "\n" + (payload ?? "").Trim();

    /// <summary>
    /// 裁判现场:活动会话与用户本轮请求。「重启 nginx」换到哪个主机、用户想干什么,
    /// 决定了它是常规操作还是意外副作用;只给一行命令,裁判只能猜。
    /// </summary>
    private static string JudgeContext(ToolContext context, string? requestText)
    {
        var parts = new List<string>();
        var pane = context.ActivePane();
        if (pane is not null)
        {
            var host = context.Sessions().FirstOrDefault(s => ReferenceEquals(s.Terminal, pane));
            if (host is not null)
                parts.Add($"活动会话: {host.Protocol} · {host.Title}");
        }

        if (!string.IsNullOrWhiteSpace(requestText))
        {
            var ask = requestText!.Trim().ReplaceLineEndings(" ");
            parts.Add("用户本轮请求: " + (ask.Length > 200 ? ask[..200] + "…" : ask));
        }

        return string.Join("\n", parts);
    }

    private async Task<CommandVerdict?> JudgeCachedAsync(
        string command, string? context, IChatClient client, CancellationToken ct)
    {
        // 缓存键带模型维度:换模型后判断尺度会变,不该沿用上一个模型的分类。
        var key = ActiveModelKey + "\n" + command;
        if (_judgeCache.TryGet(key, out var cached))
            return cached;
        var verdict = await CommandJudge.JudgeAsync(client, command, ct, context);
        if (verdict is not null)
            _judgeCache.Add(key, verdict);
        return verdict;
    }


    /// <summary>一步里单个工具调用的审批与执行计划:审批先一次问完,执行再按原序走。</summary>
    private sealed class ToolPlan(ToolCall call, string payload, string title)
    {
        public ToolCall Call { get; } = call;
        public string Payload { get; } = payload;
        public string Title { get; } = title;

        /// <summary>参数损坏等硬失败:不进审批,直接回失败结果。</summary>
        public string? Invalid { get; init; }

        /// <summary>本轮授权复用的键(工具 + 参数)。</summary>
        public string? Key { get; set; }

        /// <summary>风险定档:决定本轮授权能否跨步复用。</summary>
        public RiskAssessment? Risk { get; set; }

        public bool NeedsHuman { get; set; }
        public bool Approved { get; set; }

        /// <summary>本轮已拒绝过完全相同的操作:不弹卡,直接回绝。</summary>
        public bool PreDenied { get; set; }

        public string? JudgeNote { get; set; }
        public string? JudgeReason { get; set; }
    }

    private void AddNotice(string text)
    {
        var line = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        line.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        Dialog.Children.Add(line);
        ScrollToEnd();
    }

    /// <summary>
    /// 一步里多条需要人确认的操作:合成一张卡,一次决定全批。
    /// 拒绝就是全不做 —— 分批做要留给用户重新下指令,不该在这里替他想。
    /// </summary>
    private Task<bool> AskApprovalManyAsync(
        IReadOnlyList<(string Title, string Detail, string? Reason)> items, CancellationToken ct)
    {
        var body = new StringBuilder();
        for (var i = 0; i < items.Count; i++)
        {
            body.Append(i + 1).Append('.');
            if (items[i].Title != "命令执行确认")
                body.Append(' ').Append(items[i].Title);
            body.Append('\n').Append(items[i].Detail.Trim());
            // 每条带上定档理由:一张卡里混着不同风险的操作,理由要能一眼对上号。
            if (!string.IsNullOrWhiteSpace(items[i].Reason))
                body.Append("\n助手判定: ").Append(items[i].Reason!.Trim());
            body.Append("\n\n");
        }

        return ShowApprovalCard($"本步 {items.Count} 项操作确认", body.ToString().TrimEnd(), null, ct);
    }

    /// <summary>
    /// 审批卡片。文案正式简洁:「命令执行确认」/「允许」/「拒绝」。
    /// 停止(ct 取消)时按拒绝处理,不让循环卡在等人上。
    /// </summary>
    private Task<bool> AskApprovalAsync(string title, string toolName, string detail, CancellationToken ct, string? reason = null)
    {
        var body = toolName == "run_command" || SftpTools.IsSftpTool(toolName)
            ? detail
            : $"{toolName}\n{detail}";
        return ShowApprovalCard(title, body, reason, ct);
    }

    /// <summary>卡片本体:标题 + 可滚动的明细 + 允许/拒绝;单条与多批共用。</summary>
    private async Task<bool> ShowApprovalCard(string title, string detail, string? reason, CancellationToken ct)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6),
        };
        titleText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var detailText = new TextBlock
        {
            Text = detail,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        detailText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        detailText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

        // 长命令/长参数要能全看完再决定:限高交给滚动视口,不把文字直接裁掉。
        var detailViewport = new ScrollViewer
        {
            Content = detailText,
            MaxHeight = 220,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        var approve = MakeButton("允许", "AccentFillBrush");
        var reject = MakeButton("拒绝", null);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 8, 0, 0),
        };
        buttons.Children.Add(reject);
        buttons.Children.Add(approve);

        var stack = new StackPanel();
        stack.Children.Add(titleText);
        stack.Children.Add(detailViewport);
        if (!string.IsNullOrWhiteSpace(reason))
        {
            var reasonText = new TextBlock
            {
                Text = "助手判定: " + reason,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            };
            reasonText.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            stack.Children.Add(reasonText);
        }
        stack.Children.Add(buttons);

        var card = new Border
        {
            Child = stack,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 8, 8),
        };
        card.SetResourceReference(Border.BorderBrushProperty, "LineStrongBrush");
        card.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");

        void Finish(bool ok)
        {
            if (completion.Task.IsCompleted)
                return;

            buttons.Visibility = Visibility.Collapsed;

            var verdict = new TextBlock
            {
                Text = ok ? "已允许" : "已拒绝",
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 6, 0, 0),
            };
            verdict.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            stack.Children.Add(verdict);

            ScrollToEnd();
            completion.TrySetResult(ok);
        }

        approve.Click += (_, _) => Finish(true);
        reject.Click += (_, _) => Finish(false);
        using var registration = ct.Register(() => Dispatcher.Invoke(() => Finish(false)));

        Dialog.Children.Add(card);
        // 审批是要人动手的,必须拉到眼前,不看阅读位置。
        ScrollToEnd(force: true);
        return await completion.Task;
    }

    private Button MakeButton(string text, string? backgroundKey)
    {
        var button = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 4),
            Margin = new Thickness(6, 0, 0, 0),
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        if (backgroundKey is not null)
            button.SetResourceReference(Control.BackgroundProperty, backgroundKey);
        return button;
    }

}
