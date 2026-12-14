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
/// 会话与提示词:存档与用量、手动压缩、提示词润色、历史抽屉(搜索/删除/恢复/加载)。
/// </summary>
public partial class AgentPanel : UserControl
{

    // ---- 会话存档 ----

    private void SaveChat()
    {
        _saveTimer?.Stop();
        if (_history.Count == 0)
            return;

        // 消息入列后不再改:UI 线程只取浅快照,序列化与写盘挪后台,
        // 长对话不再在回合结尾顿 UI。链式串行保证后一次快照不被前一次盖掉。
        var session = new ChatSession
        {
            Id = _sessionId,
            Title = ChatStore.TitleFrom(_history),
            CreatedUtc = _createdUtc,
            Messages = _history.ToList(),
        };
        _saveChain = _saveChain.ContinueWith(_ => ChatStore.Save(session), TaskScheduler.Default);
        RefreshUsageLabel();
    }

    /// <summary>工具步之间的存档防抖:500ms 内的连续步只写一次盘;回合结束/切换/新建走 SaveChat 强制落。</summary>
    private void SaveChatSoon()
    {
        if (_saveTimer is null)
        {
            _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _saveTimer.Tick += (_, _) =>
            {
                _saveTimer!.Stop();
                SaveChat();
            };
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private void OnNewChat(object sender, RoutedEventArgs e)
    {
        if (_busy || _composing)
            return;

        SaveChat();
        _history.Clear();
        _toolResultIndex = null;
        Dialog.Children.Clear();
        ClearTurns();
        _sessionId = ChatStore.NewId();
        _createdUtc = DateTime.UtcNow;
        HistoryDrawer.Visibility = Visibility.Collapsed;
        _followBottom = true;
        // 附件属于上一条对话,换会话就丢掉,不再跟着新对话发出去。
        _attachments.Clear();
        RefreshAttachUi();
        AddNotice("已开始新对话。");
        RefreshUsageLabel();
    }

    // ---- 上下文用量 ----

    /// <summary>
    /// 当前会话的上下文占用:与裁剪/压缩同一口径(系统提示 + 历史,乘校准系数)。
    /// 芯片只算历史的话,显示「一半」时压缩已在 75% 阈值上触发,用户根本看不懂。
    /// </summary>
    private (int Used, int Window) ContextUsage()
    {
        var window = _settings.ActiveEndpoint().ContextWindow ?? Settings.DefaultContextWindow;
        var used = (int)((ContextTrimmer.PromptTokens(BuildSystemPrompt())
            + _history.Sum(ContextTrimmer.MessageTokens)) * TokenFactor);
        return (used, window);
    }

    private static string FmtK(int tokens) =>
        tokens >= 1000
            ? (tokens / 1000.0).ToString(tokens >= 100_000 ? "F0" : "F1") + "k"
            : tokens.ToString();

    /// <summary>发送按钮旁的小芯片:百分比 + 占用/窗口。存档时顺手刷。</summary>
    private void RefreshUsageLabel()
    {
        var (used, window) = ContextUsage();
        var pct = window > 0 ? used * 100 / window : 0;
        UsageLabel.Text = $"{pct}% {FmtK(used)}/{FmtK(window)}";
    }

    private void OnUsageClick(object sender, RoutedEventArgs e)
    {
        var (used, window) = ContextUsage();
        var pct = window > 0 ? used * 100 / window : 0;
        UsageDetail.Text = $"{pct}%  {FmtK(used)} / {FmtK(window)} 已用上下文";
        UsagePopup.IsOpen = true;

        // 弹层右缘对齐用量芯片/发送键这一组的右缘,贴着芯片上方弹,不盖对话区。
        UsagePopup.UpdateLayout();
        if (UsagePopup.Child is FrameworkElement content)
            UsagePopup.HorizontalOffset = BarRightHost.ActualWidth - content.ActualWidth;
    }

    private async void OnCompactNow(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        await CompactNowAsync();
    }

    /// <summary>手动压缩:不等阈值,直接把旧消息摘要掉。运行中不插手,免得和轮内读写撞车。</summary>
    private async Task CompactNowAsync()
    {
        if (_busy)
        {
            AddNotice("本轮运行中:每轮发送前会按阈值自动压缩,也可等本轮结束后再压。");
            return;
        }

        if (_history.Count < 4)
        {
            AddNotice("当前会话还很短,不需要压缩。");
            return;
        }

        var ep = _settings.ActiveEndpoint();
        var (old, recent) = ContextCompactor.Split(_history, ep.ContextWindow, ep.MaxOutputTokens, TokenFactor);
        if (old.Count == 0)
        {
            AddNotice("当前会话足够短,不需要压缩。");
            return;
        }

        AddNotice("正在压缩上下文…");
        var summary = await ContextCompactor.SummarizeAsync(ChatClients.Create(ep), old, CancellationToken.None);
        if (summary is null)
        {
            AddNotice("压缩失败:模型没返回摘要。");
            return;
        }

        _history.Clear();
        _history.Add(SummaryMessage(summary));
        _history.AddRange(recent);
        RedrawDialog();
        SaveChat();
        AddNotice("上下文已压缩。");
    }

    private void OnNewSessionFromPopup(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        OnNewChat(this, new RoutedEventArgs());
    }

    private async void OnOptimizePrompt(object sender, RoutedEventArgs e)
    {
        UsagePopup.IsOpen = false;
        await OptimizePromptAsync();
    }

    private const string OptimizeSystemPrompt = """
        你是提示词优化助手。把用户粗糙的输入改写成一条清晰、完整、可直接执行的指令:
        保留原始意图,补全目标、范围与期望输出,必要时加上约束;
        不要回答输入里的问题本身,只输出优化后的提示词,一段话。
        """;

    /// <summary>优化提示词:用对话框当前选的模型,把输入框里的粗糙想法改写成清晰指令。</summary>
    private async Task OptimizePromptAsync()
    {
        var text = Input.Text.Trim();
        if (text.Length == 0)
        {
            AddNotice("先在输入框写个大概想法,再点优化。");
            return;
        }

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        if (_optimizing)
            return;
        if (_busy)
        {
            AddNotice("本轮结束后再优化。");
            return;
        }
        _optimizing = true;
        _optimizeCts = new CancellationTokenSource();
        OptimizeButton.IsEnabled = false;
        UpdateActionButton();
        var original = text;
        try
        {
            var client = ChatClients.Create(_settings.ActiveEndpoint());
            var messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = OptimizeSystemPrompt },
                new() { Role = "user", Content = text },
            };
            var reply = await client.ChatAsync(messages, Array.Empty<ToolSpec>(), null, _optimizeCts.Token);
            var improved = reply.Content?.Trim();
            if (string.IsNullOrEmpty(improved))
            {
                AddNotice("优化失败:模型返回空内容。");
                return;
            }

            // 等待期间用户改过输入就不覆盖,免得吞掉人家刚敲的字。
            if (Input.Text.Trim() != original)
            {
                AddNotice("输入已修改,优化结果未覆盖。");
                return;
            }
            Input.Text = improved;
            Input.CaretIndex = Input.Text.Length;
            Input.Focus();
        }
        catch (OperationCanceledException)
        {
            AddNotice("已取消优化。");
        }
        catch (Exception ex)
        {
            AddNotice($"优化提示词失败: {ex.Message}");
        }
        finally
        {
            _optimizing = false;
            _optimizeCts?.Dispose();
            _optimizeCts = null;
            OptimizeButton.IsEnabled = true;
            UpdateActionButton();
        }
    }

