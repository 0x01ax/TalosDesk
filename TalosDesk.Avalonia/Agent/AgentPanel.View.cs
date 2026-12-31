using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 对话区的界面层:重绘与「加载更早」、消息气泡与操作按钮、轮次导航轨、排队清单、滚动跟随。
/// </summary>
internal sealed partial class AgentPanel
{
    /// <summary>单一形态按钮:发送 / 加入排队 / 停止。纯图标,排队数在清单里看。</summary>
    private void UpdateActionButton()
    {
        // 新对话会清空输入与当前会话:读附件与跑轮次期间都会丢状态,统一置灰。
        _newChatButton.IsEnabled = !_busy && !_optimizing && !_composing;

        // 已点停止、正等本轮收尾:置灰并说清在停,免得连点看不出有没有点上。
        if (_stopping)
        {
            SetAction("IconStop", Loc.T("正在停止"), "AccentBrush", "OnAccentBrush", fill: true, enabled: false);
            return;
        }

        // 读附件期间这颗键就是「取消读附件」:视觉端点卡住时不能让人被锁到超时。
        if (_composing)
        {
            SetAction("IconStop", Loc.T("取消"), "AccentBrush", "OnAccentBrush", fill: true);
            return;
        }
        if (_optimizing)
        {
            SetAction("IconStop", Loc.T("取消优化"), "AccentBrush", "OnAccentBrush", fill: true);
            return;
        }
        if (!_busy)
        {
            SetAction("IconSend", Loc.T("发送"), "AccentBrush", "OnAccentBrush");
            return;
        }

        // 运行中且已经敲了字:这颗键变成「加入排队」,点完入队输入框清空,自然变回停止。
        if ((_input.Text ?? "").Trim().Length > 0)
        {
            SetAction("IconQueue", Loc.T("加入排队"), "AccentFillBrush", "TextBrush");
            return;
        }

        SetAction("IconStop", _queue.Count > 0 ? Loc.T($"停止 · 排队 {_queue.Count}") : Loc.T("停止"),
            "AccentBrush", "OnAccentBrush", fill: true);
    }

    private void SetAction(string iconKey, string tip, string backgroundKey, string foregroundKey,
        bool fill = false, bool enabled = true)
    {
        _actionButton.IsEnabled = enabled;
        _actionButton.Content = BoundGlyph(_actionButton, iconKey, AgentUi.IconHeader, fill);
        ToolTip.SetTip(_actionButton, tip);
        AutomationProperties.SetName(_actionButton, tip);
        _actionButton.Background = ThemeLookup.Brush(backgroundKey);
        _actionButton.Foreground = ThemeLookup.Brush(foregroundKey);
    }

    // ---- 排队清单 ----

    private readonly List<AgentIcon> _queueSpinIcons = new();
    private DispatcherTimer? _queueSpinTimer;

    internal int QueueCount => _queue.Count;

    internal bool IsQueueItemGuiding(int index) =>
        index >= 0 && index < _queue.Count && _queue[index].IsGuiding;

    internal void EnqueueQueued(string text)
    {
        _queue.Add(new QueuedPrompt(text));
        RefreshQueueUi();
        UpdateActionButton();
    }

    /// <summary>重画排队清单:空就收起来;引导中的行右侧显示转圈等待图标。</summary>
    private void RefreshQueueUi()
    {
        _queueSpinIcons.Clear();
        _queuePanel.Children.Clear();
        if (_queue.Count == 0)
        {
            _queuePanel.IsVisible = false;
            SyncQueueSpinTimer();
            return;
        }

        _queuePanel.IsVisible = true;
        for (var i = 0; i < _queue.Count; i++)
            _queuePanel.Children.Add(BuildQueueRow(i));
        SyncQueueSpinTimer();
    }

