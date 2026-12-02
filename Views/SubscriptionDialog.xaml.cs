using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TalosDesk.Chrome;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;

namespace TalosDesk.Views;

/// <summary>
/// 订阅导入:贴一个订阅地址(或直接粘内容) → 解析 → 预览勾选 → 入库。
///
/// 【为什么要预览这一步】订阅是别人给的清单,一次几十上百条。全盘收下会带来
/// 一堆用不上的节点(协议不支持、加密方式没实现、缺口令);
/// 预览让用户只留自己要的,并且把「为什么这条不可用」写在那一行上。
///
/// 同一个窗口也用来改订阅源本身(地址、间隔),省一个对话框。
/// </summary>
public partial class SubscriptionDialog : Window
{
    private sealed class PreviewRow
    {
        public required SubscriptionEntry Entry { get; init; }
        public required CheckBox Box { get; init; }
        public required FrameworkElement Container { get; init; }

        /// <summary>那一行的说明文字(延迟结果接在它后面)。</summary>
        public required TextBlock Detail { get; init; }

        /// <summary>没测延迟时的原文。重测时从它重新拼,不会越接越长。</summary>
        public required string BaseDetail { get; init; }
    }

    private readonly SubscriptionSource _source;
    private readonly bool _editing;
    private readonly List<PreviewRow> _rows = new();

    private bool _urlMode = true;
    private string _summary = "";

    /// <summary>本次入库的结果;取消或只看不导时各项为 0。</summary>
    public SubscriptionImportResult Result { get; private set; } = new(0, 0, 0);

    /// <summary>保存/更新过的订阅源;没勾「保存为订阅源」时为 null。</summary>
    public SubscriptionSource? SavedSource { get; private set; }

    public SubscriptionDialog(SubscriptionSource? existing)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        // 「全选可用」默认勾上。必须放在 InitializeComponent 之后:XAML 里设
        // 会在控件字段按声明顺序赋值的途中触发 Checked,那时 UpdateCount 依赖的
        // ImportButton 还不存在。
        SelectAllBox.IsChecked = true;

        _editing = existing is not null;
        _source = existing is null ? new SubscriptionSource() : Copy(existing);

        Title = _editing ? "编辑订阅源" : "导入订阅";
        NameBox.Text = _source.Name;
        UrlBox.Text = _source.Url;
        IntervalBox.Text = _source.IntervalMinutes.ToString();
        AutoSyncCheck.IsChecked = _source.AutoSync;

        if (_editing)
        {
            // 编辑既有订阅源时总是要写回它自己,这个勾选框只会让人以为可以「不保存」。
            SaveSourceCheck.IsChecked = true;
            SaveSourceCheck.IsEnabled = false;
            SaveSourceCheck.ToolTip = "编辑既有订阅源会直接保存";

            if (_source.UrlUnreadable)
                Warn("这个订阅源的地址解不开了(换了机器或用户?),请重新填一次。");
        }

