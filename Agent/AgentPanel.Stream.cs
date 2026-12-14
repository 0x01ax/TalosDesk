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
/// 流式回答的活组件:边收边渲染的 LiveReply、思考折叠块、工具结果行。
/// </summary>
public partial class AgentPanel : UserControl
{

    /// <summary>
    /// 工具调用行:表头是「› 工具名 · 耗时」,结果正文挂在下面默认收起;
    /// 有结果时表头带 ▸/▾,点一下展开 —— 用户能核对模型到底看到了什么。
    /// </summary>
    private sealed class ToolRow
    {
        /// <summary>界面展示上限:结果入历史时已限长,这里再收一道,免得一次展开重排几万字符。</summary>
        private const int MaxShownChars = 4000;

        private readonly TextBlock _header;
        private readonly TextBlock _body;
        private readonly ScrollViewer _viewport;
        private string _caption;
        private string _text = "";
        private bool _expanded;

        public StackPanel Root { get; }

        public ToolRow(string caption)
        {
            _caption = caption;

            _header = new TextBlock
            {
                Text = caption,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            };
            _header.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            _header.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

            _body = new TextBlock
            {
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            _body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            _body.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");

            _viewport = new ScrollViewer
            {
                Content = _body,
                MaxHeight = 240,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 0, 0, 6),
            };

            Root = new StackPanel();
            Root.Children.Add(_header);
            Root.Children.Add(_viewport);
        }

        /// <summary>往表头续一段(耗时之类),与结果分开挂,顺序不乱。</summary>
        public void AppendSuffix(string suffix)
        {
            _caption += suffix;
            RenderHeader();
        }

        /// <summary>挂上结果正文;带截屏存档的结果顺带把画面缩略图挂出来,不用用户自己去找图。</summary>
        public void Attach(string? result)
        {
            if (string.IsNullOrWhiteSpace(result))
                return;

            var (text, shot) = SplitShot(result);
            _text = text.Length <= MaxShownChars
                ? text
                : text[..MaxShownChars] + $"\n…(共 {text.Length} 字符,界面只显示前 {MaxShownChars} 字符)…";
            _body.Text = _text;
            _header.Cursor = Cursors.Hand;
            _header.MouseLeftButtonUp += (_, _) => Toggle();
            RenderHeader();

            if (shot is not null && BuildShot(shot) is { } preview)
                Root.Children.Add(preview);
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

        private void Toggle()
        {
            _expanded = !_expanded;
            _viewport.Visibility = _expanded ? Visibility.Visible : Visibility.Collapsed;
            RenderHeader();
        }

        private void RenderHeader() =>
            _header.Text = (_text.Length == 0 ? "" : _expanded ? "▾ " : "▸ ") + _caption;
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
        private readonly TextBlock _body;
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

            _body = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };
            _body.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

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

        public void Append(string piece) => AppendRun(_body, piece);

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
