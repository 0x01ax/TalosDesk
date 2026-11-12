using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TalosDesk.Sessions;

namespace TalosDesk.Agent;

/// <summary>
/// 右栏对话面板:模型直连,工具只会碰到终端。
///
/// 审批是硬约束:run_command 每次都要人点一下,只读工具才放行。
/// 模型再怎么想「顺手把配置改了」,也过不了这一关。
/// </summary>
public partial class AgentPanel : UserControl
{
    private const string SystemPrompt = """
        你是 Talos Desk 的运维助手,运行在用户的 Windows 桌面上。

        你可以通过工具访问用户面前正在使用的终端会话:
        - list_sessions:看当前开着哪些会话
        - read_terminal:读当前屏幕的最后若干行,不执行命令
        - run_command:在当前活动会话里执行一条命令,返回执行后的屏幕内容

        工作方式:
        - 先说要做什么,再调用工具;看到输出后再决定下一步。
        - 一次只推进一步,不要凭猜测连续下命令。
        - 命令必须能在当前 shell 里直接执行,保持单行,不要用需要交互确认的参数。
        - 屏幕上已经有的信息,不要重复执行命令去取。
        - 只做用户明确要求的事。删除、改配置、重启服务、装软件这类操作,先说明后果。
        - 回答用中文,简洁,把关键结果和下一步讲清楚。
        """;

    private readonly List<ChatMessage> _history = new();
    private Settings _settings = Settings.Load();
    private CancellationTokenSource? _cts;
    private bool _busy;

    /// <summary>当前活动终端窗格。窗口切换标签/分屏时要更新它。</summary>
    public Func<TerminalPane?>? PaneProvider { get; set; }

    /// <summary>模型配置。设置窗口要改的就是这一份 —— 别处再 Load 一份就成了两份了。</summary>
    public Settings ModelSettings => _settings;

    /// <summary>所有会话标题,给 list_sessions 用。</summary>
    public Func<IReadOnlyList<string>>? SessionProvider { get; set; }

    public AgentPanel()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (!_settings.IsConfigured)
                AddNotice("尚未配置模型。点右上角「模型」填写接口地址、密钥与模型名。");
        };
    }

    private async void OnSend(object sender, RoutedEventArgs e) => await SendAsync();

    private async void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            return;

        e.Handled = true;
        await SendAsync();
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e) => ShowSettingsDialog();

    /// <summary>
    /// 顶栏的设置入口也走这里:模型地址和密钥只存在这一个地方。
    ///
    /// 设置窗口现在有外观/快捷键/模型三页,外观和快捷键是即时生效的。
    /// 这个入口在助手面板里,拿不到主窗口的回调 —— 那就让主窗口那边自己挂。
    /// </summary>
    public void ShowSettingsDialog()
    {
        var window = new SettingsWindow(_settings, AppPreferences.Instance)
        {
            Owner = Window.GetWindow(this),
        };

        window.ShowDialog();
    }

    private async Task SendAsync()
    {
        if (_busy)
            return;

        var text = Input.Text.Trim();
        if (text.Length == 0)
            return;

        if (!_settings.IsConfigured)
        {
            AddNotice("先点右上角「模型」填写接口与密钥。");
            return;
        }

        Input.Clear();
        AddBubble(text, mine: true);
        _history.Add(new ChatMessage { Role = "user", Content = text });

        _busy = true;
        SendButton.IsEnabled = false;
        _cts = new CancellationTokenSource();

        try
        {
            var client = new LlmClient(_settings);

            for (var step = 0; step < _settings.MaxSteps; step++)
            {
                var thinking = AddBubble("…", mine: false);
                ChatMessage reply;
                try
                {
                    reply = await client.ChatAsync(WireHistory(), TerminalTools.Specs, _cts.Token);
                }
                finally
                {
                    Dialog.Children.Remove(thinking);
                }

                _history.Add(reply);

                if (!string.IsNullOrWhiteSpace(reply.Content))
                    AddBubble(reply.Content, mine: false);

                if (reply.ToolCalls is not { Count: > 0 })
                    break;

                foreach (var call in reply.ToolCalls)
                {
                    var approved = true;
                    if (call.Function.Name == "run_command")
                    {
                        approved = await AskApprovalAsync(ReadCommand(call.Function.Arguments));
                    }
                    else
                    {
                        AddToolLine("› " + call.Function.Name);
                    }

                    var result = approved
                        ? await TerminalTools.ExecuteAsync(
                            call,
                            () => PaneProvider?.Invoke(),
                            () => SessionProvider?.Invoke() ?? Array.Empty<string>(),
                            _cts.Token)
                        : "用户拒绝了这条命令";

                    _history.Add(new ChatMessage
                    {
                        Role = "tool",
                        ToolCallId = call.Id,
                        Content = result,
                    });
                }
            }
        }
        catch (Exception ex)
        {
            AddNotice("出错: " + ex.Message);
            AppLog.Write($"智能体失败: {ex}");
        }
        finally
        {
            _busy = false;
            SendButton.IsEnabled = true;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private List<ChatMessage> WireHistory()
    {
        var list = new List<ChatMessage>(_history.Count + 1)
        {
            new() { Role = "system", Content = SystemPrompt },
        };
        list.AddRange(_history);
        return list;
    }

    // ---- 对话渲染 ----

    private Border AddBubble(string text, bool mine)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            LineHeight = 19,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var bubble = new Border
        {
            Child = block,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = mine ? new Thickness(28, 0, 0, 8) : new Thickness(0, 0, 8, 8),
            HorizontalAlignment = mine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        bubble.SetResourceReference(Border.BackgroundProperty, mine ? "AccentFillBrush" : "BgInsetBrush");

        Dialog.Children.Add(bubble);
        ScrollToEnd();
        return bubble;
    }

    private void AddToolLine(string text)
    {
        var line = new TextBlock
        {
            Text = text,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        line.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        line.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

        Dialog.Children.Add(line);
        ScrollToEnd();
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

    /// <summary>命令卡片。模型给出命令后,必须有人点「执行」才会真的发到终端。</summary>
    private async Task<bool> AskApprovalAsync(string command)
    {
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var commandText = new TextBlock
        {
            Text = command,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        commandText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        commandText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

        var approve = MakeButton("执行", "AccentFillBrush");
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
        stack.Children.Add(commandText);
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
            buttons.Visibility = Visibility.Collapsed;

            var verdict = new TextBlock
            {
                Text = ok ? "已执行" : "已拒绝",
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

        Dialog.Children.Add(card);
        ScrollToEnd();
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

    private void ScrollToEnd()
    {
        Dispatcher.InvokeAsync(DialogScroll.ScrollToEnd, DispatcherPriority.Background);
    }

    private static string ReadCommand(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.TryGetProperty("command", out var command)
                ? command.GetString() ?? "(空命令)"
                : "(空命令)";
        }
        catch
        {
            return json;
        }
    }
}
