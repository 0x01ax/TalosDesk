using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 对话输入区与排队引导的界面回归:
/// ① 排队项点引导后按钮变转圈等待、同一项不重复入队,注入时只取走一次;
/// ② 输入框行距/左内边距对齐且光标不再被内置行尾 -1px 压到汉字上;
/// ③ 图片附件按 Qoder 示例画成方形缩略图卡。
/// </summary>
public class AgentComposerUiTests
{
    [Fact]
    public void GuideQueuedShowsSpinnerAndTakesGuidingOnlyOnce() => AvaloniaUi.Run(() =>
    {
        var panel = new AgentPanel();
        panel.EnqueueQueued("先看一下当前配置");
        panel.EnqueueQueued("顺便核对安全域策略");

        panel.GuideQueued(1);
        panel.GuideQueued(1); // 连点两次不能重复触发

        Assert.Equal(2, panel.QueueCount);
        Assert.False(panel.IsQueueItemGuiding(0));
        Assert.True(panel.IsQueueItemGuiding(1));

        var row = panel.BuildQueueRow(1);
        var grid = Assert.IsType<Grid>(row.Child);
        var guide = grid.Children.OfType<Button>().Single(b => Grid.GetColumn(b) == 2);
        Assert.Equal(Loc.T("引导"), ToolTip.GetTip(guide));
        var icon = Assert.IsType<AgentIcon>(guide.Content);
        Assert.IsType<RotateTransform>(icon.RenderTransform);

        Assert.Equal("顺便核对安全域策略", panel.TakeGuidingPrompts());
        Assert.Null(panel.TakeGuidingPrompts());
        Assert.Equal(1, panel.QueueCount);
    });

    [Fact]
    public void ComposerUsesTopAlignedSpacingAndOverlayCaretAtAdvanceEdge() => AvaloniaUi.Run(() =>
    {
        var panel = new AgentPanel();
        var window = new Window { Width = 560, Height = 520, Content = panel };
        try
        {
            window.Show();
            window.UpdateLayout();

            var input = panel.ComposerInput;
            Assert.Equal(AgentUi.BodyLineHeight, input.LineHeight);
            Assert.Equal(VerticalAlignment.Top, input.VerticalContentAlignment);
            Assert.True(input.Padding.Left < 6, $"左内边距过大导致文字与底栏错位: {input.Padding}");

            input.Text = "实打实打算";
            input.Focus();
            input.CaretIndex = 4;
            window.UpdateLayout();
            input.CaretIndex = 5;
            window.UpdateLayout();

            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().First();
            Assert.True(AgentComposerCaret.TryGetOverlayRect(input, out var caretRect), "输入框未挂自绘光标覆盖层");
            // 内置 CaretBrush 必须透明,避免双光标重叠。
            Assert.Equal(0, Assert.IsAssignableFrom<ISolidColorBrush>(input.CaretBrush).Color.A);
            // 行尾光标 X 必须落在文本推进宽度处,不能再左移 1px 压进最后一个汉字的右边缘。
            Assert.True(caretRect.X >= presenter.CursorRectangle.X - 0.01,
                $"光标 X={caretRect.X} 小于推进边界 {presenter.CursorRectangle.X}");
            Assert.InRange(caretRect.Width, 1.0, 2.5);
            Assert.True(caretRect.Height < presenter.CursorRectangle.Height);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void ImageAttachmentBuildsSquareThumbnailCardWithRemoveButton() => AvaloniaUi.Run(() =>
    {
        var panel = new AgentPanel();
        var dir = Path.Combine(Path.GetTempPath(), "talos-attach-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "shot.png");
        // 1x1 PNG;解码器只验缩略图控件存在,不挑分辨率。
        File.WriteAllBytes(path, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg=="));
        try
        {
            var card = panel.BuildAttachmentCard(new ChatAttachment(path, IsImage: true), 0);
            Assert.Equal(card.Width, card.Height);
            Assert.InRange(card.Width, 40, 72);
            Assert.NotNull(card.GetLogicalDescendants().OfType<Image>().FirstOrDefault(i => i.Source is Bitmap));
            var close = Assert.Single(card.GetLogicalDescendants().OfType<Button>(),
                b => Equals(ToolTip.GetTip(b), Loc.T("移除附件")));
            Assert.Equal(0, close.MinHeight);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    });

    [Fact]
    public void GuidingPromptInjectedAfterToolResultsAndTurnContinues() => AvaloniaUi.Run(() =>
    {
        var panel = new AgentPanel();
        var client = new SteerStubClient();
        try
        {
            panel.EnqueueQueued("顺便核对安全域策略");
            panel.GuideQueued(0);

            var context = new ToolContext
            {
                Sessions = () => Array.Empty<HostSession>(),
                ActivePane = () => null,
                Settings = panel.ModelSettings,
            };
            var task = panel.RunOneTurnAsync(
                client, new List<ToolSpec>(), context, ApprovalMode.Auto, "查配置", CancellationToken.None);
            AvaloniaUi.PumpUntil(task);
            Assert.True(task.Result);

            var wire = client.SecondWire;
            Assert.NotNull(wire);
            Assert.Equal(2, client.Calls);
            // 模型第二次收到的上下文:assistant(带工具调用) → tool 结果 → 引导 user,不能拆开工具配对。
            var assistantCallIdx = wire!.ToList().FindIndex(m => m.Role == "assistant" && m.ToolCalls is { Count: > 0 });
            Assert.True(assistantCallIdx >= 0);
            Assert.Equal("tool", wire[assistantCallIdx + 1].Role);
            Assert.Equal("call-1", wire[assistantCallIdx + 1].ToolCallId);
            Assert.Equal("user", wire[assistantCallIdx + 2].Role);
            Assert.Equal("顺便核对安全域策略", wire[assistantCallIdx + 2].Content);
            Assert.Equal(1, wire.Count(m => m.Role == "user" && m.Content == "顺便核对安全域策略"));
            Assert.Equal(0, panel.QueueCount);
        }
        finally
        {
            // 停掉 500ms 防抖存档计时器,测试会话不落用户 chats 目录。
            var timer = typeof(AgentPanel).GetField("_saveTimer", BindingFlags.Instance | BindingFlags.NonPublic)
                ?.GetValue(panel) as DispatcherTimer;
            timer?.Stop();
        }
    });

    private sealed class SteerStubClient : IChatClient
    {
        public int Calls { get; private set; }
        public List<ChatMessage>? SecondWire { get; private set; }
        public ChatUsage? LastUsage => null;

        public Task<ChatMessage> ChatAsync(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools,
            Action<ChatDelta>? onDelta, CancellationToken ct)
        {
            Calls++;
            if (Calls == 1)
            {
                return Task.FromResult(new ChatMessage
                {
                    Role = "assistant",
                    Content = "先列一下会话",
                    ToolCalls = new List<ToolCall>
                    {
                        new() { Id = "call-1", Function = new FunctionCall { Name = "list_sessions", Arguments = "{}" } },
                    },
                });
            }

            SecondWire = messages.ToList();
            return Task.FromResult(new ChatMessage { Role = "assistant", Content = "已按引导核对完" });
        }

        public Task<string> VisionAsync(byte[] png, string prompt, CancellationToken ct) =>
            Task.FromResult(string.Empty);
    }
}
