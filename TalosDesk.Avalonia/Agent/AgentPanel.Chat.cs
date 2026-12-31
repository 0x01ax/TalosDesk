using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Avalonia.Threading;
using TalosDesk.Agent.Knowledge;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 对话主线:发送、排队、附件与读图、单条消息的多步工具回合、重试与上下文压缩。
/// 文案与流程对齐 WPF 壳 Agent/AgentPanel.Chat —— 两个壳说同样的话。
/// </summary>
internal sealed partial class AgentPanel
{
    // ---- 输入与发送 ----

    /// <summary>动作键:读附件/优化提示词期间是取消;运行中空输入是停止;其余是发送或入队。</summary>
    private async void OnAction()
    {
        // 读附件(文本/图片过视觉模型)也是要能停的:视觉端点卡住时,
        // 这颗键就是取消入口,不能让人被锁到接口超时。
        if (_composing)
        {
            _composeCts?.Cancel();
            return;
        }
        if (_optimizing)
        {
            _optimizeCts?.Cancel();
            return;
        }
        if (_busy && (_input.Text ?? "").Trim().Length == 0)
            StopAll();
        else
            await SendAsync();
    }

    /// <summary>回车发送,Shift+回车换行:隧道阶段截住,赶在 TextBox 插换行之前。</summary>
    private async void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            return;