    // ---- 历史抽屉 ----

    private void OnToggleHistory(object sender, RoutedEventArgs e)
    {
        if (HistoryDrawer.Visibility == Visibility.Visible)
        {
            HistoryDrawer.Visibility = Visibility.Collapsed;
            return;
        }

        HistorySearch.Clear();
        RefreshHistoryList("");
        HistoryDrawer.Visibility = Visibility.Visible;
        HistorySearch.Focus();
    }

    private void OnCloseHistory(object sender, RoutedEventArgs e) =>
        HistoryDrawer.Visibility = Visibility.Collapsed;

    private void OnHistorySearch(object sender, TextChangedEventArgs e)
    {
        HistorySearchHint.Visibility = HistorySearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 防抖:每敲一个字都全量搜一遍存档太贵,停手 300ms 再搜。
        if (_searchTimer is null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _searchTimer.Tick += (_, _) =>
            {
                _searchTimer!.Stop();
                RefreshHistoryList(HistorySearch.Text.Trim());
            };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void RefreshHistoryList(string query)
    {
        var text = query.Trim();
        if (text.Length == 0)
        {
            // 防御性再排一次:历史列表必须严格按更新时间倒序(最近活跃在最上),
            // 不依赖 ChatStore.List 的实现细节。
            BuildHistoryRows(ChatStore.List().OrderByDescending(s => s.UpdatedUtc).ToList());
            return;
        }

        // 全文搜索要扫全部存档:挪后台线程,回来时查询词变了就丢弃。
        // 正文走 ChatStore 的缓存索引,反复换词搜不再重读每个 JSON。
        _ = Task.Run(() =>
        {
            var matches = ChatStore.Search(text).OrderByDescending(s => s.UpdatedUtc).ToList();
            if (Dispatcher.HasShutdownStarted)
                return;
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                if (HistorySearch.Text.Trim() == text)
                    BuildHistoryRows(matches);
            }));
        });
    }

    private void BuildHistoryRows(IReadOnlyList<ChatSummary> items)
    {
        HistoryList.Children.Clear();
        // 刚删的那条先留一份在内存,列表顶上给一次「撤销」。
        if (_lastDeleted is { } deleted)
            HistoryList.Children.Add(BuildUndoRow(deleted));

        if (items.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = HistorySearch.Text.Trim().Length > 0 ? "没有匹配的对话。" : "还没有历史对话。",
                FontSize = 11.5,
                Margin = new Thickness(0, 4, 0, 0),
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            HistoryList.Children.Add(empty);
            return;
        }

        foreach (var item in items)
            HistoryList.Children.Add(BuildHistoryRow(item));
    }

    private Border BuildHistoryRow(ChatSummary summary)
    {
        var title = new TextBlock
        {
            Text = summary.Title,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var meta = new TextBlock
        {
            Text = $"{summary.UpdatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {summary.MessageCount} 条消息",
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var info = new StackPanel();
        info.Children.Add(title);
        info.Children.Add(meta);

        var remove = new Button
        {
            Content = "删除",
            FontSize = 11,
            Tag = summary.Id,
            VerticalAlignment = VerticalAlignment.Center,
        };
        remove.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        remove.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        remove.Click += OnDeleteChat;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(info);
        grid.Children.Add(remove);

        var row = new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
            Tag = summary.Id,
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        row.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");
        // 运行中不让切会话:删档也可能断掉正在写的那份;读附件中切走会丢附件,整行置灰。
        if (_busy || _optimizing || _composing)
        {
            row.IsEnabled = false;
            row.Opacity = 0.45;
        }
        row.MouseLeftButtonUp += OnLoadChat;
        return row;
    }

    private ChatSession? _lastDeleted;
    private DispatcherTimer? _undoTimer;

    /// <summary>删除后的撤销条:淡字一行,点「撤销」原样写回。</summary>
    private Border BuildUndoRow(ChatSession session)
    {
        var text = new TextBlock
        {
            Text = $"已删除「{session.Title}」",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var undo = new Button
        {
            Content = "撤销",
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
        };
        undo.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        undo.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        undo.Click += OnUndoDelete;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(undo, 1);
        grid.Children.Add(text);
        grid.Children.Add(undo);

        var row = new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineStrongBrush");
        row.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");
        return row;
    }

    private void OnDeleteChat(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id })
            return;

        var session = ChatStore.Load(id);
        // 存档读不出来也得能删掉,只是没法撤销。
        ChatStore.Delete(id);
        if (session is null)
        {
            RefreshHistoryList(HistorySearch.Text.Trim());
            return;
        }

        _lastDeleted = session;
        RefreshHistoryList(HistorySearch.Text.Trim());

        // 撤销只在手边留一会儿:8 秒后自己消失,列表回到干净状态。
        _undoTimer?.Stop();
        _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        var timer = _undoTimer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_undoTimer, timer))
                _undoTimer = null;
            _lastDeleted = null;
            RefreshHistoryList(HistorySearch.Text.Trim());
        };
        timer.Start();
    }

    private void OnUndoDelete(object sender, RoutedEventArgs e)
    {
        if (_lastDeleted is not { } session)
            return;

        _lastDeleted = null;
        _undoTimer?.Stop();
        _undoTimer = null;
        // 期间又聊着把它存回来了(当前会话被删后又继续问):以磁盘上的新版为准,不拿旧快照覆盖。
        if (ChatStore.Load(session.Id) is null)
            ChatStore.Save(session);
        RefreshHistoryList(HistorySearch.Text.Trim());
    }

    private void OnLoadChat(object sender, MouseButtonEventArgs e)
    {
        if (_busy || _composing || sender is not Border { Tag: string id })
            return;

        var session = ChatStore.Load(id);
        if (session is null)
            return;

        SaveChat();
        _history.Clear();
        _history.AddRange(session.Messages);
        _sessionId = session.Id;
        _createdUtc = session.CreatedUtc;
        RedrawDialog();
        HistoryDrawer.Visibility = Visibility.Collapsed;

        // 从搜索结果点进来的:直接把命中的那条摆到眼前。
        var query = HistorySearch.Text.Trim();
        if (query.Length > 0)
            LocateInDialog(query);
    }

    /// <summary>
    /// 搜索进入的会话:把第一处命中的消息滚到眼前并闪一下。
    /// 命中在没画出来的更早分块里时,以它为中心重画 —— 否则用户看到的是无关的一段。
    /// </summary>
    private void LocateInDialog(string query)
    {
        var index = _history.FindIndex(m =>
            m.Content?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        if (index < 0)
            return;

        if (index < _drawnStart)
            RedrawFrom(Math.Max(0, index - DrawChunk / 2));

        Dispatcher.InvokeAsync(() =>
        {
            var target = Dialog.Children.OfType<FrameworkElement>()
                .FirstOrDefault(e => e.Tag is int i && i == index);
            if (target is null)
                return;

            // 这是用户自己要求的定位,不恢复「跟随底部」,让他停在这一条上。
            _followBottom = false;
            target.BringIntoView();
            target.BeginAnimation(UIElement.OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(700)));
        }, DispatcherPriority.Loaded);
    }

}
