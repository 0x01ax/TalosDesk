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
/// 流式回答的活组件:边收边渲染的 LiveReply、思考折叠块、工具调用组。
/// </summary>
public partial class AgentPanel : UserControl
{

    /// <summary>
    /// 一轮里的工具调用合成一组 —— 一个问题跑过哪些命令、结果是什么,
    /// 收起时只占一行(「▸ 4 条命令 · 0.6s」),展开按执行顺序列出。
    /// 运行中自动展开(看得见正在跑什么),本轮结束自动收起(不留一屏噪音)。
    /// </summary>
    internal sealed class ToolGroupRow
    {
        /// <summary>界面展示上限:结果入历史时已限长,这里再收一道,免得一次展开重排几万字符。</summary>
        private const int MaxShownChars = 4000;

        private readonly TextBlock _header;
        private readonly StackPanel _list;
        private readonly Border _body;
        private int _count;
        private TimeSpan _total;
        private bool _onlyCommands = true;
        private bool _expanded;

        public StackPanel Root { get; }

        public ToolGroupRow(bool expanded)
        {
            _header = new TextBlock
            {
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4),
                Cursor = Cursors.Hand,
            };
            _header.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            _header.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            _header.MouseLeftButtonUp += (_, _) => Toggle();

            _list = new StackPanel();
            _body = new Border
            {
                Child = _list,
                BorderThickness = new Thickness(2, 0, 0, 0),
                Padding = new Thickness(8, 2, 0, 0),
                Margin = new Thickness(0, 0, 0, 4),
            };
            _body.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

            Root = new StackPanel { Margin = new Thickness(0, 0, 6, 3) };
            Root.Children.Add(_header);
            Root.Children.Add(_body);

            _expanded = expanded;
            _body.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            RenderHeader();
        }

        /// <summary>先出条目,结果稍后回填 —— 命令跑到一半也能看见跑的到底是什么。</summary>
        public ToolEntry Begin(string label, bool isCommand)
        {
            _count++;
            if (!isCommand)
                _onlyCommands = false;
            if (!_expanded)
            {
                _expanded = true;
                _body.Visibility = Visibility.Visible;
            }

            var entry = new ToolEntry(this, label);
            _list.Children.Add(entry.Root);
            RenderHeader();
            return entry;
        }

        /// <summary>本轮收尾:收起成一行。想回看随时点开。</summary>
        public void Finish()
        {
            _expanded = false;
            _body.Visibility = Visibility.Collapsed;
            RenderHeader();
        }

        private void OnEntryDone(TimeSpan? elapsed)
        {
            if (elapsed is { } span)
                _total += span;
            RenderHeader();
        }

        private void Toggle()
        {
            _expanded = !_expanded;
            _body.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            RenderHeader();
        }

        private void RenderHeader()
        {
            // 全是命令就叫「命令」,掺了界面/文件操作就叫「操作」—— 话术跟着实际内容。
            var noun = _onlyCommands ? "命令" : "操作";
            _header.Text = (_expanded ? "▾ " : "▸ ") + _count + " 条" + noun
                + (_total > TimeSpan.Zero ? " · " + Elapsed.Describe(_total) : "");
        }

        /// <summary>组内一条:命令行(命令显原文、别的工具显名字)+ 可选中的结果正文 + 截屏缩略图。</summary>
        public sealed class ToolEntry
        {
            private readonly ToolGroupRow _group;
            private readonly string _label;
            private readonly TextBox _line;
            private bool _done;

            public StackPanel Root { get; }

            public ToolEntry(ToolGroupRow group, string label)
            {
                _group = group;
                _label = label;
                _line = SelectableText.Plain(label, 10.5, "TextFaintBrush", mono: true);
                _line.Margin = new Thickness(0, 0, 0, 2);

                Root = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
                Root.Children.Add(_line);
            }

            /// <summary>挂上结果与耗时;带截屏存档的顺带把画面缩略图挂出来,不用自己去找图。</summary>
            public void Done(string? result, TimeSpan? elapsed)
            {
                if (_done)
                    return;
                _done = true;
                if (elapsed is { } span)
                    _line.Text = _label + " · " + Elapsed.Describe(span);
                _group.OnEntryDone(elapsed);

                if (string.IsNullOrWhiteSpace(result))
                    return;

                var (text, shot) = SplitShot(result);
                if (text.Trim().Length > 0)
                {
                    Root.Children.Add(SelectableText.Plain(
                        text.Length <= MaxShownChars
                            ? text.TrimEnd()
                            : text[..MaxShownChars] + $"\n…(共 {text.Length} 字符,界面只显示前 {MaxShownChars} 字符)…",
                        10.5, "TextDimBrush", mono: true));
                }

                if (shot is not null && BuildShot(shot) is { } preview)
                    Root.Children.Add(preview);
            }
        }

