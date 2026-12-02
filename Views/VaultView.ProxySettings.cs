using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;
using Path = System.Windows.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// 代理设置页。一条连路就是「设备 → 这一项设置 → 目标」,而跳板机那一项自己又可以挂代理,
/// 所以卡片只写清这一项是什么、有没有设备在用;完整的链在设备详情里看。
///
/// 【2026-12 改名】原「代理档」按用户口径统一改成「代理设置」:存储文件、ProxyRecord /
/// ProxyStore 类名不动(零迁移),只改界面文案与内部分区/方法命名。
/// </summary>
public partial class VaultView
{
    /// <summary>
    /// 最近一次延迟测试的结果。只活在内存里 —— 它说的是「刚才那一刻这条路还通」,
    /// 不是这条代理设置的属性;落盘反而会让下次开窗看到一个早已过期的数字。
    /// </summary>
    private readonly Dictionary<string, LatencyResult> _latency = new(StringComparer.Ordinal);

    /// <summary>正在测的条目,防止连点两下开两条隧道。</summary>
    private readonly HashSet<string> _testing = new(StringComparer.Ordinal);

    /// <summary>展开着的订阅源。默认收起:一个机场几十上百条,平铺出来就是一面墙。</summary>
    private readonly HashSet<string> _expandedSources = new(StringComparer.Ordinal);

    /// <summary>
    /// 每个订阅源自己的排法。空串那一格给不属于任何订阅源的记录 ——
    /// 一个源几十上百条,各看各的顺序才顺手,不该被别的源带着换。
    /// 只活在内存里:下次开窗回到订阅里的原始次序。
    /// </summary>
    private readonly Dictionary<string, ProxySort> _sourceSort = new(StringComparer.Ordinal);

    /// <summary>每一格的排序方向。true = 升序:位置是订阅原次序、名称 A→Z、延迟快→慢、可用性可用在前。
    /// 单拿一个字典存而不是塞进枚举:依据和方向是两件事,换依据时方向该保留。</summary>
    private readonly Dictionary<string, bool> _sourceSortAsc = new(StringComparer.Ordinal);

    private ProxySort SortFor(string scope) =>
        _sourceSort.TryGetValue(scope, out var sort) ? sort : ProxySort.Position;

    private bool IsAscending(string scope) =>
        !_sourceSortAsc.TryGetValue(scope, out var ascending) || ascending;

    /// <summary>节点列表的排法。</summary>
    private enum ProxySort
    {
        /// <summary>订阅里给出的次序(落库顺序)。</summary>
        Position,
        Name,
        Latency,
        Availability,
    }

    private static readonly (ProxySort Mode, string Label)[] ProxySortOptions =
    {
        (ProxySort.Position, "节点位置"),
        (ProxySort.Name, "名称"),
        (ProxySort.Latency, "延迟"),
        (ProxySort.Availability, "可用性"),
    };

    private static string ProxySortLabel(ProxySort sort) =>
        ProxySortOptions.First(option => option.Mode == sort).Label;

    private void RenderProxySettingsPage()
    {
        var proxies = ProxyStore.Instance.Proxies;

        // 【★ 订阅节点挂在来源下面】一个机场动辄几十上百条,平铺出来就是一面墙,
        // 也分不清哪条是哪家给的。按 Node.SourceId 归组,收在订阅卡片下面,点开才列。
        var grouped = new Dictionary<string, List<ProxyRecord>>(StringComparer.Ordinal);
        foreach (var source in SubscriptionStore.Instance.Sources)
            grouped[source.Id] = new List<ProxyRecord>();

        var groupedIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var proxy in proxies)
        {
            var sourceId = proxy.Kind == ProxyKind.Tunnel ? proxy.Node?.SourceId ?? "" : "";
            if (sourceId.Length == 0 || !grouped.TryGetValue(sourceId, out var bucket))
                continue; // 订阅源已经删了:留在下面平铺,不跟着一起消失
            bucket.Add(proxy);
            groupedIds.Add(proxy.Id);
        }