        Loaded += (_, _) => UrlBox.Focus();
    }

    private static SubscriptionSource Copy(SubscriptionSource source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        // 走密文 setter 再解一次:解不开时 UrlUnreadable 会重新被置上,对话框据以提示重填。
        UrlCipher = source.UrlCipher,
        AutoSync = source.AutoSync,
        IntervalMinutes = source.IntervalMinutes,
        LastSync = source.LastSync,
        LastError = source.LastError,
        FailureCount = source.FailureCount,
        NextAttempt = source.NextAttempt,
        LastSummary = source.LastSummary,
    };

    // ---- 来源方式 ----

    private void OnPickUrlMode(object sender, RoutedEventArgs e) => SetUrlMode(true);

    private void OnPickPasteMode(object sender, RoutedEventArgs e) => SetUrlMode(false);

    private void SetUrlMode(bool url)
    {
        _urlMode = url;
        UrlTab.Tag = url ? "active" : null;
        PasteTab.Tag = url ? null : "active";
        UrlPanel.Visibility = url ? Visibility.Visible : Visibility.Collapsed;
        PastePanel.Visibility = url ? Visibility.Collapsed : Visibility.Visible;

        // 粘贴进来的内容没有地址,存成订阅源就没法定时刷新。
        SaveSourceCheck.IsEnabled = url || _editing;
        if (!url && !_editing)
            SaveSourceCheck.IsChecked = false;
        else if (url && !_editing)
            SaveSourceCheck.IsChecked = true;

        if (!url)
            PasteBox.Focus();
    }

    // ---- 拉取 / 解析 ----

    private async void OnFetch(object sender, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (url.Length == 0)
        {
            Warn("先填订阅地址。");
            UrlBox.Focus();
            return;
        }

        SetBusy(true, "正在拉取订阅…");
        try
        {
            var entries = await SubscriptionSync.FetchEntriesAsync(url, CancellationToken.None);
            ShowPreview(entries);
            StatusText.Text = $"拉取成功,共 {entries.Count} 条。不可用的会在行尾写明原因。";
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, "DangerBrush");
        }
        finally
        {
            SetBusy(false, null);
        }
    }

    private void OnParsePaste(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(PasteBox.Text))
        {
            Warn("先把订阅内容粘进来。");
            return;
        }

        try
        {
            var entries = SubscriptionSync.ParseText(PasteBox.Text);
            ShowPreview(entries);
            StatusText.Text = $"解析出 {entries.Count} 条。";
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message, "DangerBrush");
        }
    }

    // ---- 预览 ----

    private void ShowPreview(List<SubscriptionEntry> entries)
    {
        var plan = SubscriptionImporter.Plan(entries, ProxyStore.Instance.Proxies);

        // 同一条可能同时落进「新增」和「不可用」以外的多个集合里?不会 —— Plan 每条只归类一次。
        var status = new Dictionary<SubscriptionEntry, string>();
        foreach (var entry in plan.New)
            status[entry] = "新增";
        foreach (var entry in plan.Refreshed)
            status[entry] = "更新";
        foreach (var entry in plan.Unchanged)
            status[entry] = "已导入";
        foreach (var entry in plan.Unsupported)
            status[entry] = "不可用";

        _summary = plan.Summary;
        PreviewHost.Children.Clear();
        _rows.Clear();

        foreach (var entry in entries)
        {
            if (!status.TryGetValue(entry, out var tag))
                continue; // 订阅里重复出现的同一节点

            var row = BuildRow(entry, tag);
            _rows.Add(row);
            PreviewHost.Children.Add(row.Container);
        }

        UpdateCount();
    }

    private PreviewRow BuildRow(SubscriptionEntry entry, string tag)
    {
        var usable = entry.Usable;
        var title = string.IsNullOrWhiteSpace(entry.Name)
            ? $"({(entry.RawType.Length > 0 ? entry.RawType : "未知类型")})"
            : entry.Name;

        var label = new TextBlock
        {
            Text = title,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty,
            usable ? "TextBrush" : "TextFaintBrush");

        var box = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            IsChecked = tag is "新增" or "更新",
            IsEnabled = usable,
            Content = label,
        };
        box.Checked += (_, _) => UpdateCount();
        box.Unchecked += (_, _) => UpdateCount();

        // 证书这一层对自签机场是真实的分叉:用户得知道自己在信什么。
        // 钉扎要有 pin 才说「已钉扎」—— 单写 pin 不写 insecure 时链校验照样会失败,
        // 所以两者分开标。
        var security = entry.Node switch
        {
            { PinSha256.Length: 64 } => " · 证书已钉扎",
            { AllowInsecure: true } => " · 不校验证书",
            _ => "",
        };

        var detail = new TextBlock
        {
            Text = usable
                ? $"{tag} · {entry.RawType} {entry.Endpoint}{security}"
                : $"{tag} · {entry.RawType} {entry.Endpoint} · {entry.Unsupported}",
            FontSize = 10.5,
            Margin = new Thickness(20, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty,
            usable ? "TextFaintBrush" : "DangerBrush");

        var panel = new StackPanel();
        panel.Children.Add(box);
        panel.Children.Add(detail);

        var container = new Border
        {
            Child = panel,
            Padding = new Thickness(0, 4, 0, 5),
            ToolTip = entry.RawLine.Length > 0 ? entry.RawLine : null,
        };

        return new PreviewRow
        {
            Entry = entry,
            Box = box,
            Container = container,
            Detail = detail,
            BaseDetail = detail.Text,
        };
    }

    private void OnSelectAll(object sender, RoutedEventArgs e) => SetAll(checkedState: true);

    private void OnUnselectAll(object sender, RoutedEventArgs e) => SetAll(checkedState: false);

    private void SetAll(bool checkedState)
    {
        foreach (var row in _rows)
        {
            if (row.Box.IsEnabled)
                row.Box.IsChecked = checkedState;
        }

        UpdateCount();
    }

    private void UpdateCount()
    {
        // XAML 初始化期间控件字段是按声明顺序逐个赋值的,事件可能先到;
        // 两个控件都要判,只判 PreviewCount 不够(它会比 ImportButton 先就位)。
        if (PreviewCount is null || ImportButton is null)
            return;

        var picked = _rows.Count(r => r.Box.IsEnabled && r.Box.IsChecked == true);
        PreviewCount.Text = _summary.Length > 0
            ? $"{_summary} · 已选 {picked}"
            : "";
        ImportButton.Content = picked > 0 ? $"导入选中 ({picked})" : "导入选中";
    }

    // ---- 延迟测试 ----

    /// <summary>
    /// 对勾选的可用节点各跑一次端到端测试,结果写回各自那一行。
    ///
    /// 【为什么要限制并发】预览里可能是上百条;同时开 100 条隧道既容易把本机句柄打满,
    /// 也会把节点自己的出口拥死 —— 那样量出来的数字谁都不信。
    /// </summary>
    private async void OnMeasureLatency(object sender, RoutedEventArgs e)
    {
        var targets = _rows.Where(r => r.Box.IsEnabled && r.Box.IsChecked == true).ToList();
        if (targets.Count == 0)
        {
            Warn("先勾选至少一条可用节点再测。");
            return;
        }

        LatencyButton.IsEnabled = false;
        ImportButton.IsEnabled = false;
        Cursor = System.Windows.Input.Cursors.Wait;

        // 测延迟一律直连:和真实会话同口径。借系统代理量到的是两跳,
        // REALITY 这类协议还会被代理链改写目的地、误报「认证失败」。
        var gate = new SemaphoreSlim(4, 4);
        var done = new Counter();
        var reachable = new Counter();

        try
        {
            var jobs = targets.Select(async row =>
            {
                await gate.WaitAsync();
                try
                {
                    var result = row.Entry.Node is null
                        ? LatencyResult.Fail("这条不是隧道节点")
                        : await LatencyProbe.MeasureAsync(row.Entry.Node, CancellationToken.None);

                    if (result.Ok)
                    {
                        row.Detail.Text = $"{row.BaseDetail} · 延迟 {result.Milliseconds} ms";
                        reachable.Next();
                    }
                    else
                    {
                        row.Detail.Text = $"{row.BaseDetail} · 不可用:{result.Error}";
                        row.Detail.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                    }
                }
                finally
                {
                    gate.Release();
                    StatusText.Text = $"测延迟 {done.Next()}/{targets.Count}(通 {reachable.Value} 条)";
                }
            }).ToList();

            await Task.WhenAll(jobs);
            SetStatus($"测延迟结束:通 {reachable.Value} 条 / 共 {targets.Count} 条。", "TextFaintBrush");
        }
        finally
        {
            gate.Dispose();
            LatencyButton.IsEnabled = true;
            ImportButton.IsEnabled = true;
            Cursor = null;
        }
    }

    /// <summary>并发任务里改计数,只为了给状态行一个数。</summary>
    private sealed class Counter
    {
        private int _value;

        public int Value => Volatile.Read(ref _value);

        public int Next() => Interlocked.Increment(ref _value);
    }

    // ---- 导入 ----

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var picked = _rows
            .Where(r => r.Box.IsEnabled && r.Box.IsChecked == true)
            .Select(r => r.Entry)
            .ToList();

        var save = _editing || SaveSourceCheck.IsChecked == true;

        if (save)
        {
            if (_urlMode)
            {
                var url = UrlBox.Text.Trim();
                if (url.Length == 0)
                {
                    Warn("订阅地址不能为空。");
                    UrlBox.Focus();
                    return;
                }

                if (!int.TryParse(IntervalBox.Text.Trim(), out var minutes) || minutes is < 1 or > 43200)
                {
                    Warn("刷新间隔填 1~43200 分钟(最长 30 天)。");
                    IntervalBox.Focus();
                    return;
                }

                _source.Url = url;
                _source.IntervalMinutes = minutes;
            }

            _source.Name = NameBox.Text.Trim();
            if (_source.Name.Length == 0)
                _source.Name = _source.MaskedUrl;

            _source.AutoSync = _urlMode && AutoSyncCheck.IsChecked == true;
            _source.NextAttempt = _source.AutoSync ? DateTime.Now : null;

            SubscriptionStore.Instance.Upsert(_source);
            SavedSource = _source;
        }

        if (picked.Count == 0)
        {
            if (save)
            {
                // 只改订阅源设置、一个节点都不导:这是合法操作(比如只调间隔)。
                DialogResult = true;
                return;
            }

            Warn("先勾选至少一个节点。");
            return;
        }

        Result = save
            ? SubscriptionSync.ApplyPicked(_source, picked)
            : SubscriptionImporter.Apply(picked, "", "");

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    // ---- 状态显示 ----

    private void SetBusy(bool busy, string? status)
    {
        FetchButton.IsEnabled = !busy;
        ParseButton.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy;
        LatencyButton.IsEnabled = !busy;
        SelectAllBox.IsEnabled = !busy;
        Cursor = busy ? System.Windows.Input.Cursors.Wait : null;

        if (status is not null)
            SetStatus(status, "TextFaintBrush");
    }

    private void SetStatus(string text, string brush)
    {
        StatusText.Text = text;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brush);
    }

    private void Warn(string message) => SetStatus(message, "DangerBrush");

    /// <summary>弹出对话框;确认时返回 true,<paramref name="result"/> 是入库计数。</summary>
    public static bool TryAsk(Window? owner, SubscriptionSource? existing, out SubscriptionImportResult result)
    {
        var dialog = new SubscriptionDialog(existing) { Owner = owner };
        if (dialog.ShowDialog() == true)
        {
            result = dialog.Result;
            return true;
        }

        result = new SubscriptionImportResult(0, 0, 0);
        return false;
    }
}