        /// <summary>结果尾部的「[截屏] 路径」抽出来:文字照旧进正文,图片单独挂缩略图。</summary>
        private static (string Text, string? Shot) SplitShot(string result)
        {
            const string marker = "\n[截屏] ";
            var at = result.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
                return (result, null);

            var path = result[(at + marker.Length)..].Trim();
            return path.Length > 0 && System.IO.File.Exists(path)
                ? (result[..at], path)
                : (result, null);
        }

        /// <summary>截屏缩略图:缩到 640 宽解码,点一下交给系统看图程序开原图。</summary>
        private static FrameworkElement? BuildShot(string path)
        {
            BitmapImage bitmap;
            try
            {
                bitmap = new BitmapImage();
                bitmap.BeginInit();
                bitmap.CacheOption = BitmapCacheOption.OnLoad;
                bitmap.DecodePixelWidth = 640;
                bitmap.UriSource = new Uri(path);
                bitmap.EndInit();
                bitmap.Freeze();
            }
            catch
            {
                // 图读不出来就只留文字结果,不因一张缩略图打断整轮
                return null;
            }

            var image = new Image
            {
                Source = bitmap,
                Stretch = Stretch.Uniform,
                MaxHeight = 220,
                HorizontalAlignment = HorizontalAlignment.Left,
            };

            var frame = new Border
            {
                Child = image,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand,
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            frame.SetResourceReference(Border.BorderBrushProperty, "LineStrongBrush");
            frame.MouseLeftButtonUp += (_, _) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
                    {
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // 没有默认看图程序就算了,不弹框打断对话
                }
            };
            return frame;
        }
    }


    // ---- 流式回答的活气泡 ----

    /// <summary>
    /// 一轮流式回答的 UI 状态:思考进灰色折叠块,正文进左侧气泡,边收边追加。
    /// 回调来自 ChatAsync 的 await 续体,发起在 UI 线程,所以续体也在 UI 线程。
    /// </summary>
    private sealed class LiveReply
    {
        private readonly AgentPanel _panel;
        private readonly StringBuilder _text = new();
        private readonly StringBuilder _thinking = new();
        private readonly StringBuilder _pendingThink = new();
        private readonly StringBuilder _pendingText = new();
        private ThinkingCard? _thinkCard;
        private Border? _bubble;
        private TextBlock? _block;
        private DispatcherTimer? _flush;

        public LiveReply(AgentPanel panel) => _panel = panel;

        public bool HasText => _text.Length > 0;
        public bool HasThinking => _thinking.Length > 0;
        public string Text => _text.ToString();
        public string? Thinking => _thinking.Length > 0 ? _thinking.ToString() : null;

        public void OnDelta(ChatDelta delta)
        {
            // 增量只进缓冲,上屏交给 50ms 批刷:长回答几千个碎片,
            // 逐片全量重赋 Text 是 O(n²) 拷贝加布局,体感无差 CPU 大降。
            if (!string.IsNullOrEmpty(delta.Thinking))
            {
                _thinking.Append(delta.Thinking);
                if (_thinkCard is null)
                {
                    _thinkCard = new ThinkingCard("");
                    _panel.Dialog.Children.Add(_thinkCard.Root);
                }
                _pendingThink.Append(delta.Thinking);
                EnsureFlush();
            }

            if (!string.IsNullOrEmpty(delta.Text))
            {
                _text.Append(delta.Text);
                if (_bubble is null)
                {
                    _block = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 12.5,
                        LineHeight = 19,
                    };
                    _block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                    _bubble = _panel.AddBubbleCore(_block, mine: false);
                }
                _pendingText.Append(delta.Text);
                EnsureFlush();
            }
        }

        private void EnsureFlush()
        {
            if (_flush is not null)
                return;
            _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _flush.Tick += (_, _) => Flush();
            _flush.Start();
        }

        private void Flush()
        {
            if (_pendingThink.Length == 0 && _pendingText.Length == 0)
                return;
            if (_pendingThink.Length > 0)
            {
                _thinkCard!.Append(_pendingThink.ToString());
                _pendingThink.Clear();
            }
            if (_pendingText.Length > 0)
            {
                // Inlines 增量追加:只布局新增的 Run,不再全量重赋 Text 重排整段。
                AppendRun(_block!, _pendingText.ToString());
                _pendingText.Clear();
            }
            _panel.ScrollToEnd();
        }

        /// <summary>流结束:停批刷把剩余增量上屏,思考块收起。取消时也走这里,半截内容留在屏上。</summary>
        public void Complete()
        {
            _flush?.Stop();
            _flush = null;
            Flush();
            _thinkCard?.Collapse();

            // 取消或出错时正文就停在这行临时 TextBlock 上:换成可选中的文本框,
            // 半截回答也能拖选复制。成功时 RenderFinal 会再换成 Markdown 版。
            if (_bubble is not null && ReferenceEquals(_bubble.Child, _block) && _text.Length > 0)
                _bubble.Child = SelectableText.Plain(_text.ToString());
        }

        /// <summary>整轮拿到后:正文换成轻量 Markdown 渲染(代码块/加粗/行内代码)。</summary>
        public void RenderFinal(ChatMessage reply)
        {
            if (string.IsNullOrWhiteSpace(reply.Content))
                return;

            if (_bubble is not null)
                _bubble.Child = MarkdownLite.Render(reply.Content!);
            else
                _panel.AddMarkdownBubble(reply.Content!);
            // 带工具调用的中间回答不给「重新生成」:那会把整轮倒回去,语义不直觉。
            _panel.AddMessageActions(reply, allowRegenerate: reply.ToolCalls is not { Count: > 0 });
            _panel.ScrollToEnd();
        }
    }

    /// <summary>
    /// 思考内容折叠块:流式时展开跟着长,结束后收起并报耗时(「思考了 8.3s」,Qoder 式);
    /// 点标题仍能展开看内容,但话术只报时间,不写「点击展开」这类动词。
    /// 历史重画没有计时数据,话术退化为「思考过程」。
    /// </summary>
    private sealed class ThinkingCard
    {
        private readonly TextBlock _header;
        private readonly TextBox _body;
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private bool _expanded = true;
        private string _label = "思考中…";

        public Border Root { get; }

        public ThinkingCard(string text)
        {
            _header = new TextBlock
            {
                Text = RenderHeader(),
                FontSize = 11,
                Cursor = Cursors.Hand,
            };
            _header.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            _header.MouseLeftButtonUp += (_, _) => Toggle();

            _body = SelectableText.Plain(text, 11.5, "TextDimBrush");
            _body.Margin = new Thickness(0, 4, 0, 0);

            var stack = new StackPanel();
            stack.Children.Add(_header);
            stack.Children.Add(_body);

            Root = new Border
            {
                Child = stack,
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10, 6, 10, 6),
                Margin = new Thickness(0, 0, 8, 8),
            };
            Root.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
            Root.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");

            if (text.Length > 0)
            {
                // 历史重画:拿不到当初的耗时,只报「思考过程」。
                _label = "思考过程";
                Collapse();
            }
        }

        public void Append(string piece) => _body.AppendText(piece);

        public void Collapse()
        {
            _expanded = false;
            _body.Visibility = Visibility.Collapsed;
            if (_label == "思考中…")
                _label = $"思考了 {Elapsed.Describe(_sw.Elapsed)}";
            _header.Text = RenderHeader();
        }

        private void Toggle()
        {
            _expanded = !_expanded;
            _body.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            _header.Text = RenderHeader();
        }

        private string RenderHeader() => (_expanded ? "▾ " : "▸ ") + _label;
    }

    /// <summary>
    /// 流式追加一颗 Run;攒到 128 颗合并成一颗 —— 增量优势不变,
    /// 长回答的排版树不会随字数一直膨胀。
    /// </summary>
    internal static void AppendRun(TextBlock block, string piece)
    {
        block.Inlines.Add(new Run(piece));
        if (block.Inlines.Count < 128)
            return;
        var merged = block.Text;
        block.Inlines.Clear();
        block.Inlines.Add(new Run(merged));
    }

}
