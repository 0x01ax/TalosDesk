using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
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
/// 对话区的界面层:重绘与「加载更早」、消息气泡与操作按钮、轮次导航轨、排队清单、滚动跟随。
/// </summary>
public partial class AgentPanel : UserControl
{

    /// <summary>单一形态按钮:发送(↑) / 加入排队(↪) / 停止(■)。纯图标,排队数在清单里看。</summary>
    private void UpdateActionButton()
    {
        // 新对话会清空输入与当前会话:读附件与跑轮次期间都会丢状态,统一置灰。
        NewChatButton.IsEnabled = !_busy && !_optimizing && !_composing;
        // 读附件期间这颗键就是「取消读附件」:视觉端点卡住时不能让人被锁到超时。
        if (_composing)
        {
            ActionButton.IsEnabled = true;
            ActionButton.Content = "■";
            ActionButton.ToolTip = "取消读取附件";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "LineStrongBrush");
            return;
        }
        ActionButton.IsEnabled = true;
        if (_optimizing)
        {
            ActionButton.Content = "■";
            ActionButton.ToolTip = "取消优化";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "LineStrongBrush");
            return;
        }
        if (!_busy)
        {
            ActionButton.Content = "↑";
            ActionButton.ToolTip = "发送";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "AccentFillBrush");
            return;
        }

        // 运行中且已经敲了字:这颗键变成「加入排队」,
        // 点完入队输入框清空,自然变回停止。
        if (Input.Text.Trim().Length > 0)
        {
            ActionButton.Content = "↪";
            ActionButton.ToolTip = "加入排队:本轮结束后自动发送";
            ActionButton.SetResourceReference(Control.BackgroundProperty, "AccentFillBrush");
            return;
        }

        ActionButton.Content = "■";
        ActionButton.SetResourceReference(Control.BackgroundProperty, "LineStrongBrush");
        ActionButton.ToolTip = _queue.Count > 0
            ? $"停止 · 排队 {_queue.Count}"
            : "停止";
    }

    // ---- 排队清单 ----

    /// <summary>重画排队清单:空就收起来;否则每条一行,带上移/删除,点条目回填输入框编辑。</summary>
    private void RefreshQueueUi()
    {
        QueuePanel.Children.Clear();
        if (_queue.Count == 0)
        {
            QueuePanel.Visibility = Visibility.Collapsed;
            return;
        }

        QueuePanel.Visibility = Visibility.Visible;
        for (var i = 0; i < _queue.Count; i++)
            QueuePanel.Children.Add(BuildQueueRow(i));
    }

    private Border BuildQueueRow(int index)
    {
        var summary = new TextBlock
        {
            Text = $"{index + 1}. {OneLine(_queue[index])}",
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(summary, 0);
        grid.Children.Add(summary);

        // 编辑/插队/删除三个引导按钮:插队是排到队首,等当前这轮跑完第一个发。
        var edit = MakeQueueButton("\uE70F", "编辑:回填到输入框", OnQueueEditClick, index);
        Grid.SetColumn(edit, 1);
        grid.Children.Add(edit);

        var send = MakeQueueButton("\uE74A",
            index == 0 ? "队首:当前轮结束后第一个发送" : "插队:提到队首,当前轮结束后第一个发送",
            OnQueueSendFirst, index);
        Grid.SetColumn(send, 2);
        grid.Children.Add(send);

        var del = MakeQueueButton("\uE74D", "移除", OnQueueRemove, index);
        Grid.SetColumn(del, 3);
        grid.Children.Add(del);

        var row = new Border
        {
            Child = grid,
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 6, 4),
            Margin = new Thickness(0, 0, 0, 4),
            Cursor = Cursors.Hand,
            Tag = index,
            ToolTip = "点击回填到输入框编辑",
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        row.MouseLeftButtonUp += OnQueueEdit;
        return row;
    }

    private Button MakeQueueButton(string glyph, string tooltip, RoutedEventHandler onClick, int index)
    {
        var button = new Button
        {
            Content = glyph,
            FontFamily = new System.Windows.Media.FontFamily("Segoe MDL2 Assets"),
            FontSize = 10,
            Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Tag = index,
            ToolTip = tooltip,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        button.Click += onClick;
        return button;
    }

    private void OnQueueRemove(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: int i } && i >= 0 && i < _queue.Count)
        {
            _queue.RemoveAt(i);
            RefreshQueueUi();
            UpdateActionButton();
        }
    }

    /// <summary>排队条目的编辑按钮:和点条目同一套回填逻辑。</summary>
    private void OnQueueEditClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: int i })
            EditQueueItem(i);
    }

    /// <summary>排队条目的插队按钮:提到队首,等当前这轮跑完第一个发(不打断正在跑的轮)。</summary>
    private void OnQueueSendFirst(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: int i } && i > 0 && i < _queue.Count)
        {
            var item = _queue[i];
            _queue.RemoveAt(i);
            _queue.Insert(0, item);
            RefreshQueueUi();
        }
    }

    /// <summary>点排队条目:拿出来回填输入框编辑;输入框原有的内容不丢,排到队尾。</summary>
    private void OnQueueEdit(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border { Tag: int i })
            EditQueueItem(i);
    }

    private void EditQueueItem(int i)
    {
        if (i < 0 || i >= _queue.Count)
            return;

        var picked = _queue[i];
        _queue.RemoveAt(i);

        var current = Input.Text.Trim();
        if (current.Length > 0)
            _queue.Add(current);

        Input.Text = picked;
        Input.CaretIndex = Input.Text.Length;
        Input.Focus();
        RefreshQueueUi();
        UpdateActionButton();
    }

    /// <summary>排队摘要用:压成单行,过长截断。</summary>
    private static string OneLine(string text)
    {
        var s = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return s.Length <= 60 ? s : s[..60] + "…";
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
            Dialog.Children.Clear();
            ClearTurns();
            _drawnStart = start;
            // 历史整体重画:结果索引跟着重建。
            _toolResultIndex = null;

            if (start > 0)
                Dialog.Children.Add(MakeEarlierButton(start));

            for (var i = start; i < _history.Count; i++)
                DrawMessage(_history[i], i);
        }
        finally
        {
            _suppressScroll = false;
            // 重画后没有「本轮」可言,下一轮重新建组。
            _toolGroup = null;
        }
        ScrollToEnd(force: true);
    }

    private Button MakeEarlierButton(int count)
    {
        var earlier = new Button
        {
            Content = $"加载更早({count} 条)",
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6),
        };
        earlier.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        earlier.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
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
        var anchor = Dialog.Children.Cast<UIElement>()
            .FirstOrDefault(el => (el as FrameworkElement)?.Tag is int) as FrameworkElement;

        if (_drawnStart > 0 && Dialog.Children.Count > 0 && Dialog.Children[0] is Button old)
            Dialog.Children.Remove(old);

        var insertIndex = 0;
        if (newStart > 0)
        {
            Dialog.Children.Insert(0, MakeEarlierButton(newStart));
            insertIndex = 1;
        }

        _insertAt = insertIndex;
        _turnInsertAt = 0;
        _suppressScroll = true;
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
        }
        _drawnStart = newStart;
        RenumberTurns();
        if (anchor is not null)
            Dispatcher.BeginInvoke(() => anchor.BringIntoView());
    }

    private void RenumberTurns()
    {
        for (var i = 0; i < _turns.Count; i++)
            _turns[i].Dot.ToolTip = $"轮次 {i + 1} · {_turns[i].Preview}";
    }

    /// <summary>对话元素入口:平时追加到末尾;加载更早时按 _insertAt 头部插入。</summary>
    private void AddDialogChild(UIElement child)
    {
        if (_insertAt is int i)
        {
            Dialog.Children.Insert(i, child);
            _insertAt = i + 1;
        }
        else
        {
            Dialog.Children.Add(child);
        }
    }

    /// <summary>画一条历史消息:用户/助手气泡 + 思考折叠块 + 工具行;Tag 记下标供锚定。</summary>
    private void DrawMessage(ChatMessage message, int index)
    {
        switch (message.Role)
        {
            // 压缩摘要这类系统消息只需要一行回显,不铺成用户气泡。
            case "system" when !string.IsNullOrWhiteSpace(message.Display):
                _toolGroup = null;
                var note = SelectableText.Plain(message.Display, 11.5, "TextFaintBrush");
                note.Margin = new Thickness(0, 0, 0, 8);
                note.Tag = index;
                AddDialogChild(note);
                break;
            case "user" when !string.IsNullOrWhiteSpace(message.Content):
                // 换提问就是新的一轮工具组。
                _toolGroup = null;
                AddBubble(message.Display ?? message.Content!, mine: true).Tag = index;
                AddMessageActions(message, allowRegenerate: false);
                break;
            case "assistant":
                if (!string.IsNullOrWhiteSpace(message.Reasoning))
                    AddThinkingCard(message.Reasoning!).Tag = index;
                var hasContent = !string.IsNullOrWhiteSpace(message.Content);
                if (hasContent)
                    AddMarkdownBubble(message.Content!).Tag = index;
                if (message.ToolCalls is { Count: > 0 })
                {
                    foreach (var call in message.ToolCalls)
                    {
                        var entry = AddToolEntry(call);
                        entry.Root.Tag = index;
                        // 重画时把当时的结果挂回去,回看能展开核对。
                        if (ToolResultIndex().TryGetValue(call.Id, out var result))
                            entry.Done(result, null);
                    }
                }
                // 中间回答(带工具调用那条)不挂动作行:夹在正文与工具步骤之间只是一排噪音,
                // 正文本身可拖选复制。只有收尾的纯正文回答才给「复制 / 重新生成」。
                if (hasContent && message.ToolCalls is not { Count: > 0 })
                    AddMessageActions(message, CanRegenerate(index));
                break;
        }
    }

    // ---- 对话渲染 ----

    /// <summary>用户气泡:正文走可选中的只读文本框,想复制哪段拖哪段。</summary>
    private Border AddBubble(string text, bool mine)
    {
        var bubble = AddBubbleCore(SelectableText.Plain(text), mine);
        if (mine)
            AddTurnDot(bubble, text);
        return bubble;
    }

    private Border AddMarkdownBubble(string text) =>
        AddBubbleCore(MarkdownLite.Render(text), mine: false);

    private Border AddBubbleCore(UIElement child, bool mine)
    {
        var bubble = new Border
        {
            Child = child,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6, 8, 6),
            // 底边只留 4:紧跟其后的动作行算这条消息的尾巴,轮与轮之间的间距交给动作行去撑。
            Margin = mine ? new Thickness(24, 0, 0, 4) : new Thickness(0, 0, 6, 4),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        bubble.SetResourceReference(Border.BackgroundProperty, mine ? "AccentFillBrush" : "BgInsetBrush");

        AddDialogChild(bubble);
        // 自己发的话必看;别人的回答跟随阅读位置。
        ScrollToEnd(force: mine);
        return bubble;
    }

    private const string CopyGlyph = "\uE8C8";
    private const string CopiedGlyph = "\uE73E";
    private const string RegenerateGlyph = "\uE72C";
    private const string ResendGlyph = "\uE724";

    /// <summary>
    /// 消息收尾的一行动作:每条可「复制」;用户消息可「重发」;只有最后一轮的回答可「重新生成」。
    /// 紧贴自己那条气泡,图标居中落在气泡正文的左右缘上;静息淡色无底,悬停才提亮并浮出底块。
    /// </summary>
    private void AddMessageActions(ChatMessage message, bool allowRegenerate)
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
        copy = MakeAction(CopyGlyph, "复制", () => CopyWithEcho(copy!, message.Content!));
        row.Children.Add(copy);

        Button? second = null;
        if (mine)
            second = MakeAction(ResendGlyph, "重发", async () => await ResendAsync(message));
        else if (allowRegenerate)
            second = MakeAction(RegenerateGlyph, "重新生成", async () => await RegenerateAsync());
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

    private Button MakeAction(string glyph, string name, Func<Task> action)
    {
        var button = new Button
        {
            Content = glyph,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 12,
            Width = 24,
            Height = 22,
            Padding = new Thickness(0),
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
        };
        AutomationProperties.SetName(button, name);
        button.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        // 悬停提亮到正文色:平时安静,指上去才浮现。复制回显期间保持成功色。
        button.MouseEnter += (_, _) =>
        {
            if (button.Tag is not DispatcherTimer)
                button.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        };
        button.MouseLeave += (_, _) =>
        {
            if (button.Tag is not DispatcherTimer)
                button.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        };
        button.Click += async (_, _) => await action();
        return button;
    }

    /// <summary>复制到剪贴板,按钮短暂换成对勾作回显;剪贴板被占就不叮扰。</summary>
    private Task CopyWithEcho(Button button, string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            return Task.CompletedTask;
        }

        if (button.Tag is DispatcherTimer previous)
            previous.Stop();
        button.Content = CopiedGlyph;
        button.SetResourceReference(Control.ForegroundProperty, "OkBrush");
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        button.Tag = timer;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            button.Tag = null;
            button.Content = CopyGlyph;
            button.SetResourceReference(Control.ForegroundProperty,
                button.IsMouseOver ? "TextBrush" : "TextDimBrush");
        };
        timer.Start();
        return Task.CompletedTask;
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
            _queue.Add(text);
            RefreshQueueUi();
            UpdateActionButton();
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
            preview = preview[..80] + "…";
        var dot = new Border
        {
            Width = 9,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = $"轮次 {_turns.Count + 1} · {preview}",
        };
        dot.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        dot.MouseLeftButtonUp += (_, _) => JumpToTurn(anchor);
        // 加载更早时轨也头部插入,点序与消息序一致;插完统一重编号。
        if (_turnInsertAt is int ti)
        {
            _turns.Insert(ti, (anchor, dot, preview));
            TurnRail.Children.Insert(ti, dot);
            _turnInsertAt = ti + 1;
        }
        else
        {
            _turns.Add((anchor, dot, preview));
            TurnRail.Children.Add(dot);
        }
    }

    private void ClearTurns()
    {
        _turns.Clear();
        _activeTurn = -1;
        TurnRail.Children.Clear();
    }

    private void JumpToTurn(Border anchor)
    {
        var y = anchor.TranslatePoint(new Point(0, 0), Dialog).Y;
        DialogScroll.ScrollToVerticalOffset(Math.Max(0, y - 8));
    }

    /// <summary>滚动时点亮视口所在轮次的引导点:只动状态变化的两颗,不每帧全量刷。</summary>
    private void OnDialogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // 跟着内容走的判定:自己在底部就恢复跟随;只有纵向位移才可能改变它 ——
        // 内容长高(ExtentHeight 变)不算用户翻页,不能把跟随关掉。
        var atBottom = DialogScroll.VerticalOffset + DialogScroll.ViewportHeight
            >= DialogScroll.ExtentHeight - 8;
        if (atBottom)
            _followBottom = true;
        else if (e.VerticalChange != 0)
            _followBottom = false;

        if (_turns.Count == 0)
            return;
        var offset = DialogScroll.VerticalOffset;
        // 锤点锚点按消息顺序排列,Y 单调不减,直接二分。
        // 逐项 TranslatePoint 要穿过布局树,长会话滚动时线性扫一遍就是卡顿的来源。
        var target = offset + 24;
        var active = -1;
        for (int lo = 0, hi = _turns.Count - 1; lo <= hi;)
        {
            var mid = lo + (hi - lo) / 2;
            if (_turns[mid].Anchor.TranslatePoint(new Point(0, 0), Dialog).Y <= target)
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
            _turns[_activeTurn].Dot.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        if (active >= 0)
            _turns[active].Dot.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
        _activeTurn = active;
    }

    /// <summary>思考内容的灰色折叠块:默认收起,点标题展开。</summary>
    private Border AddThinkingCard(string thinking)
    {
        var card = new ThinkingCard(thinking);
        AddDialogChild(card.Root);
        ScrollToEnd();
        return card.Root;
    }

    /// <summary>本轮(一次提问)的工具组合:第一条调用时建,换轮时换。始终默认收起。</summary>
    private ToolGroupRow? _toolGroup;

    private ToolGroupRow ToolGroup()
    {
        if (_toolGroup is null)
        {
            _toolGroup = new ToolGroupRow(expanded: false);
            AddDialogChild(_toolGroup.Root);
            ScrollToEnd();
        }
        return _toolGroup;
    }

    /// <summary>组里添一条,先出命令行,结果等跑完回填。</summary>
    private ToolGroupRow.ToolEntry AddToolEntry(ToolCall call, string? note = null)
    {
        var label = ToolEntryLabel(call);
        if (!string.IsNullOrEmpty(note))
            label += " · " + note;
        return ToolGroup().Begin(label, call.Function.Name == "run_command");
    }

    /// <summary>命令显原文(能拖去复制重跑),别的工具显名字 —— 展开就是「跑了什么」。</summary>
    private static string ToolEntryLabel(ToolCall call) =>
        call.Function.Name == "run_command"
            ? "$ " + ReadCommand(call.Function.Arguments).Trim()
            : call.Function.Name;

    /// <summary>本轮结束:工具组收起成一行。</summary>
    private void EndToolGroup()
    {
        _toolGroup?.Finish();
        _toolGroup = null;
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
    private void ScrollToEnd(bool force = false)
    {
        if (_suppressScroll || (!force && !_followBottom))
            return;
        Dispatcher.InvokeAsync(() =>
        {
            DialogScroll.ScrollToEnd();
            _followBottom = true;
        }, DispatcherPriority.Background);
    }

}