    internal Border BuildQueueRow(int index)
    {
        var item = _queue[index];
        var summary = new TextBlock
        {
            Text = $"{index + 1}. {OneLine(item.Text)}",
            FontSize = AgentUi.SecondaryFont,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeLookup.Brush(item.IsGuiding ? "TextBrush" : "TextDimBrush"),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(summary);

        // 编辑/引导/删除:引导是把这条插进当前正在跑的这一轮,点完转圈等安全注入点,不再只是提到队首。
        var edit = MakeQueueButton("IconEdit", Loc.T("编辑"), () => EditQueueItem(index));
        edit.IsEnabled = !item.IsGuiding;
        Grid.SetColumn(edit, 1);
        grid.Children.Add(edit);

        var guide = MakeQueueButton("IconSend", Loc.T("引导"), () => GuideQueued(index));
        if (item.IsGuiding)
        {
            var spinner = new AgentIcon("IconSpinner", AgentUi.IconAction).WithBrush("AccentBrush");
            spinner.RenderTransformOrigin = RelativePoint.Center;
            spinner.RenderTransform = new RotateTransform();
            guide.Foreground = ThemeLookup.Brush("AccentBrush");
            guide.Content = spinner;
            _queueSpinIcons.Add(spinner);
        }
        Grid.SetColumn(guide, 2);
        grid.Children.Add(guide);

        var del = MakeQueueButton("IconX", Loc.T("移除"), () => RemoveQueued(index));
        Grid.SetColumn(del, 3);
        grid.Children.Add(del);

        var row = new Border
        {
            Child = grid,
            Background = Brushes.Transparent,
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        row.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left && !item.IsGuiding)
                EditQueueItem(index);
        };
        return row;
    }

    private void SyncQueueSpinTimer()
    {
        if (_queueSpinIcons.Count == 0)
        {
            _queueSpinTimer?.Stop();
            return;
        }

        _queueSpinTimer ??= CreateQueueSpinTimer();
        _queueSpinTimer.Start();
    }