        // 先把这一轮要自动测的定下来:卡片带着「测延迟…」画出来,再去跑。
        var autoTests = PrepareAutoTests(proxies);

        RenderSubscriptionSection(grouped);
        if (proxies.Count == 0)
        {
            RenderPlaceholder("还没有代理设置",
                "直连不通的时候给一条连路:从订阅导入,或自己建一条 —— 经另一台 SSH 设备跳(跳板机)、" +
                "经 SOCKS5 / HTTP CONNECT 代理,或直接用一个订阅节点(Shadowsocks / SS2022 / Trojan / VLESS / VMess / Hysteria2)。" +
                "建好之后在主机上选它,那台设备的会话、SFTP、端口转发和采集都会走这条连路。");
            return;
        }

        RenderUngrouped(proxies.Where(p => !groupedIds.Contains(p.Id)).ToList(), grouped.Count > 0);

        if (autoTests.Count > 0)
            _ = MeasureAllAsync(autoTests);
    }

    // ---- 订阅源 ----

    /// <summary>没订阅过就不占版面:这一区只对用过订阅的人有意义。</summary>
    private void RenderSubscriptionSection(IReadOnlyDictionary<string, List<ProxyRecord>> grouped)
    {
        var sources = SubscriptionStore.Instance.Sources;
        if (sources.Count == 0)
            return;

        AddSectionHead("订阅源", 0);

        foreach (var source in sources)
            PageHost.Children.Add(BuildSubscriptionCard(source, grouped[source.Id]));
    }

    /// <summary>不属于任何订阅源的记录:手建的、粘贴导入的、订阅源已删的。</summary>
    private void RenderUngrouped(List<ProxyRecord> proxies, bool haveSources)
    {
        if (proxies.Count == 0)
            return;

        // 有订阅区时给个小标题,免得看着像挂在最后一个订阅下面;
        // 排法也跟着这一组走,不去抢上面的订阅卡。
        if (haveSources)
            AddSectionHead("未归入订阅", 12, BuildSortButton(""));

        foreach (var proxy in SortProxies(proxies, SortFor(""), IsAscending("")))
            PageHost.Children.Add(BuildProxyCard(proxy));
    }

    private void AddSectionHead(string text, double topMargin, FrameworkElement? trailing = null)
    {
        var head = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        if (trailing is null)
        {
            head.Margin = new Thickness(0, topMargin, 0, 8);
            PageHost.Children.Add(head);
            return;
        }

        // 标题 + 这一组的排法:按钮挂在组标题那一行的右端。
        var row = new Grid { Margin = new Thickness(0, topMargin, 0, 8) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(head, 0);
        Grid.SetColumn(trailing, 1);
        row.Children.Add(head);
        row.Children.Add(trailing);
        PageHost.Children.Add(row);
    }

    private FrameworkElement BuildSubscriptionCard(SubscriptionSource source, List<ProxyRecord> nodes)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(16, 13, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1),
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var expanded = _expandedSources.Contains(source.Id);

        // 整条标题行都可点:尖角只占 11px,光靠它收起不轻快。
        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
        };
        titleRow.MouseLeftButtonUp += (_, _) => ToggleSource(source.Id);
        titleRow.Children.Add(BuildChevron(expanded));

        var title = new TextBlock
        {
            Text = source.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(source.AutoSync ? source.IntervalText : "手动刷新"));
        if (nodes.Count > 0)
            titleRow.Children.Add(BuildCountChip($"{nodes.Count} 个节点"));
        left.Children.Add(titleRow);

        var url = new TextBlock
        {
            Text = source.MaskedUrl,
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = "订阅地址只在本机使用",
        };
        url.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        url.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        left.Children.Add(url);

        left.Children.Add(BuildSubscriptionStateLine(source));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(BuildSortButton(source.Id));
        actions.Children.Add(BuildGhostButton("刷新", () => RefreshSubscription(source)));
        actions.Children.Add(BuildGhostButton("编辑", () => EditSubscription(source)));
        actions.Children.Add(BuildGhostButton("删除", () => DeleteSubscription(source)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;

        if (nodes.Count == 0 || !expanded)
            return card;

        var stack = new StackPanel();
        stack.Children.Add(card);

        // 缩进一层:节点属于上面那个订阅,不是又一条平级的入口。
        var list = new StackPanel { Margin = new Thickness(16, 0, 0, 0) };
        foreach (var proxy in SortProxies(nodes, SortFor(source.Id), IsAscending(source.Id)))
            list.Children.Add(BuildProxyCard(proxy));
        stack.Children.Add(list);
        return stack;
    }

    private void ToggleSource(string sourceId)
    {
        if (!_expandedSources.Add(sourceId))
            _expandedSources.Remove(sourceId);
        RefreshProxySettings();
    }

    /// <summary>收起/展开的尖角:朝右是收起,朝下是展开。</summary>
    private static FrameworkElement BuildChevron(bool expanded)
    {
        var glyph = new Path
        {
            Style = (Style)Application.Current.FindResource("GlyphFit"),
            Width = 11,
            Height = 11,
            Margin = new Thickness(0, 0, 7, 0),
            Data = Geometry.Parse(expanded ? "M4,6.5 L8,10.5 L12,6.5" : "M6.5,4 L10.5,8 L6.5,12"),
        };
        glyph.SetResourceReference(Shape.StrokeProperty, "TextDimBrush");
        return glyph;
    }

    private static Border BuildCountChip(string text)
    {
        var chip = new Border
        {
            Style = (Style)Application.Current.FindResource("ChipBorder"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var label = new TextBlock
        {
            Text = text,
            Style = (Style)Application.Current.FindResource("ChipText"),
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        chip.Child = label;
        return chip;
    }

    /// <summary>订阅卡片上最想知道的是「上次同步成了没有、失败到第几次」。</summary>
    private static FrameworkElement BuildSubscriptionStateLine(SubscriptionSource source)
    {
        var (text, brush) = source.LastError.Length > 0
            ? ($"上次刷新失败({source.FailureCount} 次):{source.LastError}", "DangerBrush")
            : source.LastSync is { } last
                ? ($"{Humanize(last)}同步:{source.LastSummary}", "TextFaintBrush")
                : ("还没同步过 —— 点「刷新」拉一次", "TextFaintBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse { Style = (Style)Application.Current.FindResource("StatusDot") };
        dot.SetResourceReference(Shape.FillProperty, brush == "DangerBrush" ? "DangerBrush" : "OkBrush");

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);

        row.Children.Add(dot);
        row.Children.Add(label);
        return row;
    }

    private void AddSubscription()
    {
        var owner = Window.GetWindow(this);
        if (!SubscriptionDialog.TryAsk(owner, null, out var result))
            return;

        RefreshProxySettings();

        if (result.Touched == 0)
            return;

        var message = $"新增 {result.Added} 条代理设置";
        if (result.Updated > 0)
            message += $",更新 {result.Updated} 条";
        MessageBox.Show(owner, message + "。", "订阅导入", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void EditSubscription(SubscriptionSource source)
    {
        var owner = Window.GetWindow(this);
        if (SubscriptionDialog.TryAsk(owner, source, out _))
            RefreshProxySettings();
    }

    private void DeleteSubscription(SubscriptionSource source)
    {
        var owner = Window.GetWindow(this);
        var imported = ProxyStore.Instance.Proxies.Count(p => p.Node?.SourceId == source.Id);

        var message = $"删除订阅源「{source.DisplayName}」?";
        message += imported > 0
            ? $"\n\n已经导入的 {imported} 条代理设置会留在清单里,只是不再跟着订阅刷新。\n要去掉它们,请在下面逐条删除。"
            : "\n\n不会再定时拉取这个地址。";

        var answer = owner is null
            ? MessageBox.Show(message, "删除订阅源", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "删除订阅源", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        SubscriptionStore.Instance.Remove(source);
        RefreshProxySettings();
    }

    /// <summary>手动刷一次。结果由 <see cref="SubscriptionSync.Changed"/> 回来重画,不在这里阻塞等。</summary>
    private async void RefreshSubscription(SubscriptionSource source)
    {
        var owner = Window.GetWindow(this);
        Cursor = Cursors.Wait;
        try
        {
            var result = await SubscriptionSync.RefreshAsync(source, CancellationToken.None);
            if (source.LastError.Length > 0)
            {
                MessageBox.Show(owner, $"刷新失败:{source.LastError}", "订阅刷新",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (result.Touched == 0 && result.Skipped == 0)
            {
                MessageBox.Show(owner, $"订阅没有变化。\n{source.LastSummary}", "订阅刷新",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            Cursor = null;
            RefreshProxySettings();
        }
    }

    // ---- 排序 ----

    /// <summary>
    /// 按这一组自己的排法排一批记录。非隧道记录没有延迟可测,统一落到「没测过」那一段 ——
    /// 排延迟时它们不会插到已经测通的节点前面。
    /// </summary>
    private List<ProxyRecord> SortProxies(IEnumerable<ProxyRecord> proxies, ProxySort sort, bool ascending)
    {
        var list = proxies.ToList();

        // 节点位置 = 落库次序(导入时就按订阅里的顺序追加的)。
        // 下标先算好:放进比较器里就是 O(n) 一次的比较。
        var position = new Dictionary<string, int>(StringComparer.Ordinal);
        var all = ProxyStore.Instance.Proxies;
        for (var i = 0; i < all.Count; i++)
            position[all[i].Id] = i;

        // 方向只作用于「同一档里怎么比」:延迟的没测过 / 失败始终垫底,
        // 倒过来排也不会把一串超时顶到最前面。
        Comparison<ProxyRecord> compare = sort switch
        {
            ProxySort.Name => (left, right) => Dir(CompareByName(left, right)),
            ProxySort.Latency => (left, right) =>
            {
                var (rankLeft, msLeft) = LatencyRank(left);
                var (rankRight, msRight) = LatencyRank(right);
                var byRank = rankLeft.CompareTo(rankRight);
                if (byRank != 0)
                    return byRank;

                var byMilliseconds = Dir(msLeft.CompareTo(msRight));
                return byMilliseconds != 0 ? byMilliseconds : CompareByName(left, right);
            },
            ProxySort.Availability => (left, right) =>
            {
                var byRank = Dir(AvailabilityRank(left).CompareTo(AvailabilityRank(right)));
                return byRank != 0 ? byRank : CompareByName(left, right);
            },
            _ => (left, right) => Dir(At(position, left).CompareTo(At(position, right))),
        };

        list.Sort(compare);
        return list;

        int Dir(int result) => ascending ? result : -result;

        static int At(Dictionary<string, int> map, ProxyRecord proxy) =>
            map.TryGetValue(proxy.Id, out var index) ? index : int.MaxValue;
    }

    /// <summary>换一种排法。选「延迟」时先把这一组的结果作废 —— 拿旧数字排出来的顺序没有意义;
    /// 重画时 <see cref="PrepareAutoTests"/> 会现量一轮,收齐再按新数排。</summary>
    private void SetSort(string scope, ProxySort sort)
    {
        _sourceSort[scope] = sort;

        if (sort == ProxySort.Latency)
        {
            foreach (var proxy in ScopeProxies(scope))
                _latency.Remove(proxy.Id);
        }

        RefreshProxySettings();
    }

    /// <summary>换方向。数据不变,只重排,不重测。</summary>
    private void SetSortAscending(string scope, bool ascending)
    {
        _sourceSortAsc[scope] = ascending;
        RefreshProxySettings();
    }

    /// <summary>一格排序管着哪些记录:空串 = 不属于任何订阅源的那些。</summary>
    private static IEnumerable<ProxyRecord> ScopeProxies(string scope)
    {
        var sourceIds = SubscriptionStore.Instance.Sources
            .Select(source => source.Id)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var proxy in ProxyStore.Instance.Proxies)
        {
            if (proxy.Kind != ProxyKind.Tunnel)
                continue;

            var own = proxy.Node?.SourceId ?? "";
            if (scope.Length == 0 ? !sourceIds.Contains(own) : own == scope)
                yield return proxy;
        }
    }

    private static int CompareByName(ProxyRecord left, ProxyRecord right) =>
        string.Compare(left.DisplayName, right.DisplayName, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>延迟的档位:测通的在最前,没测的其次,测失败的垫底。降序只倒毫秒,不倒这三档。</summary>
    private (int Rank, int Milliseconds) LatencyRank(ProxyRecord proxy)
    {
        if (_latency.TryGetValue(proxy.Id, out var result))
            return result.Ok ? (0, result.Milliseconds) : (2, int.MaxValue);
        return (1, int.MaxValue);
    }

    /// <summary>可用性的档位:测通的 0、没测或不分高下的 1、测失败的 2、参数不全的 3。</summary>
    private int AvailabilityRank(ProxyRecord proxy)
    {
        if (proxy.Kind != ProxyKind.Tunnel || proxy.Node is null)
            return 1; // 跳板机 / SOCKS5 / HTTP 不在这一维上分高下

        if (TunnelRules.Unusable(proxy.Node) is not null)
            return 3;

        return _latency.TryGetValue(proxy.Id, out var result)
            ? result.Ok ? 0 : 2
            : 1;
    }

    // ---- 首次拉取后自动测一轮 ----

    /// <summary>
    /// 没量过的节点自动跑一轮延迟测试:这一页要按延迟 / 可用性排,没有数就排不了。
    /// 按节点判而不是按订阅判 —— 首次拉进来的、之后同步新增的、刚选了「延迟」重排的,
    /// 都靠这一条现量;量过(成功或超时都算)的不再重复跑,要重新量点「测延迟」或再选一次延迟排序。
    /// 返回这一轮要测的节点;调用方画完页面再开跑。
    /// </summary>
    private List<ProxyRecord> PrepareAutoTests(IEnumerable<ProxyRecord> proxies)
    {
        var targets = new List<ProxyRecord>();

        foreach (var proxy in proxies)
        {
            // Add 兼当去重:上一轮还没跑完的节点不会在这里再排一次。
            if (proxy.Kind == ProxyKind.Tunnel && proxy.Node is not null &&
                !_latency.ContainsKey(proxy.Id) && _testing.Add(proxy.Id))
            {
                targets.Add(proxy);
            }
        }

        return targets;
    }

    /// <summary>
    /// 一批节点一起测。并发 4:同时开上百条隧道会打满本机句柄,节点自己的出口也会被拥死,
    /// 那样量出来的数字谁都不信。结果收齐才重画一次 —— 一条一画在上百条时是纯卡顿。
    /// 中途重画(展开 / 换排序)不会把这一批打断:节点一直在 _testing 里,
    /// 渲染时只会画成「测延迟…」。
    /// </summary>
    private async Task MeasureAllAsync(List<ProxyRecord> targets)
    {
        using var gate = new SemaphoreSlim(4, 4);
        var jobs = targets.Select(async proxy =>
        {
            await gate.WaitAsync();
            try
            {
                if (proxy.Node is not null)
                    _latency[proxy.Id] = await LatencyProbe.MeasureAsync(proxy.Node, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // 单条测崩了不该让整批停摆。
                AppLog.Write($"自动测延迟失败({proxy.DisplayName}): {ex.Message}");
            }
            finally
            {
                _testing.Remove(proxy.Id);
                gate.Release();
            }
        });

        await Task.WhenAll(jobs);
        RefreshProxySettings();
    }

    private Border BuildProxyCard(ProxyRecord proxy)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(16, 13, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1),
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var title = new TextBlock
        {
            Text = proxy.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(proxy.KindName));
        left.Children.Add(titleRow);

        var endpoint = new TextBlock
        {
            Text = proxy.Endpoint,
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = proxy.Endpoint,
        };
        endpoint.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        endpoint.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        left.Children.Add(endpoint);

        left.Children.Add(BuildProxyStateLine(proxy));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (proxy.Kind == ProxyKind.Tunnel && proxy.Node is not null)
        {
            var testing = _testing.Contains(proxy.Id);
            var button = BuildGhostButton(testing ? "测延迟…" : "测延迟", () => MeasureLatency(proxy));
            button.IsEnabled = !testing;
            actions.Children.Add(button);
        }

        actions.Children.Add(BuildGhostButton("编辑", () => EditProxy(proxy)));
        actions.Children.Add(BuildGhostButton("删除", () => DeleteProxy(proxy)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    /// <summary>一张卡片上最该看见的是「这条路现在还能不能走」。</summary>
    private FrameworkElement BuildProxyStateLine(ProxyRecord proxy)
    {
        var users = DeviceStore.Instance.Devices.Count(d => d.ProxyId == proxy.Id);
        var broken = proxy.Kind == ProxyKind.Jump && !string.IsNullOrWhiteSpace(proxy.DeviceId) &&
                     DeviceStore.Instance.Devices.All(d => d.Id != proxy.DeviceId);

        var (text, brush) = broken
            ? ("跳板设备已经被删掉了 —— 用到这条代理设置的设备连不上,请重新选一台", "DangerBrush")
            : proxy.Kind == ProxyKind.Jump && string.IsNullOrWhiteSpace(proxy.DeviceId)
                ? ("还没选跳板设备 —— 保存之前用不了", "DangerBrush")
                : (users == 0 ? "没有设备在用" : $"被 {users} 台设备使用", "TextFaintBrush");

        // 延迟结果是这一行里最该看的新信息,接在后面;失败时整行转成警示色。
        if (_testing.Contains(proxy.Id))
            text += " · 测延迟…";
        else if (_latency.TryGetValue(proxy.Id, out var measured))
        {
            text += measured.Ok
                ? $" · 延迟 {measured.Milliseconds} ms"
                : $" · 测延迟失败:{measured.Error}";
            if (!measured.Ok)
                brush = "DangerBrush";
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse { Style = (Style)Application.Current.FindResource("StatusDot") };
        dot.SetResourceReference(Shape.FillProperty, brush == "DangerBrush" ? "DangerBrush" : "OkBrush");

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);

        row.Children.Add(dot);
        row.Children.Add(label);
        return row;
    }

    private void AddProxy()
    {
        if (ProxyDialog.TryAsk(Window.GetWindow(this), null, out _))
            RefreshProxySettings();
    }

    /// <summary>
    /// 测一条隧道节点现在有多快。一律直连,和真实会话同口径:
    /// 借系统代理量到的是两跳,代理链还可能按 SNI 改写目的地,把 REALITY 误判成认证失败。
    /// </summary>
    private async void MeasureLatency(ProxyRecord proxy)
    {
        if (proxy.Kind != ProxyKind.Tunnel || proxy.Node is null || !_testing.Add(proxy.Id))
            return;

        RefreshProxySettings();

        try
        {
            _latency[proxy.Id] = await LatencyProbe.MeasureAsync(
                proxy.Node, CancellationToken.None);
        }
        finally
        {
            _testing.Remove(proxy.Id);
            RefreshProxySettings();
        }
    }

    private void EditProxy(ProxyRecord proxy)
    {
        if (ProxyDialog.TryAsk(Window.GetWindow(this), proxy, out _))
            RefreshProxySettings();
    }

    private void DeleteProxy(ProxyRecord proxy)
    {
        var users = DeviceStore.Instance.Devices.Count(d => d.ProxyId == proxy.Id);
        var message = $"删除代理设置「{proxy.DisplayName}」?";
        if (users > 0)
            message += $"\n\n有 {users} 台设备正在用它,删掉之后这些设备会改回直连。";

        var owner = Window.GetWindow(this);
        var answer = owner is null
            ? MessageBox.Show(message, "删除代理设置", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "删除代理设置", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        ProxyStore.Instance.RemoveAndDetach(proxy);
        RefreshProxySettings();
    }

    private void RefreshProxySettings()
    {
        BuildToolbar();
        PageHost.Children.Clear();
        RenderProxySettingsPage();
    }
}
