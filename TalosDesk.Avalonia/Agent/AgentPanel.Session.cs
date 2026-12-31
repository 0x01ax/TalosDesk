using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 会话与提示词:存档与用量、手动压缩、提示词润色、历史抽屉(搜索/删除/恢复/加载)。
/// 对齐 WPF 壳 Agent/AgentPanel.Session。
/// </summary>
internal sealed partial class AgentPanel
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
            // 空列表也要落盘:表示用户/模型把待办清空了,恢复时不能再从旧消息里找回旧的。
            Todos = _todos.ToList(),
            // 空列表同样落盘:表示本次会话没有改动过文件(不靠旧历史猜)。
            Changes = _changes.ToList(),
        };
        _saveChain = _saveChain.ContinueWith(_ => ChatStore.Save(session), TaskScheduler.Default);
        RefreshUsageLabel();
    }

    /// <summary>待办更新回调(update_todos 工具):整表覆盖界面清单并防抖落盘。</summary>
    private void OnTodosUpdated(IReadOnlyList<TodoItem> items)
    {
        _todos.Clear();
        foreach (var item in items)
            _todos.Add(new TodoItem { Content = item.Content, Status = item.Status });
        _todoPanel?.Update(_todos);
        SaveChatSoon();
    }

    /// <summary>
    /// 文件改动记录回调(SFTP 写类工具):合并进会话变更清单、刷新顶部变更条并防抖落盘。
    /// SFTP 在线程池执行,回调可能不在 UI 线程,统一切回来再碰控件。
    /// </summary>
    private void OnFileChanged(FileChange change)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnFileChanged(change));
            return;
        }
        FileChanges.Merge(_changes, change);
        _changesPanel?.Update(_changes);
        SaveChatSoon();
    }

    /// <summary>旧存档没存待办时,从最后一条 update_todos 调用参数里恢复。</summary>
    private static List<TodoItem> TodosFromHistory(IReadOnlyList<ChatMessage> messages)
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var message = messages[i];
            if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 })
                continue;
            for (var j = message.ToolCalls.Count - 1; j >= 0; j--)
            {
                var call = message.ToolCalls[j];
                if (call.Function.Name == TodoTools.Name
                    && TodoTools.TryParse(call.Function.Arguments, out var items, out _))
                    return items;
            }
        }
        return new List<TodoItem>();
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

    private void OnNewChat()
    {
        if (_busy || _composing)
            return;

        SaveChat();
        _history.Clear();
        _toolResultIndex = null;
        _dialog.Children.Clear();
        ClearTurns();
        _sessionId = ChatStore.NewId();
        _createdUtc = DateTime.UtcNow;
        _historyDrawer.IsVisible = false;
        _followBottom = true;
        // 附件属于上一条对话,换会话就丢掉,不再跟着新对话发出去。
        _attachments.Clear();
        RefreshAttachUi();
        _todos.Clear();
        _todoPanel.Update(_todos);
        _changes.Clear();
        _changesPanel.Update(_changes);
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
        if (_usageLabel is null)
            return;

        var (used, window) = ContextUsage();
        var pct = window > 0 ? used * 100 / window : 0;
        _usageLabel.Text = $"{pct}% {FmtK(used)}/{FmtK(window)}";
    }

    private void OnUsageClick()
    {
        var (used, window) = ContextUsage();
        var pct = window > 0 ? used * 100 / window : 0;
        _usageDetail.Text = Loc.T($"{pct}%  {FmtK(used)} / {FmtK(window)} 已用上下文");
        _usagePopup?.SetCurrentValue(Popup.IsOpenProperty, true);
    }

    /// <summary>手动压缩:不等阈值,直接把旧消息摘要掉。运行中不插手,免得和轮内读写撞车。</summary>
    private async Task CompactNowAsync()
    {
        _usagePopup?.SetCurrentValue(Popup.IsOpenProperty, false);

        if (_busy)
        {
            AddNotice(Loc.T("本轮运行中:每轮发送前会按阈值自动压缩,也可等本轮结束后再压。"));
            return;
        }

        if (_history.Count < 4)
        {
            AddNotice(Loc.T("当前会话还很短,不需要压缩。"));
            return;
        }

        var ep = _settings.ActiveEndpoint();
        var (old, recent) = ContextCompactor.Split(_history, ep.ContextWindow, ep.MaxOutputTokens, TokenFactor);
        if (old.Count == 0)
        {
            AddNotice(Loc.T("当前会话足够短,不需要压缩。"));
            return;
        }

        AddNotice(Loc.T("正在压缩上下文…"));
        var summary = await ContextCompactor.SummarizeAsync(ChatClients.Create(ep), old, CancellationToken.None);
        if (summary is null)
        {
            AddNotice(Loc.T("压缩失败:模型没返回摘要。"));
            return;
        }

        _history.Clear();
        _history.Add(SummaryMessage(summary));
        _history.AddRange(recent);
        RedrawDialog();
        SaveChat();
        AddNotice(Loc.T("上下文已压缩。"));
    }

    private void OnNewSessionFromPopup()
    {
        _usagePopup?.SetCurrentValue(Popup.IsOpenProperty, false);
        OnNewChat();
    }

    // ---- 提示词润色 ----

    private const string OptimizeSystemPrompt = """
        你是提示词优化助手。把用户粗糙的输入改写成一条清晰、完整、可直接执行的指令:
        保留原始意图,补全目标、范围与期望输出,必要时加上约束;
        不要回答输入里的问题本身,只输出优化后的提示词,一段话。
        """;

    private async void OnOptimizePrompt()
    {
        _usagePopup?.SetCurrentValue(Popup.IsOpenProperty, false);
        await OptimizePromptAsync();
    }

    /// <summary>优化提示词:用面板当前选的模型,把输入框里的粗糙想法改写成清晰指令。</summary>
    private async Task OptimizePromptAsync()
    {
        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0)
        {
            AddNotice(Loc.T("先在输入框写个大概想法,再点优化。"));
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
            AddNotice(Loc.T("本轮结束后再优化。"));
            return;
        }
        _optimizing = true;
        _optimizeCts = new CancellationTokenSource();
        _optimizeButton.IsEnabled = false;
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
                AddNotice(Loc.T("优化失败:模型返回空内容。"));
                return;
            }

            // 等待期间用户改过输入就不覆盖,免得吞掉人家刚敲的字。
            if ((_input.Text ?? "").Trim() != original)
            {
                AddNotice(Loc.T("输入已修改,优化结果未覆盖。"));
                return;
            }
            _input.Text = improved;
            _input.SelectionStart = _input.Text.Length;
            _input.SelectionEnd = _input.Text.Length;
            _input.CaretIndex = _input.Text.Length;
            _input.Focus();
        }
        catch (OperationCanceledException)
        {
            AddNotice(Loc.T("已取消优化。"));
        }
        catch (Exception ex)
        {
            AddNotice(Loc.T($"优化提示词失败: {ex.Message}"));
        }
        finally
        {
            _optimizing = false;
            _optimizeCts?.Dispose();
            _optimizeCts = null;
            _optimizeButton.IsEnabled = true;
            UpdateActionButton();
        }
    }

    // ---- 历史抽屉 ----

    private void OnToggleHistory()
    {
        if (_historyDrawer.IsVisible)
        {
            _historyDrawer.IsVisible = false;
            return;
        }

        _historySearch.Text = "";
        RefreshHistoryList("");
        _historyDrawer.IsVisible = true;
        _historySearch.Focus();
    }

    private void OnCloseHistory() => _historyDrawer.IsVisible = false;

    private void OnHistorySearch()
    {
        // 防抖:每敲一个字都全量搜一遍存档太贵,停手 300ms 再搜。
        if (_searchTimer is null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            _searchTimer.Tick += (_, _) =>
            {
                _searchTimer!.Stop();
                RefreshHistoryList((_historySearch.Text ?? "").Trim());
            };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>重画时按当前搜索词刷一遍(主题重建用)。</summary>
    private void RefreshHistoryList() => RefreshHistoryList((_historySearch.Text ?? "").Trim());

    private void RefreshHistoryList(string query)
    {
        var text = query.Trim();
        // 连空查询也走后台:开抽屉要把全部存档的首屏摘要解析一遍,几百条时
        // 在 UI 线程同步读会直接卡一下。回来时查询词变了就丢弃。
        // ChatStore 有摘要/正文缓存,反复开抽屉不重读盘。
        _ = Task.Run(() =>
        {
            var items = (text.Length == 0 ? ChatStore.List() : ChatStore.Search(text))
                .OrderByDescending(s => s.UpdatedUtc)
                .ToList();
            Dispatcher.UIThread.Post(() =>
            {
                if (((_historySearch.Text ?? "").Trim()) == text)
                    BuildHistoryRows(items);
            });
        });
    }

    private void BuildHistoryRows(IReadOnlyList<ChatSummary> items)
    {
        _historyList.Children.Clear();
        // 刚删的那条先留一份在内存,列表顶上给一次「撤销」。
        if (_lastDeleted is { } deleted)
            _historyList.Children.Add(BuildUndoRow(deleted));

        if (items.Count == 0)
        {
            var empty = ViewText.Plain(
                ((_historySearch.Text ?? "").Trim().Length > 0) ? Loc.T("没有匹配的对话。") : Loc.T("还没有历史对话。"),
                AgentUi.SecondaryFont, "TextFaintBrush");
            empty.Margin = new Thickness(0, 4, 0, 0);
            _historyList.Children.Add(empty);
            return;
        }

        foreach (var item in items)
            _historyList.Children.Add(BuildHistoryRow(item));
    }

    private Border BuildHistoryRow(ChatSummary summary)
    {
        var title = new TextBlock
        {
            Text = summary.Title,
            FontSize = AgentUi.BodyFont,
            TextWrapping = TextWrapping.Wrap,
            Foreground = Theming.ThemeLookup.Brush("TextBrush"),
        };

        var meta = new TextBlock
        {
            Text = Loc.T($"{summary.UpdatedUtc.ToLocalTime():yyyy-MM-dd HH:mm} · {summary.MessageCount} 条消息"),
            FontSize = AgentUi.SmallFont,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = Theming.ThemeLookup.Brush("TextFaintBrush"),
        };

        var info = new StackPanel();
        info.Children.Add(title);
        info.Children.Add(meta);

        var remove = new Button
        {
            Classes = { "flat" },
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Foreground = Theming.ThemeLookup.Brush("TextDimBrush"),
        };
        remove.Content = BoundGlyph(remove, "IconX", AgentUi.IconAction);
        BrightenOnHover(remove);
        ToolTip.SetTip(remove, Loc.T("删除"));
        Avalonia.Automation.AutomationProperties.SetName(remove, Loc.T("删除对话"));
        remove.Click += (_, _) => OnDeleteChat(summary.Id);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(info);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(remove);

        var row = new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            BorderBrush = Theming.ThemeLookup.Brush("LineBrush"),
            Background = Theming.ThemeLookup.Brush("BgInsetBrush"),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        // 运行中不让切会话:删档也可能断掉正在写的那份;读附件中切走会丢附件,整行置灰。
        if (_busy || _optimizing || _composing)
        {
            row.IsEnabled = false;
            row.Opacity = 0.45;
        }
        row.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                OnLoadChat(summary.Id);
        };
        return row;
    }

    private ChatSession? _lastDeleted;
    private DispatcherTimer? _undoTimer;

    /// <summary>删除后的撤销条:淡字一行,点「撤销」原样写回。</summary>
    private Border BuildUndoRow(ChatSession session)
    {
        var text = ViewText.Plain(Loc.T($"已删除「{session.Title}」"), AgentUi.MetaFont, "TextFaintBrush", wrap: false);
        text.VerticalAlignment = VerticalAlignment.Center;

        var undo = new Button
        {
            Classes = { "flat" },
            Content = Loc.T("撤销"),
            FontSize = AgentUi.MetaFont,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Foreground = Theming.ThemeLookup.Brush("TextDimBrush"),
        };
        undo.Click += (_, _) => OnUndoDelete();

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        Grid.SetColumn(undo, 1);
        grid.Children.Add(undo);

        return new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            BorderBrush = Theming.ThemeLookup.Brush("LineStrongBrush"),
            Background = Theming.ThemeLookup.Brush("BgInsetBrush"),
            Padding = new Thickness(10, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 6),
        };
    }

    private void OnDeleteChat(string id)
    {
        var session = ChatStore.Load(id);
        // 存档读不出来也得能删掉,只是没法撤销。
        ChatStore.Delete(id);
        if (session is null)
        {
            RefreshHistoryList();
            return;
        }

        _lastDeleted = session;
        RefreshHistoryList();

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
            RefreshHistoryList();
        };
        timer.Start();
    }

    private void OnUndoDelete()
    {
        if (_lastDeleted is not { } session)
            return;

        _lastDeleted = null;
        _undoTimer?.Stop();
        _undoTimer = null;
        // 期间又聊着把它存回来了(当前会话被删后又继续问):以磁盘上的新版为准,不拿旧快照覆盖。
        if (ChatStore.Load(session.Id) is null)
            ChatStore.Save(session);
        RefreshHistoryList();
    }

    private void OnLoadChat(string id)
    {
        if (_busy || _composing)
            return;

        var session = ChatStore.Load(id);
        if (session is null)
            return;

        SaveChat();
        _history.Clear();
        _history.AddRange(session.Messages);
        _sessionId = session.Id;
        _createdUtc = session.CreatedUtc;
        _todos.Clear();
        _todos.AddRange(session.Todos is not null ? session.Todos : TodosFromHistory(session.Messages));
        _todoPanel.Update(_todos);
        _changes.Clear();
        _changes.AddRange(session.Changes is not null ? session.Changes : FileChanges.FromHistory(session.Messages));
        _changesPanel.Update(_changes);
        RedrawDialog();
        _historyDrawer.IsVisible = false;

        // 从搜索结果点进来的:直接把命中的那条摆到眼前。
        var query = (_historySearch.Text ?? "").Trim();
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

        Dispatcher.UIThread.Post(() =>
        {
            var target = _dialog.Children.OfType<Control>().FirstOrDefault(e => e.Tag is int i && i == index);
            if (target is null)
                return;

            // 这是用户自己要求的定位,不恢复「跟随底部」,让他停在这一条上。
            _followBottom = false;
            target.BringIntoView();
            _ = FlashAsync(target);
        }, DispatcherPriority.Loaded);
    }

    /// <summary>定位闪一下:淡入时间不赌动画 API,两步透明度足够让人看见。</summary>
    private static async Task FlashAsync(Control target)
    {
        target.Opacity = 0.35;
        await Task.Delay(350);
        target.Opacity = 1;
    }
}