        e.Handled = true;
        // 优化提示词跑着时回车不另起一轮:■ 才是取消入口。
        if (_optimizing)
            return;
        await SendAsync();
    }

    /// <summary>已点停止、正等本轮收尾:期间按钮置灰,免得连点看不出有没有点上。</summary>
    private bool _stopping;

    /// <summary>停止:取消当前轮并清空排队,不自动续发。</summary>
    private void StopAll()
    {
        _queue.Clear();
        RefreshQueueUi();
        // 先落状态再取消:取消到本轮收尾之间有空窗,按钮不置灰会被当成没点上而连点。
        _stopping = _cts is not null;
        UpdateActionButton();
        _cts?.Cancel();
    }

    private async Task SendAsync()
    {
        // 读附件期间不接受新一轮:回车不经过 OnAction,少了这道守卫会并发两条
        // ComposeAsync(旧 _composeCts 既没取消也没释放),最后连着发两轮。
        // 停止收尾期间同理:本轮还在收尾,回车不该再排一条进去。
        if (_composing || _stopping)
            return;

        var text = (_input.Text ?? "").Trim();
        if (text.Length == 0 && _attachments.Count == 0)
            return;

        if (!_settings.IsConfigured)
        {
            AddNotice(NotConfiguredHint);
            return;
        }

        // 运行中再发:排到队尾,本轮结束后自动依次发。
        // 带附件的不进排队:附件内容那时已并进消息体,退回输入框时还原不回去。
        if (_busy)
        {
            if (_attachments.Count > 0)
            {
                AddNotice(Loc.T("带附件的消息要等本轮结束再发。"));
                return;
            }

            _input.Text = "";
            EnqueueQueued(text);
            return;
        }

        // 附件先落成文字(图片要过一遍视觉模型),这步没完成前不能重复发。
        string? wire;
        string? display;
        _composing = true;
        _composeCts = new CancellationTokenSource();
        UpdateActionButton();
        try
        {
            (wire, display) = await ComposeAsync(text, _composeCts.Token);
        }
        catch (OperationCanceledException)
        {
            AddNotice(Loc.T("已取消读取附件,文字与附件都留着。"));
            return;
        }
        finally
        {
            _composing = false;
            _composeCts?.Dispose();
            _composeCts = null;
            UpdateActionButton();
        }

        if (wire is null)
            return; // 附件没读成:已提示原因,文字与附件都留着

        _input.Text = "";
        _attachments.Clear();
        RefreshAttachUi();
        await RunLoopAsync(wire, display);
    }

    // ---- 附件 ----

    private readonly List<ChatAttachment> _attachments = new();

    /// <summary>正在把附件落成文字(读文件 / 视觉模型看图):期间发送键变取消。</summary>
    private bool _composing;

    /// <summary>读附件的取消源:视觉接口没有流式超时,卡住时只能靠用户点停。</summary>
    private CancellationTokenSource? _composeCts;

    private static string AttachImagePrompt =>
        Loc.T("这是用户附在运维对话里的一张图片(可能是截图、报错窗口或拓扑图)。")
        + Loc.T("用中文客观描述:画面里所有可读文字原样拄出,以及界面元素、关键状态和报错信息;不要猜没显示的内容。");

    private async void OnAttachClick()
    {
        if (TopLevel.GetTopLevel(this) is not { } top)
            return;

        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("添加附件"),
            AllowMultiple = true,
            FileTypeFilter = AttachmentReader.PickerTypes,
        });

        foreach (var file in files)
        {
            if (file.TryGetLocalPath() is not { } path)
                continue;

            if (_attachments.Count >= 6)
            {
                AddNotice(Loc.T("一次最多带 6 个附件。"));
                break;
            }

            var isImage = AttachmentReader.IsImage(path);
            if (!isImage && !AttachmentReader.IsText(path))
            {
                AddNotice(Loc.T($"「{System.IO.Path.GetFileName(path)}」不是日志/文本/图片,没有添加。"));
                continue;
            }

            if (isImage && !_settings.IsVisionAvailable)
            {
                AddNotice(Loc.T("图片要配视觉模型才能读:在「模型」里填视觉端点,或换到自带视觉的模型。"));
                continue;
            }

            _attachments.Add(new ChatAttachment(path, isImage));
        }

        RefreshAttachUi();
    }

    /// <summary>
    /// 附件条(Qoder 示例):图片是方形缩略图卡、右上角叉号摘除、点击看原图;文本附件保留紧凑名称胶囊。
    /// 重建前释放上一批缩略图位图,避免摘除/清空/主题重建时原生位图句柄累积。
    /// </summary>
    private void RefreshAttachUi()
    {
        var oldBitmaps = _attachPanel.GetLogicalDescendants().OfType<Image>()
            .Select(img =>
            {
                var bmp = img.Source as Bitmap;
                img.Source = null;
                return bmp;
            })
            .Where(b => b is not null)
            .ToList();
        foreach (var bmp in oldBitmaps)
            bmp!.Dispose();

        _attachPanel.Children.Clear();
        if (_attachments.Count == 0)
        {
            _attachPanel.IsVisible = false;
            return;
        }

        _attachPanel.IsVisible = true;
        for (var i = 0; i < _attachments.Count; i++)
            _attachPanel.Children.Add(BuildAttachmentCard(_attachments[i], i));
    }

    internal Control BuildAttachmentCard(ChatAttachment attachment, int index)
    {
        if (!attachment.IsImage)
            return BuildTextAttachmentPill(attachment, index);

        const double size = 54;
        Bitmap? bitmap = null;
        try
        {
            using var stream = System.IO.File.OpenRead(attachment.Path);
            bitmap = Bitmap.DecodeToWidth(stream, 108, BitmapInterpolationMode.HighQuality);
        }
        catch
        {
            // 文件读不出时留占位卡,用户仍可点右上角叉号移除。
        }

        Control thumb;
        if (bitmap is not null)
        {
            thumb = new Image
            {
                Source = bitmap,
                Stretch = Stretch.UniformToFill,
                Width = size - 4,
                Height = size - 4,
                Clip = new RectangleGeometry(new Rect(0, 0, size - 4, size - 4), 6, 6),
            };
        }
        else
        {
            thumb = new TextBlock
            {
                Text = "▧",
                FontSize = 20,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeLookup.Brush("TextFaintBrush"),
            };
        }

        var close = new Button
        {
            Classes = { "flat" },
            Width = 18,
            Height = 18,
            MinWidth = 0,
            MinHeight = 0,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 3, 3, 0),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        close.Content = BoundGlyph(close, "IconX", AgentUi.IconSmall);
        ToolTip.SetTip(close, Loc.T("移除附件"));
        Avalonia.Automation.AutomationProperties.SetName(close, Loc.T("移除附件"));
        close.Click += (_, e) =>
        {
            e.Handled = true;
            OnRemoveAttachment(index);
        };

        var grid = new Grid();
        grid.Children.Add(thumb);
        grid.Children.Add(close);

        var card = new Border
        {
            Width = size,
            Height = size,
            Child = grid,
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Margin = new Thickness(0, 0, 6, 4),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(card, attachment.Name);
        card.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left)
                return;
            if (e.Source is Control source && source.FindAncestorOfType<Button>() is not null)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(attachment.Path) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // 无默认看图程序时静默,不打断输入。
            }
        };
        return card;
    }

    private Control BuildTextAttachmentPill(ChatAttachment attachment, int index)
    {
        var label = new TextBlock
        {
            Text = "▤ " + attachment.Name,
            FontSize = AgentUi.SecondaryFont,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 180,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };

        var close = new Button
        {
            Classes = { "flat" },
            Width = 20,
            Height = 20,
            Padding = new Thickness(0),
            Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.Hand),
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
        };
        close.Content = BoundGlyph(close, "IconX", AgentUi.IconInline);
        BrightenOnHover(close);
        ToolTip.SetTip(close, Loc.T("移除附件"));
        Avalonia.Automation.AutomationProperties.SetName(close, Loc.T("移除附件"));
        close.Click += (_, _) => OnRemoveAttachment(index);

        var chip = new StackPanel { Orientation = Orientation.Horizontal };
        chip.Children.Add(label);
        chip.Children.Add(close);

        return new Border
        {
            Child = chip,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Padding = new Thickness(6, 1, 2, 1),
            Margin = new Thickness(0, 0, 4, 4),
        };
    }

    private void OnRemoveAttachment(int index)
    {
        if (index < 0 || index >= _attachments.Count)
            return;

        _attachments.RemoveAt(index);
        RefreshAttachUi();
    }

    /// <summary>
    /// 把输入文字与附件并成一条消息:正文给模型看(附件内容全在里面),摘要给气泡看。
    /// 任一附件读不出来就整条不发,并提示是哪个、为什么。
    /// </summary>
    private async Task<(string? Wire, string? Display)> ComposeAsync(string text, CancellationToken ct)
    {
        if (_attachments.Count == 0)
            return (text, null);

        // 读的是一份快照:读图期间用户点「新对话」会把 _attachments 清掉,
        // 直接遍历原列表会撞 Collection was modified。
        var snapshot = _attachments.ToList();
        var body = new StringBuilder(text);
        var names = new List<string>();
        foreach (var attachment in snapshot)
        {
            string section;
            try
            {
                section = attachment.IsImage
                    ? await DescribeImageAsync(attachment, ct)
                    : Loc.T("\n\n--- 附件 ") + attachment.Name + " ---\n```\n"
                      + AttachmentReader.ReadText(attachment.Path) + "\n```";
            }
            catch (Exception ex) when (ex is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                AddNotice(Loc.T($"附件「{attachment.Name}」没读成: {ex.Message}"));
                return (null, null);
            }

            if (body.Length > 0 && body[^1] != '\n')
                body.Append('\n');
            body.Append(section);
            names.Add(attachment.Name);
        }

        var display = names.Count == 0
            ? text
            : (text.Length == 0 ? "" : text + "\n\n") + Loc.T("[附件] ") + string.Join(Loc.T(" · "), names);
        return (body.ToString().Trim(), display);
    }

    /// <summary>图片附件转文字:独立视觉端点优先,没配就用当前模型自带的视觉。</summary>
    private async Task<string> DescribeImageAsync(ChatAttachment attachment, CancellationToken ct)
    {
        if (!_settings.IsVisionAvailable)
            throw new InvalidOperationException("图片要配视觉模型才能读");

        var png = AttachmentReader.PrepareImage(attachment.Path);
        var client = ChatClients.Create(_settings.EffectiveVisionEndpoint());
        var description = await client.VisionAsync(png, AttachImagePrompt, ct);
        return Loc.T("\n\n--- 图片 ") + attachment.Name + " ---\n" + description;
    }

    // ---- 对话循环 ----

    /// <summary>
    /// 一轮到底的驱动:先跑首条,跑完只要队列里还有就接着跑,直到队列空或被停止。
    /// busy / 形态按钮 / 运行中引导提示的生命周期都在这里管。
    /// </summary>
    private async Task RunLoopAsync(string first, string? firstDisplay = null, bool echoFirst = true)
    {
        _busy = true;
        UpdateActionButton();

        _cts = new CancellationTokenSource();
        var tools = BuildTools();
        var context = BuildToolContext();
        var mode = ApprovalPolicy.ParseMode(_settings.ApprovalMode);

        try
        {
            var current = first;
            var currentDisplay = firstDisplay;
            var echo = echoFirst;
            while (current is not null)
            {
                // 停止键按下后不再开下一条:RunOneTurnAsync 被取消时返回 false,
                // 这里再补一道,兜住工具层把取消吞成普通结果的那条路。
                _cts.Token.ThrowIfCancellationRequested();

                // 新一轮:上一轮的时间线与工具组都已收口,清掉引用,本轮操作另起一条时间线。
                _timeline = null;
                _toolGroup = null;
                _lastDrawnTimeline = null;
                _todoCard = null;

                // 重新生成时历史里已经有这条提问,不再重叠上屏与入历史。
                if (echo)
                {
                    var userMessage = new ChatMessage
                    {
                        Role = "user",
                        Content = current,
                        Display = currentDisplay,
                    };
                    AddBubble(currentDisplay ?? current, mine: true);
                    _history.Add(userMessage);
                    AddMessageActions(userMessage, allowRegenerate: false);
                }
                echo = true;
                currentDisplay = null;

                // 每轮按本轮问题解析思考强度:auto 档按问题难度落到具体档位后再建客户端。
                var endpoint = _settings.ActiveEndpoint();
                endpoint = endpoint with
                {
                    ThinkingLevel = ThinkingWire.ResolveLevel(endpoint.ThinkingLevel, current),
                };
                var client = ChatClients.Create(endpoint);

                // 自动压缩上下文:超过阈值时把旧消息摘要,保留近期上下文。
                await TryCompactAsync(client, _cts.Token);

                var ok = await RunOneTurnAsync(client, tools, context, mode, current, _cts.Token);
                SaveChat();

                // 取消或出错就停,不再自动续发队列里的。
                if (!ok || _cts.IsCancellationRequested)
                    break;

                if (_queue.Count > 0)
                {
                    current = _queue[0].Text;
                    _queue.RemoveAt(0);
                    RefreshQueueUi();
                    UpdateActionButton();
                }
                else
                {
                    current = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 停止:RunOneTurnAsync 内部已提示过「已停止。」,这里只管收尾。
        }
        finally
        {
            SaveChat();
            _busy = false;
            _stopping = false;
            // 正常跑完队列会抽干、主动停止会清空,剩下的就是异常中止没人会发的那几条。
            RestoreQueueToInput();
            UpdateActionButton();
            RefreshQueueUi();
            _cts?.Dispose();
            _cts = null;
        }
    }

    /// <summary>
    /// 本轮异常中止的收尾:排队没发出去的消息退回输入框(输入框已有草稿就接在后面)。
    /// 队列留着不动就成了「显示着但永远不发送」的僵尸条目。
    /// </summary>
    private void RestoreQueueToInput()
    {
        if (_queue.Count == 0)
            return;

        var count = _queue.Count;
        var pending = string.Join("\n\n", _queue.Select(q => q.Text));
        _queue.Clear();

        var draft = (_input.Text ?? "").Trim();
        _input.Text = draft.Length == 0 ? pending : pending + "\n\n" + draft;
        _input.SelectionStart = _input.Text.Length;
        _input.SelectionEnd = _input.Text.Length;
        _input.CaretIndex = _input.Text.Length;
        AddNotice(Loc.T($"本轮中止,{count} 条排队已退回输入框。"));
    }

    /// <summary>
    /// 把点了「引导」的排队消息插进当前轮。只能在所有 tool_call 都已补齐 tool 结果的安全边界调用,
    /// 不能插在 assistant 工具调用与 tool 结果之间(否则 Claude/OpenAI 协议报 400)。
    /// 插入后前一段工具组与时间线收尾,用户气泡起新段,与历史重画的布局一致。
    /// </summary>
    private string? InjectGuidingPrompts()
    {
        var prompt = TakeGuidingPrompts();
        if (prompt is null)
            return null;

        EndTurnTimeline();
        _grantedThisTurn.Clear();
        _deniedThisTurn.Clear();
        var message = new ChatMessage { Role = "user", Content = prompt };
        AddBubble(prompt, mine: true);
        _history.Add(message);
        AddMessageActions(message, allowRegenerate: false);
        RefreshQueueUi();
        UpdateActionButton();
        SaveChatSoon();
        ScrollToEnd();
        return prompt;
    }

    /// <summary>自动压缩:当历史 token 超阈值时,把旧消息摘要为一条「[上下文摘要]」,保留近期消息。</summary>
    private async Task TryCompactAsync(IChatClient client, CancellationToken ct)
    {
        var ep = _settings.ActiveEndpoint();
        var prompt = BuildSystemPrompt();
        if (!ContextCompactor.ShouldCompact(_history, prompt, ep.ContextWindow, ep.MaxOutputTokens, TokenFactor))
            return;

        var (old, recent) = ContextCompactor.Split(_history, ep.ContextWindow, ep.MaxOutputTokens, TokenFactor);
        if (old.Count == 0)
            return;

        AddNotice(Loc.T("正在压缩上下文…"));
        var summary = await ContextCompactor.SummarizeAsync(client, old, ct);
        if (summary is null)
        {
            if (!ct.IsCancellationRequested)
                AddNotice(Loc.T("压缩失败:模型没返回摘要,本轮按窗口裁剪兜底。"));
            return;
        }

        _history.Clear();
        _history.Add(SummaryMessage(summary));
        _history.AddRange(recent);
        // 历史已被替换:不重画的话 _drawnStart 还是旧值,点「加载更早」会白屏。
        RedrawDialog();
        SaveChat();
        // 运行中的压缩提示收进当前轮时间线,不打断折叠外的最终答复。
        AddTurnNotice(Loc.T("上下文已压缩。"));
    }

    /// <summary>
    /// 压缩摘要按 system 身份入历史:它是「历史压缩」不是用户新说的话。
    /// 用 user 身份会让模型把摘要当成用户原话,追问「我刚才说了什么」就串了。
    /// Display 只给界面一行,不把整段摘要铺成气泡。
    /// </summary>
    private static ChatMessage SummaryMessage(string summary) => new()
    {
        Role = "system",
        Content = Loc.T("[上下文摘要] 以下是本会话早期对话的压缩摘要(不是用户新输入),用于延续上下文:\n") + summary,
        Display = Loc.T($"上下文已压缩 · 摘要 {summary.Length} 字"),
    };

    /// <summary>单条消息的一次完整往返(含多步工具循环)。返回 false 表示被取消或出错,驱动据此停。</summary>
    internal async Task<bool> RunOneTurnAsync(
        IChatClient client, List<ToolSpec> tools, ToolContext context, ApprovalMode mode,
        string? requestText, CancellationToken ct)
    {
        AgentLiveReply? live = null;
        ChatUsage? lastUsage = null;
        // 待办收尾兜底每轮只催一次,模型不改也不纠缠。
        var todoNudged = false;
        // 不按步数硬断长任务;仅防连续同参同果原地死循环。
        var loopGuard = new StepLoopGuard();
        // 工具结果限长跟着当前模型的窗口走,循环外取一次就够。
        var epWindow = ContextWindowOfActive;
        // 本轮授权只在一条用户消息内复用:模型同一回合重复发同一条命令不该连点两次允许,
        // 跨回合不继承 —— 用户下一轮没再提,就不该再自动执行。
        _grantedThisTurn.Clear();
        _deniedThisTurn.Clear();
        // 一条用户消息就是一轮:工具组从这一轮的第一条调用开始建。
        _toolGroup = null;
        var judgeContext = JudgeContext(context, requestText);

        try
        {
            for (var step = 0; ; step++)
            {
                // 每步开头先看停止:工具层把取消吞成普通结果时,这道检查是唯一的刹车,
                // 少了它「点了没反应」就变成「点了还多跑一步」。
                ct.ThrowIfCancellationRequested();

                // 回合内也要管上下文:一次排查走十几步工具,只靠头部裁剪会把
                // 最初的任务描述默默丢光。步进间同样按阈值摘要。
                if (step > 0)
                    await TryCompactAsync(client, ct);

                UiWatchdog.SetActivity("等待模型回复");
                live = new AgentLiveReply(this);
                ChatMessage reply;
                try
                {
                    reply = await ChatWithRetryAsync(client, tools, live, ct);
                }
                finally
                {
                    live.Complete();
                }

                lastUsage = client.LastUsage;
                _history.Add(reply);

                if (reply.ToolCalls is not { Count: > 0 })
                {
                    // 待办收尾兜底:最终答复前清单里还有未完成项 → 提醒模型补一次 update_todos,
                    // 这条答复先当中间说明收进时间线;每轮只催一次,不纠缠。
                    if (!todoNudged && TodoTools.NeedsFinishNudge(_todos))
                    {
                        todoNudged = true;
                        live.RenderFinal(reply, allowFinal: false);
                        _history.Add(new ChatMessage
                        {
                            Role = "user",
                            Content = Loc.T(TodoTools.FinishNudgePrompt),
                        });
                        continue;
                    }
                    live.RenderFinal(reply);
                    // 纯文本答复结束也先看有没有点引导的排队:有就把这条答复留在折叠外,接着本轮继续答引导。
                    if (InjectGuidingPrompts() is { } guidedAfterReply)
                    {
                        loopGuard = new StepLoopGuard();
                        judgeContext = JudgeContext(context, guidedAfterReply);
                        continue;
                    }
                    break;
                }

                live.RenderFinal(reply);

                // 同一步多个只读且并发安全的调用:并行跑省墙钟,行与历史仍按原序。
                if (reply.ToolCalls.Count > 1
                    && reply.ToolCalls.All(c => ApprovalPolicy.IsParallelSafeTool(c.Function.Name)))
                {
                    var parallelResults = await RunParallelToolsAsync(reply.ToolCalls, context, ct);
                    // 这一步并行跑完就收口,下一步的思考与工具另起一组。
                    EndToolGroup();
                    SaveChatSoon();
                    if (InjectGuidingPrompts() is { } guidedParallel)
                    {
                        loopGuard = new StepLoopGuard();
                        judgeContext = JudgeContext(context, guidedParallel);
                        continue;
                    }
                    if (!CheckStepLoop(loopGuard, reply.ToolCalls, parallelResults))
                        break;
                    continue;
                }

                // ---- 审批先一次问完:同一步多条命令合成一张卡,不让人连点三张「允许」 ----
                var plans = new List<ToolPlan>(reply.ToolCalls.Count);
                foreach (var call in reply.ToolCalls)
                {
                    SftpToolIntent? sftpIntent = null;
                    string? invalid = null;
                    if (SftpTools.IsSftpTool(call.Function.Name))
                    {
                        try
                        {
                            sftpIntent = SftpToolIntent.Parse(call.Function.Name, call.Function.Arguments);
                        }
                        catch (InvalidOperationException ex)
                        {
                            // 损坏 JSON/未知字段在审批前就失败关闭,不能靠用户点允许来绕过。
                            invalid = Loc.T($"SFTP 参数无效,操作未执行: {ex.Message}");
                        }
                    }

                    var payload = sftpIntent?.Summary ?? ApprovalPayload(call);
                    var title = ApprovalPolicy.IsShellCommandTool(call.Function.Name) ? Loc.T("命令执行确认")
                        : SftpTools.IsSftpTool(call.Function.Name) ? Loc.T("文件操作确认") : Loc.T("操作确认");
                    var plan = new ToolPlan(call, payload ?? "", title) { Invalid = invalid };

                    if (plan.Invalid is null)
                    {
                        // 先定风险档,再按档位与「本轮是否已表态」决定要不要动人。
                        var risk = ApprovalPolicy.Assess(call.Function.Name, payload);
                        var key = ApprovalKey(call.Function.Name, payload);
                        plan.Key = key;
                        plan.Risk = risk;

                        if (mode == ApprovalMode.Manual)
                        {
                            // 人工档:命令逐条看原文,其余只读工具放行。
                            plan.NeedsHuman = !risk.IsReadOnly || ApprovalPolicy.IsShellCommandTool(call.Function.Name);
                        }
                        else if (risk.IsDestructive)
                        {
                            // 不可逆操作任何档位都要人点头,且不复用本轮已给过的授权。
                            plan.NeedsHuman = true;
                            plan.JudgeReason = risk.Reason;
                        }
                        else if (risk.IsReadOnly)
                        {
                            plan.NeedsHuman = false;
                        }
                        else if (_deniedThisTurn.Contains(key))
                        {
                            // 本轮已拒绝过完全相同的操作:不再弹同一张卡,直接回绝。
                            plan.PreDenied = true;
                        }
                        else if (_grantedThisTurn.Contains(key))
                        {
                            plan.JudgeNote = Loc.T("本轮已允许");
                        }
                        else if (risk.Class == RiskClass.Reversible
                            && mode == ApprovalMode.Smart && ApprovalPolicy.IsShellCommandTool(call.Function.Name))
                        {
                            // 白名单认不出的命令交裁判看语义:只读与可逆写放行,只留不可逆给人。
                            // 带写重定向/写开关/命令替换的命令本地没法定死,但不再一律动人 ——
                            // 照样问裁判;只是此时不采信「只读」(信封原则),判只读仍要人确认。
                            var hard = ApprovalPolicy.HasHardWriteSignal(payload ?? "");
                            var verdict = await JudgeCachedAsync(payload ?? "", judgeContext, client, ct);
                            if (verdict is not null && !verdict.IsDestructive && !(hard && verdict.IsReadOnly))
                            {
                                plan.JudgeNote = (verdict.IsReadOnly ? Loc.T("只读") : Loc.T("可逆"))
                                    + (verdict.Reason.Length > 0 ? ": " + verdict.Reason : "");
                                _grantedThisTurn.Add(key);
                            }
                            else
                            {
                                plan.NeedsHuman = true;
                                plan.JudgeReason = verdict is null ? Loc.T("裁判未返回判定,按人工确认")
                                    : hard && verdict.IsReadOnly ? Loc.T("含重定向或写开关,模型判只读仍需人工确认")
                                    : verdict.Reason.Length > 0 ? verdict.Reason
                                    : Loc.T("模型判为不可逆操作");
                            }
                        }
                        // 其余:可逆的界面/文件/连接操作。智能与自动档直接放行。
                    }

                    plans.Add(plan);
                }

                var humans = plans.Where(p => p.NeedsHuman).ToList();
                if (humans.Count == 1)
                {
                    var one = humans[0];
                    one.Approved = await AskApprovalAsync(
                        one.Title, one.Call.Function.Name, one.Payload, ct, one.JudgeReason);
                }
                else if (humans.Count > 1)
                {
                    // 一批操作一次决定:要么全做,要么全不做。
                    var all = await AskApprovalManyAsync(
                        humans.Select(p => (p.Title, p.Payload, p.JudgeReason)).ToList(), ct);
                    foreach (var plan in humans)
                        plan.Approved = all;
                }

                // 人的表态记下来:本回合后续再遇相同操作不再弹卡。
                foreach (var plan in plans)
                {
                    if (plan.Key is null || plan.PreDenied || plan.Invalid is not null || !plan.NeedsHuman)
                        continue;
                    if (plan.Approved && plan.Risk is { IsDestructive: false })
                        _grantedThisTurn.Add(plan.Key);
                    else if (!plan.Approved)
                        _deniedThisTurn.Add(plan.Key);
                }

                // ---- 按原序执行 ----
                var stepResults = new List<string>(plans.Count);
                var replyIndex = _history.Count - 1;
                foreach (var plan in plans)
                {
                    // 停止后不再往下执行剩下的:一条消息里排了三四条命令,
                    // 点停止只该停掉还没开始的,已经跑完的结果照样留在历史里。
                    ct.ThrowIfCancellationRequested();

                    var call = plan.Call;
                    if (plan.Invalid is not null)
                    {
                        AddToolEntry(call, Loc.T("参数无效")).Done(plan.Invalid, null);
                        _history.Add(new ChatMessage
                        {
                            Role = "tool",
                            ToolCallId = call.Id,
                            Content = plan.Invalid,
                        });
                        stepResults.Add(plan.Invalid);
                        continue;
                    }

                    AgentToolEntry? entry = null;
                    // 待办更新不走普通工具行:参数解析成功时在时间线里画成一张「已更新待办」卡。
                    var todoItems = new List<TodoItem>();
                    var todoCard = false;
                    if (call.Function.Name == TodoTools.Name
                        && TodoTools.TryParse(call.Function.Arguments, out var parsedTodos, out _))
                    {
                        todoItems = parsedTodos;
                        todoCard = true;
                    }
                    if (!todoCard && (!plan.NeedsHuman || plan.PreDenied))
                        entry = AddToolEntry(call, plan.JudgeNote);

                    UiWatchdog.SetActivity($"工具 {call.Function.Name}");
                    var toolSw = System.Diagnostics.Stopwatch.StartNew();
                    var rejected = plan.PreDenied || (plan.NeedsHuman && !plan.Approved);
                    var result = plan.PreDenied ? Loc.T("本轮已拒绝过相同操作,未执行")
                        : plan.NeedsHuman && !plan.Approved ? Loc.T("用户拒绝了这次操作")
                        : await RouteAsync(call, context, ct);
                    stepResults.Add(result);

                    // 写类 SFTP 调用被拒:文件虽未改也落一条变更记录(已拒绝);
                    // 批准后的成功/失败记录由 SftpTools 经 FileChanged 回调带真实行数上报。
                    if (rejected)
                    {
                        var denied = FileChanges.FromToolCall(call, FileChangeStatus.Denied);
                        if (denied is not null)
                            OnFileChanged(denied);
                    }

                    if (todoCard)
                        AddTodoUpdateCard(todoItems, replyIndex);
                    // 结果回填到这一条下面(默认收在组里),不另开一块。
                    entry?.Done(result, toolSw.Elapsed);
                    if (toolSw.ElapsedMilliseconds >= 2000)
                        AppLog.Write($"工具 {call.Function.Name} 耗时 {toolSw.Elapsed.TotalSeconds:0.0}s");
                    UiWatchdog.SetActivity("界面空闲");

                    _history.Add(new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = call.Id,
                        // 大结果(读文件/长日志)入历史前先限长:tool 消息裁剪器丢不得,
                        // 不截就会一直占着窗口反复触发压缩。上限按当前模型窗口缩放。
                        Content = ToolResultCap.Apply(result, epWindow),
                    });
                }

                // 一步跑完:这一步的工具组收口,下一步的思考与工具另起一组。
                EndToolGroup();
                SaveChatSoon();
                if (InjectGuidingPrompts() is { } guidedStep)
                {
                    loopGuard = new StepLoopGuard();
                    judgeContext = JudgeContext(context, guidedStep);
                    continue;
                }
                if (!CheckStepLoop(loopGuard, reply.ToolCalls, stepResults))
                    break;
            }

            if (lastUsage is { } usage)
                AddNotice(Loc.T($"本次用量:输入 {usage.PromptTokens} · 输出 {usage.CompletionTokens} tokens"));

            return true;
        }
        catch (OperationCanceledException)
        {
            // 停止时把已收到的半截回答留在历史里,续聊时模型知道自己说过什么。
            KeepInterruptedReply(live);
            AddNotice(Loc.T("已停止。"));
            return false;
        }
        catch (Exception ex)
        {
            // 断流/协议错同样把已收到的半截回答留住:屏幕上可见的字不能
            // 在上下文里蒸发,否则下一轮模型接着答会重复劳动。
            KeepInterruptedReply(live);
            AgentHealthMonitor.Shared.RecordException("agent_loop", ex);
            AddNotice(Loc.T("出错: ") + ex.Message);
            AppLog.Write($"智能体失败: {ex}");
            return false;
        }
        finally
        {
            // 无论跑完还是中止,本轮工具组与操作时间线都收起成一行。
            EndTurnTimeline();
        }
    }

    /// <summary>
    /// 本轮中断时把已上屏的半截回答补进历史(正文与思考都留)。
    /// 只做一次:调用方在 catch 里调,此时 live 已 Complete,内容就是屏上的全部。
    /// </summary>
    private void KeepInterruptedReply(AgentLiveReply? live)
    {
        if (live is null || (!live.HasText && !live.HasThinking))
            return;

        _history.Add(new ChatMessage
        {
            Role = "assistant",
            Content = live.HasText ? live.Text : null,
            Reasoning = live.Thinking,
        });
        _toolResultIndex = null;
    }

    /// <summary>
    /// 并行跑同一步里的只读工具(白名单见 ApprovalPolicy.IsParallelSafeTool,都不需要审批)。
    /// 操作行先按原序建好,结果数组按下标回填,历史顺序不乱;并发体里不碰 UI。
    /// </summary>
    private async Task<string[]> RunParallelToolsAsync(IReadOnlyList<ToolCall> calls, ToolContext context, CancellationToken ct)
    {
        var entries = calls.Select(c => AddToolEntry(c)).ToArray();
        var results = new string[calls.Count];
        var elapsed = new TimeSpan[calls.Count];

        await Task.WhenAll(Enumerable.Range(0, calls.Count).Select(async i =>
        {
            await _toolGate.WaitAsync(ct);
            UiWatchdog.SetActivity($"工具 {calls[i].Function.Name}");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                results[i] = await RouteAsync(calls[i], context, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 用户点了停止:取消必须传回主流程 —— 吞成普通结果会让步进循环接着跑下一步,
                // 界面上就是「点了停止还在动」。
                throw;
            }
            catch (OperationCanceledException)
            {
                results[i] = Loc.T("已取消");
            }
            catch (Exception ex)
            {
                AgentHealthMonitor.Shared.RecordException("tool:" + calls[i].Function.Name, ex);
                results[i] = Loc.T($"工具执行失败: {ex.Message}");
            }
            finally
            {
                elapsed[i] = sw.Elapsed;
                if (sw.ElapsedMilliseconds >= 2000)
                    AppLog.Write($"工具 {calls[i].Function.Name} 耗时 {sw.Elapsed.TotalSeconds:0.0}s");
                _toolGate.Release();
            }
        }));

        for (var i = 0; i < calls.Count; i++)
        {
            entries[i].Done(results[i], elapsed[i]);
            _history.Add(new ChatMessage
            {
                Role = "tool",
                ToolCallId = calls[i].Id,
                Content = ToolResultCap.Apply(results[i], ContextWindowOfActive),
            });
        }
        return results;
    }

    /// <summary>死循环兜底:软提醒不中断执行;连续同参同果达极高阈值才停本轮。</summary>
    private bool CheckStepLoop(StepLoopGuard guard, IReadOnlyList<ToolCall> calls, IReadOnlyList<string> results)
    {
        var action = guard.Observe(calls, results);
        if (action == StepLoopAction.Nudge)
        {
            _history.Add(new ChatMessage { Role = "user", Content = StepLoopGuard.NudgePrompt });
            AddTurnNotice(StepLoopGuard.NudgePrompt);
            return true;
        }
        if (action == StepLoopAction.Stop)
        {
            AddNotice(Loc.T("检测到疑似死循环已自动暂停，可点继续或换指令。"));
            return false;
        }
        return true;
    }

    /// <summary>
    /// 瞬时错误重试:429/5xx/网络层异常退避 1s/3s 再试(有 Retry-After 听它的)。
    /// 只在还没收到任何流式增量时才能重 —— 半截回答已上屏,重发会接出两份。
    /// 配置类错误(401/400)不重,重试也没用。
    /// </summary>
    private async Task<ChatMessage> ChatWithRetryAsync(
        IChatClient client, IReadOnlyList<ToolSpec> tools, AgentLiveReply live, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            // 估算与实际发出的必须是同一份报文:分开建两次,
            // 拿到的是两份历史算出来的量,校准系数就不可信了。
            var wire = WireHistory();
            var estimated = ContextTrimmer.TokensOf(wire);
            try
            {
                var reply = await client.ChatAsync(wire, tools, live.OnDelta, ct);
                if (client.LastUsage is { PromptTokens: > 0 } usage)
                    TokenCalibration.Observe(ActiveModelKey, estimated, usage.PromptTokens);
                return reply;
            }
            catch (Exception ex) when (attempt < ChatRetry.MaxAttempts
                && !live.HasText && !live.HasThinking
                && ChatRetry.IsTransient(ex) && !ct.IsCancellationRequested)
            {
                var delay = ChatRetry.DelayFor(attempt, (ex as ChatHttpException)?.RetryAfterSeconds);
                AddNotice(Loc.T($"模型接口瞬时错误,{delay.TotalSeconds:0} 秒后重试({attempt}/{ChatRetry.MaxAttempts - 1})…"));
                await Task.Delay(delay, ct);
            }
        }
    }
}