    private DispatcherTimer CreateQueueSpinTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            foreach (var icon in _queueSpinIcons)
            {
                if (icon.RenderTransform is RotateTransform rotate)
                    rotate.Angle = (rotate.Angle + 30) % 360;
            }
        };
        return timer;
    }

    private static Button MakeQueueButton(string iconKey, string tooltip, Action onClick)
    {
        var button = new Button
        {
            Classes = { "flat" },
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };
        button.Content = BoundGlyph(button, iconKey, AgentUi.IconAction);
        BrightenOnHover(button);
        ToolTip.SetTip(button, tooltip);
        AutomationProperties.SetName(button, tooltip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private void RemoveQueued(int index)
    {
        if (index < 0 || index >= _queue.Count)
            return;

        _queue.RemoveAt(index);
        RefreshQueueUi();
        UpdateActionButton();
    }

    /// <summary>引导:标记后由当前轮在工具结果补齐后/答复后等安全边界注入,不等下一轮;重复点不重复入队。</summary>
    internal void GuideQueued(int index)
    {
        if (index < 0 || index >= _queue.Count)
            return;

        var item = _queue[index];
        if (item.IsGuiding)
            return;

        item.IsGuiding = true;
        RefreshQueueUi();
    }

    /// <summary>把已点引导的消息按原顺序合成一条取出并移出队列;没有引导项返回 null(只取一次)。</summary>
    internal string? TakeGuidingPrompts()
    {
        var texts = _queue.Where(q => q.IsGuiding).Select(q => q.Text).ToList();
        if (texts.Count == 0)
            return null;

        _queue.RemoveAll(q => q.IsGuiding);
        return string.Join("\n\n", texts);
    }

    /// <summary>点排队条目:拿出来回填输入框编辑;输入框原有的内容不丢,排到队尾。引导中的条目不动。</summary>
    private void EditQueueItem(int index)
    {
        if (index < 0 || index >= _queue.Count || _queue[index].IsGuiding)
            return;

        var picked = _queue[index].Text;
        _queue.RemoveAt(index);

        var current = (_input.Text ?? "").Trim();
        if (current.Length > 0)
            _queue.Add(new QueuedPrompt(current));

        _input.Text = picked;
        _input.SelectionStart = _input.Text.Length;
        _input.SelectionEnd = _input.Text.Length;
        _input.CaretIndex = _input.Text.Length;
        _input.Focus();
        RefreshQueueUi();
        UpdateActionButton();
    }

    /// <summary>排队摘要用:压成单行,过长截断。</summary>
    private static string OneLine(string text)
    {
        var s = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 60 ? s : s[..60] + Loc.T("…");
    }

    /// <summary>加载存档后重画对话:只画最近一块,长存档不再全量同步渲染冻 UI。</summary>
    private void RedrawDialog() => RedrawFrom(Math.Max(0, _history.Count - DrawChunk));

    private const int DrawChunk = 80;
    private int _drawnStart;
    private bool _suppressScroll;
    private int? _insertAt;
    private int? _turnInsertAt;

    /// <summary>
    /// 从 start 起画到末尾;顶部「加载更早」按块往前扩(头部插入,不重建已画部分)。
    /// 重画期间抑制逐条 ScrollToEnd,画完统一滚一次。
    /// </summary>
    private void RedrawFrom(int start)
    {
        start = Math.Clamp(start, 0, _history.Count);
        _suppressScroll = true;
        try
        {
            _dialog.Children.Clear();
            ClearTurns();
            _drawnStart = start;
            // 历史整体重画:结果索引跟着重建。
            _toolResultIndex = null;
            _timeline = null;
            _lastDrawnTimeline = null;
            _todoCard = null;

            if (start > 0)
                _dialog.Children.Add(MakeEarlierButton(start));

            for (var i = start; i < _history.Count; i++)
                DrawMessage(_history[i], i);
        }
        finally
        {
            _suppressScroll = false;
            // 重画后没有「本轮」可言,下一轮重新建组。
            _toolGroup = null;
            // 运行中重画(如压缩后):最后一条时间线就是当前轮,继续往里追加并保持展开。
            _timeline = _busy ? _lastDrawnTimeline : null;
            _timeline?.SetExpanded(true);
        }
        ScrollToEnd(force: true);
    }

    private Button MakeEarlierButton(int count)
    {
        var earlier = new Button
        {
            Classes = { "flat" },
            Content = Loc.T($"加载更早({count} 条)"),
            FontSize = AgentUi.SecondaryFont,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };
        earlier.Click += (_, _) => LoadEarlier();
        return earlier;
    }

    /// <summary>
    /// 加载更早:头部插入一块,已画元素不动;锚回原先第一条可见消息视线不跳,
    /// 轮次轨同步头部插入并重编号。
    /// </summary>
    private void LoadEarlier()
    {
        var newStart = Math.Max(0, _drawnStart - DrawChunk);
        if (newStart == _drawnStart)
            return;

        // 锚点:当前第一个带消息下标的元素(跳过按钮)。
        var anchor = _dialog.Children.OfType<Control>().FirstOrDefault(el => el.Tag is int);

        if (_drawnStart > 0 && _dialog.Children.Count > 0 && _dialog.Children[0] is Button old)
            _dialog.Children.Remove(old);

        var insertIndex = 0;
        if (newStart > 0)
        {
            _dialog.Children.Insert(0, MakeEarlierButton(newStart));
            insertIndex = 1;
        }

        _insertAt = insertIndex;
        _turnInsertAt = 0;
        _suppressScroll = true;
        _timeline = null;
        _lastDrawnTimeline = null;
        _todoCard = null;
        try
        {
            for (var i = newStart; i < _drawnStart; i++)
                DrawMessage(_history[i], i);
        }
        finally
        {
            _insertAt = null;
            _turnInsertAt = null;
            _suppressScroll = false;
            _toolGroup = null;
            _timeline = null;
            _lastDrawnTimeline = null;
            _todoCard = null;
        }
        _drawnStart = newStart;
        RenumberTurns();
        if (anchor is not null)
            Dispatcher.UIThread.Post(anchor.BringIntoView);
    }

    private void RenumberTurns()
    {
        for (var i = 0; i < _turns.Count; i++)
            ToolTip.SetTip(_turns[i].Dot, Loc.T($"轮次 {i + 1} · {_turns[i].Preview}"));
    }

    /// <summary>对话元素入口:平时追加到末尾;加载更早时按 _insertAt 头部插入。</summary>
    private void AddDialogChild(Control child)
    {
        if (_insertAt is int i)
        {
            _dialog.Children.Insert(i, child);
            _insertAt = i + 1;
        }
        else
        {
            _dialog.Children.Add(child);
        }
    }

    /// <summary>
    /// 画一条历史消息:用户气泡与最终答复直接上屏;思考、工具调用、待办更新与中间正文
    /// 按轮收进 Qoder 式操作时间线;Tag 记下标供锚定。
    /// </summary>
    private void DrawMessage(ChatMessage message, int index)
    {
        switch (message.Role)
        {
            // 压缩摘要这类系统消息只需要一行回显,不铺成用户气泡。
            case "system" when !string.IsNullOrWhiteSpace(message.Display):
            {
                _toolGroup = null;
                var note = ViewText.Plain(message.Display, AgentUi.SecondaryFont, "TextFaintBrush");
                note.Margin = new Thickness(0, 0, 0, 8);
                note.Tag = index;
                AddDialogChild(note);
                break;
            }
            // 步数上限这类伪用户消息只是给模型的提示:画成时间线里的一行提示,不当用户提问起新轮。
            case "user" when TimelineRules.IsPseudoUser(message):
            {
                if (!string.IsNullOrWhiteSpace(message.Content))
                {
                    _toolGroup = null;
                    var line = ViewText.Plain(message.Content!, AgentUi.SecondaryFont, "TextFaintBrush");
                    line.Margin = new Thickness(0, 0, 0, 6);
                    line.Tag = index;
                    DrawTimeline().Add(line, 1);
                }
                break;
            }
            case "user" when !string.IsNullOrWhiteSpace(message.Content):
            {
                // 换提问就是新的一轮:工具组与操作时间线都重置。
                _toolGroup = null;
                _timeline = null;
                _lastDrawnTimeline = null;
                _todoCard = null;
                AddBubble(message.Display ?? message.Content!, mine: true).Tag = index;
                AddMessageActions(message, allowRegenerate: false);
                break;
            }
            case "assistant":
            {
                // 每条助手消息对应一步:前一步的工具组收口,思考/工具落到同一条时间线里。
                _toolGroup = null;
    
                if (!string.IsNullOrWhiteSpace(message.Reasoning))
                {
                    var card = new AgentThinkingCard(message.Reasoning!);
                    card.Root.Tag = index;
                    DrawTimeline().Add(card.Root, 1);
                }
    
                var hasContent = !string.IsNullOrWhiteSpace(message.Content);
                var hasTools = message.ToolCalls is { Count: > 0 };
                var final = hasContent && TimelineRules.IsFinalAnswer(_history, index);
                if (hasContent)
                {
                    if (final)
                    {
                        AddMarkdownBubble(message.Content!).Tag = index;
                    }
                    else
                    {
                        // 带工具调用的中间回答收在时间线里,最终答复才留在折叠外。
                        var bubble = BuildBubbleCore(AgentMarkdown.Render(message.Content!), mine: false);
                        bubble.Tag = index;
                        DrawTimeline().Add(bubble, 1);
                    }
                }
    
                if (hasTools)
                {
                    var timeline = DrawTimeline();
                    foreach (var call in message.ToolCalls!)
                    {
                        if (DrawTodoCall(call, timeline, index))
                            continue;
    
                        var entry = AddToolEntry(call);
                        entry.Root.Tag = index;
                        timeline.TrackIndex(index);
                        // 重画时把当时的结果挂回去,回看能展开核对。
                        if (ToolResultIndex().TryGetValue(call.Id, out var result))
                            entry.Done(result, null);
                    }
                }
    
                // 中间回答(带工具调用那条)不挂动作行;只有收尾的纯正文回答才给「复制 / 重新生成」。
                if (final)
                    AddMessageActions(message, CanRegenerate(index));
                break;
            }
        }
    }

    // ---- 对话渲染 ----

    /// <summary>用户气泡:正文走可选中的只读文本框,想复制哪段拖哪段。</summary>
    private Border AddBubble(string text, bool mine)
    {
        var bubble = AddBubbleCore(ViewText.Plain(text, AgentUi.BodyFont), mine);
        if (mine)
            AddTurnDot(bubble, text);
        return bubble;
    }

    internal Border AddMarkdownBubble(string text) =>
        AddBubbleCore(AgentMarkdown.Render(text), mine: false);

    internal Border AddBubbleCore(Control child, bool mine)
    {
        var bubble = BuildBubbleCore(child, mine);
        AddDialogChild(bubble);
        // 自己发的话必看;别人的回答跟随阅读位置。
        ScrollToEnd(force: mine);
        return bubble;
    }
    
    internal Border BuildBubbleCore(Control child, bool mine) => new Border
    {
        Child = child,
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(10, 7),
        // 底边只留 4:紧跟其后的动作行算这条消息的尾巴,轮与轮之间的间距交给动作行去撑。
        Margin = mine ? new Thickness(24, 0, 0, 4) : new Thickness(0, 0, 6, 4),
        HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        Background = ThemeLookup.Brush(mine ? "AccentFillBrush" : "BgInsetBrush"),
    };

    /// <summary>
    /// 消息收尾的一行动作:每条可「复制」;用户消息可「重发」;只有最后一轮的回答可「重新生成」。
    /// 纯图标按钮,悬停提示与无障碍名称说清各自意思。
    /// </summary>
    internal void AddMessageActions(ChatMessage message, bool allowRegenerate)
    {
        if (string.IsNullOrWhiteSpace(message.Content))
            return;

        var mine = message.Role == "user";
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            // 上紧下松:贴着上面那条气泡,再把这一轮和下一轮隔开。
            Margin = mine ? new Thickness(0, 0, 8, 10) : new Thickness(2, 0, 8, 12),
        };

        Button? copy = null;
        copy = MakeAction("IconCopy", Loc.T("复制"), () => CopyWithEcho(copy!, message.Content!));
        row.Children.Add(copy);

        Button? second = null;
        if (mine)
            second = MakeAction("IconRetry", Loc.T("重发"), () => ResendAsync(message));
        else if (allowRegenerate)
            second = MakeAction("IconRetry", Loc.T("重新生成"), () => RegenerateAsync());
        if (second is not null)
        {
            second.Margin = new Thickness(2, 0, 0, 0);
            row.Children.Add(second);
        }

        AddDialogChild(row);
        // 自己发的话下面这行也要完整露出来;历史重画时 _suppressScroll 会拦住乱滚。
        if (mine)
            ScrollToEnd(force: true);
    }

    private Button MakeAction(string iconKey, string name, Func<Task> action)
    {
        var button = new Button
        {
            Classes = { "flat" },
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };
        button.Content = BoundGlyph(button, iconKey, AgentUi.IconAction);
        ToolTip.SetTip(button, name);
        AutomationProperties.SetName(button, name);
        // 悬停提亮到正文色:平时安静,指上去才浮现。
        button.PointerEntered += (_, _) =>
        {
            if (button.Tag is not DispatcherTimer)
                button.Foreground = ThemeLookup.Brush("TextBrush");
        };
        button.PointerExited += (_, _) =>
        {
            if (button.Tag is not DispatcherTimer)
                button.Foreground = ThemeLookup.Brush("TextDimBrush");
        };
        button.Click += (_, _) => _ = action();
        return button;
    }

    /// <summary>复制到剪贴板,按钮短暂换成勾作回显;剪贴板被占就不叮扰。</summary>
    private async Task CopyWithEcho(Button button, string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
                return;
            await clipboard.SetTextAsync(text);
        }
        catch
        {
            return;
        }

        if (button.Tag is DispatcherTimer previous)
            previous.Stop();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        button.Tag = timer;
        button.Content = BoundGlyph(button, "IconCheck", AgentUi.IconAction);
        button.Foreground = ThemeLookup.Brush("OkBrush");
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Tag = null;
            button.Content = BoundGlyph(button, "IconCopy", AgentUi.IconAction);
            button.Foreground = ThemeLookup.Brush(button.IsPointerOver ? "TextBrush" : "TextDimBrush");
        };
        timer.Start();
    }

    /// <summary>后面还有用户提问就说明不是最后一轮,不给「重新生成」。</summary>
    private bool CanRegenerate(int index)
    {
        for (var i = index + 1; i < _history.Count; i++)
            if (_history[i].Role == "user")
                return false;
        return true;
    }

    /// <summary>重发一条用户消息:当成新的一轮再问一次;忙时进排队。</summary>
    private async Task ResendAsync(ChatMessage message)
    {
        var text = message.Content?.Trim();
        if (string.IsNullOrWhiteSpace(text))
            return;

        // 读附件/优化提示词期间不另起一轮:这时 _busy 还是 false,入队会成没人发的僵尸条目。
        if (_composing)
            return;

        if (_busy || _optimizing)
        {
            EnqueueQueued(text);
            return;
        }

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        await RunLoopAsync(text);
    }

    /// <summary>重新生成最后一轮:砍掉上次的回答与它的工具步骤,不发重复的用户气泡重跑同一问。</summary>
    private async Task RegenerateAsync()
    {
        if (_busy || _optimizing || _composing)
            return;

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        var lastUser = _history.FindLastIndex(m => m.Role == "user");
        if (lastUser < 0 || string.IsNullOrWhiteSpace(_history[lastUser].Content))
            return;

        var text = _history[lastUser].Content!;
        _history.RemoveRange(lastUser + 1, _history.Count - lastUser - 1);
        _toolResultIndex = null;
        RedrawDialog();
        await RunLoopAsync(text, echoFirst: false);
    }

    // ---- 轮次导航轨 ----

    private readonly List<(Border Anchor, Border Dot, string Preview)> _turns = new();
    private int _activeTurn = -1;

    /// <summary>每个用户轮次一颗引导点:悬停预览问题,点击跳回当时那轮 QA。</summary>
    private void AddTurnDot(Border anchor, string text)
    {
        var preview = text.ReplaceLineEndings(" ");
        if (preview.Length > 80)
            preview = preview[..80] + Loc.T("…");
        var dot = new Border
        {
            Width = 9,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = ThemeLookup.Brush("LineBrush"),
        };
        ToolTip.SetTip(dot, Loc.T($"轮次 {_turns.Count + 1} · {preview}"));
        dot.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                JumpToTurn(anchor);
        };

        // 加载更早时轨也头部插入,点序与消息序一致;插完统一重编号。
        if (_turnInsertAt is int ti)
        {
            _turns.Insert(ti, (anchor, dot, preview));
            _turnRail.Children.Insert(ti, dot);
            _turnInsertAt = ti + 1;
        }
        else
        {
            _turns.Add((anchor, dot, preview));
            _turnRail.Children.Add(dot);
        }
    }

    private void ClearTurns()
    {
        _turns.Clear();
        _activeTurn = -1;
        _turnRail.Children.Clear();
    }

    private void JumpToTurn(Border anchor)
    {
        var y = anchor.TranslatePoint(new Point(0, 0), _dialog)?.Y ?? 0;
        _dialogScroll.Offset = new Vector(_dialogScroll.Offset.X, Math.Max(0, y - 8));
    }

    /// <summary>滚动时点亮视口所在轮次的引导点:只动状态变化的两颗,不每帧全量刷。</summary>
    private void OnDialogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        // 跟着内容走的判定:自己在底部就恢复跟随;只有纵向位移才可能改变它 ——
        // 内容长高不算用户翻页,不能把跟随关掉。
        var atBottom = _dialogScroll.Offset.Y + _dialogScroll.Viewport.Height
            >= _dialogScroll.Extent.Height - 8;
        if (atBottom)
            _followBottom = true;
        else if (e.OffsetDelta.Y != 0)
            _followBottom = false;

        if (_turns.Count == 0)
            return;

        var offset = _dialogScroll.Offset.Y;
        // 锚点按消息顺序排列,Y 单调不减,直接二分。逐项 TranslatePoint 要穿布局树,线性扫就是卡顿来源。
        var target = offset + 24;
        var active = -1;
        for (int lo = 0, hi = _turns.Count - 1; lo <= hi;)
        {
            var mid = lo + (hi - lo) / 2;
            var y = _turns[mid].Anchor.TranslatePoint(new Point(0, 0), _dialog)?.Y ?? double.MaxValue;
            if (y <= target)
            {
                active = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (active == _activeTurn)
            return;
        if (_activeTurn >= 0 && _activeTurn < _turns.Count)
            _turns[_activeTurn].Dot.Background = ThemeLookup.Brush("LineBrush");
        if (active >= 0)
            _turns[active].Dot.Background = ThemeLookup.Brush("AccentFillBrush");
        _activeTurn = active;
    }

    /// <summary>当前轮的操作时间线:思考/工具/待办更新/压缩提示按序收进「已处理 N 个操作」。</summary>
    private AgentTurnTimeline? _timeline;
    private AgentTurnTimeline? _lastDrawnTimeline;

    /// <summary>当前轮时间线里的待办卡:同轮多次更新原地换新,只保留最新一张。</summary>
    private Control? _todoCard;

    /// <summary>取当前轮时间线:没有就建一条(实时运行用,默认展开)。</summary>
    private AgentTurnTimeline EnsureTimeline()
    {
        if (_timeline is not null)
            return _timeline;
        _timeline = new AgentTurnTimeline(expanded: true);
        _lastDrawnTimeline = _timeline;
        AddDialogChild(_timeline.Root);
        ScrollToEnd();
        return _timeline;
    }

    /// <summary>重画时取/建本轮时间线:历史轮次默认收起。</summary>
    private AgentTurnTimeline DrawTimeline()
    {
        if (_timeline is not null)
            return _timeline;
        _timeline = new AgentTurnTimeline(expanded: false);
        _lastDrawnTimeline = _timeline;
        AddDialogChild(_timeline.Root);
        return _timeline;
    }

    /// <summary>往当前轮时间线里加一项(思考卡/提示等),按操作计数。</summary>
    internal void AddTimelineChild(Control child, int ops = 1)
    {
        EnsureTimeline().Add(child, ops);
        ScrollToEnd();
    }

    /// <summary>直接建一个包着 child 的气泡放进时间线(无流式增量时的中间回答)。</summary>
    internal Border AddTimelineBubble(Control child, int ops = 1)
    {
        var bubble = BuildBubbleCore(child, mine: false);
        EnsureTimeline().Add(bubble, ops);
        ScrollToEnd();
        return bubble;
    }

    /// <summary>带工具调用的中间回答:从对话流收进时间线,最终答复才留在折叠外。</summary>
    internal void MoveBubbleIntoTimeline(Border bubble)
    {
        if (bubble.Parent is Panel parent)
            parent.Children.Remove(bubble);
        EnsureTimeline().Add(bubble, 1);
        ScrollToEnd();
    }

    /// <summary>时间线里的「已更新待办」卡:同轮多次更新原地换新,只保留最新一张。</summary>
    internal void AddTodoUpdateCard(IReadOnlyList<TodoItem> items, int? historyIndex = null)
    {
        var card = BuildTodoUpdateCard(items);
        if (historyIndex is int hi)
            card.Tag = hi;
        if (TryReplaceTodoCard(card))
            return;
        _todoCard = card;
        AddTimelineChild(card, 1);
    }

    /// <summary>同轮时间线里已有待办卡就原地换新(位置与操作计数不变),不堆流水账。</summary>
    private bool TryReplaceTodoCard(Control card)
    {
        if (_todoCard is null || _timeline is null || !ReferenceEquals(_todoCard.Parent, _timeline.Body))
            return false;
        var index = _timeline.Body.Children.IndexOf(_todoCard);
        if (index < 0)
            return false;
        _timeline.Body.Children.RemoveAt(index);
        _timeline.Body.Children.Insert(index, card);
        _todoCard = card;
        if (card.Tag is int newTag)
            _timeline.TrackIndex(newTag);
        ScrollToEnd();
        return true;
    }

    private static Border BuildTodoUpdateCard(IReadOnlyList<TodoItem> items)
    {
        var done = items.Count(i => i.IsCompleted);
        var icon = new AgentIcon("IconList", AgentUi.IconInline).WithBrush("AccentBrush");
        var title = new TextBlock
        {
            Text = Loc.T("已更新待办"),
            FontSize = AgentUi.MetaFont,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            Margin = new Thickness(5, 0, 0, 0),
        };
        var meta = new TextBlock
        {
            Text = Loc.T($"{done}/{items.Count} 已完成"),
            FontSize = AgentUi.SmallFont,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(icon);
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        Grid.SetColumn(meta, 2);
        grid.Children.Add(meta);
        return new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Background = ThemeLookup.Brush("BgInsetBrush"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 0, 6),
        };
    }

    /// <summary>重画时把 update_todos 调用画成时间线卡片;同轮多次更新原地换新。参数无效则返回 false 走普通工具行。</summary>
    private bool DrawTodoCall(ToolCall call, AgentTurnTimeline timeline, int index)
    {
        if (call.Function.Name != TodoTools.Name)
            return false;
        if (!TodoTools.TryParse(call.Function.Arguments, out var items, out _))
            return false;
        var card = BuildTodoUpdateCard(items);
        card.Tag = index;
        if (!TryReplaceTodoCard(card))
        {
            _todoCard = card;
            timeline.Add(card, 1);
        }
        timeline.TrackIndex(index);
        return true;
    }

    /// <summary>运行中的低优先级提示(如压缩完成)收进当前时间线;空闲时落回对话流。</summary>
    private void AddTurnNotice(string text)
    {
        if (!_busy)
        {
            AddNotice(text);
            return;
        }
        var line = ViewText.Plain(text, AgentUi.SecondaryFont, "TextFaintBrush");
        line.Margin = new Thickness(0, 0, 0, 6);
        EnsureTimeline().Add(line, 1);
        ScrollToEnd();
    }

    /// <summary>本轮(一步)的工具组合:第一条调用时建,换步/换轮时换;挂进当前时间线。</summary>
    private AgentToolGroup? _toolGroup;

    private AgentToolGroup ToolGroup()
    {
        if (_toolGroup is null)
        {
            _toolGroup = new AgentToolGroup(expanded: false);
            EnsureTimeline().Add(_toolGroup.Root, ops: 0);
            ScrollToEnd();
        }
        return _toolGroup;
    }

    /// <summary>组里添一条,先出命令行,结果等跑完回填;每条调用算一个操作数。</summary>
    private AgentToolEntry AddToolEntry(ToolCall call, string? note = null)
    {
        var label = ToolEntryLabel(call);
        if (!string.IsNullOrEmpty(note))
            label += Loc.T(" · ") + note;
        var entry = ToolGroup().Begin(label, ApprovalPolicy.IsShellCommandTool(call.Function.Name));
        _timeline?.Count(1);
        ScrollToEnd();
        return entry;
    }

    /// <summary>命令显原文(能拖去复制重跑),别的工具显名字 —— 展开就是「跑了什么」。</summary>
    private static string ToolEntryLabel(ToolCall call) =>
        ApprovalPolicy.IsShellCommandTool(call.Function.Name)
            ? "$ " + ReadCommand(call.Function.Arguments).Trim()
            : call.Function.Name;

    /// <summary>一步结束:工具组收起成一行,下一步再建新组。</summary>
    private void EndToolGroup()
    {
        _toolGroup?.Finish();
        _toolGroup = null;
    }

    /// <summary>本轮结束:工具组与操作时间线都收起成一行。</summary>
    private void EndTurnTimeline()
    {
        EndToolGroup();
        _timeline?.Finish();
        _timeline = null;
        _lastDrawnTimeline = null;
        _todoCard = null;
    }

    /// <summary>tool_call_id → 结果正文的重画索引;RedrawFrom / 新对话时失效重建。</summary>
    private Dictionary<string, string>? _toolResultIndex;

    private Dictionary<string, string> ToolResultIndex()
    {
        if (_toolResultIndex is not null)
            return _toolResultIndex;

        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in _history)
        {
            if (message.Role == "tool" && !string.IsNullOrEmpty(message.ToolCallId) && message.Content is not null)
                index[message.ToolCallId] = message.Content;
        }
        _toolResultIndex = index;
        return index;
    }

    /// <summary>用户是否在跟随最新内容:自己滚到过底部就恢复跟随,往上翻看历史时暂停。</summary>
    private bool _followBottom = true;

    /// <summary>
    /// 滚到底。默认尊重用户的阅读位置(上翻时不拽);force 用于用户自己触发的动作
    /// (发消息、审批卡这类必须看见的内容)。
    /// </summary>
    internal void ScrollToEnd(bool force = false)
    {
        if (_suppressScroll || (!force && !_followBottom))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            _dialogScroll.ScrollToEnd();
            _followBottom = true;
        }, DispatcherPriority.Background);
    }
}
