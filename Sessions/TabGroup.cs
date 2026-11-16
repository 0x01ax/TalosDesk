using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TalosDesk.Sessions;

/// <summary>一个组往哪个方向分裂。</summary>
public enum GroupDirection
{
    /// <summary>左右排开(分裂成两块,左一块右一块)。</summary>
    Horizontal,

    /// <summary>上下排开(分裂成两块,上一块下一块)。</summary>
    Vertical,
}

/// <summary>
/// 一个「标签组」:一条自己的标签条 + 一块显示当前标签内容的区域。
///
/// 【它是什么】
/// Xshell / MobaXterm 那种多窗格的工作区:屏幕上并排着若干个格子,
/// 每个格子是一组会话(有自己的标签条)。同一组里的标签共享一块显示区,
/// 切标签就是换这一块里的画面。
///
/// 【为什么标签条在组里而不在窗口顶层】
/// 顶层只能有一条标签条的话,分屏之后用户分不清「哪个标签属于哪块屏幕」。
/// 每组一条,归属就自明了 —— 标签条画在哪块屏幕上,那个标签就属于那块。
///
/// 【它不拥有会话】
/// 组的生死归 <see cref="MainWindow"/>(它管整个工作区的结构)。
/// 这里只管「这一组里有哪些标签、当前显示哪一个」。
/// </summary>
public sealed class TabGroup
{
    private readonly List<SessionTab> _tabs = new();

    /// <summary>这一组往哪个方向分裂。左右分屏和上下分屏的区别就在这儿。</summary>
    public GroupDirection Direction { get; internal set; } = GroupDirection.Horizontal;

    /// <summary>这一组的标签条。外部往里填按钮。</summary>
    ///
    /// 【★ 必须是横的】
    /// StackPanel 默认是竖的 —— 不写这一行,标签就会一个一个往下叠,
    /// 溢出到 28px 的标签条外面去(看起来像一行行文字压在内容区上)。
    /// WPF 里这是最容易被忽略的一个默认值。
    public StackPanel StripHost { get; } = new() { Orientation = Orientation.Horizontal };

    /// <summary>这一组的显示区。当前标签的画面挂在这儿。</summary>
    public Grid ContentHost { get; } = new();

    /// <summary>这一组里有哪些标签。</summary>
    public IReadOnlyList<SessionTab> Tabs => _tabs;

    /// <summary>当前显示的是哪个标签。</summary>
    public SessionTab? Active { get; internal set; }

    /// <summary>组的根:上面是标签条,下面是显示区。</summary>
    public Grid Root { get; }

    /// <summary>组的结构变了(加了标签、切了标签、标签没了)。</summary>
    public event Action? Changed;

    public TabGroup()
    {
        Root = new Grid();
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(28) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var stripBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = new ScrollViewer
            {
                // 【标签多的时候要能横向滚】
                //
                // 标签装不下就得能滚,不然右边那些标签直接被裁掉,
                // 用户还以为没开那些会话。纵向一定关掉 —— 一条 28px 的
                // 标签条竖着滚是没法用的。
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = StripHost,
            },
        };

        // 【★ 标签条的底色和描边必须跟主题走】
        //
        // 之前这里用的是 ThemeLookup.Brush("BgElevBrush") —— 那是「一次性取值」:
        // 调用的那一刻把画刷取出来,之后就再也不跟着主题变。
        // 所以切到浅色主题之后,这条标签条还是深色的 BgElevBrush(#171A21) ——
        // 在浅色界面里就是一条突兀的黑杠。
        //
        // SetResourceReference 才是 DynamicResource 的语义:
        // 记住「我要 BgElevBrush 这个键」,主题一换、资源项一换,它自己就跟着变。
        //
        // 拿不到资源时(单元测试里没有 Application)就用透明色兜底 ——
        // 布局测试只关心树的结构,颜色不重要。
        stripBorder.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        stripBorder.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        // 【为什么要给个 AutomationId】
        // 这条带的底色是「跟不跟主题走」的唯一证据,而看图靠肉眼。
        // 有了 AutomationId,自动化脚本能直接定位到它 ——
        // 深浅主题各采一次颜色,两次不一样才算真的跟着走了。
        System.Windows.Automation.AutomationProperties.SetAutomationId(stripBorder, "TabStrip");

        Grid.SetRow(stripBorder, 0);
        Grid.SetRow(ContentHost, 1);
        Root.Children.Add(stripBorder);
        Root.Children.Add(ContentHost);
    }

    /// <summary>往这一组里加一个标签,并把它变成当前显示的。</summary>
    public void Add(SessionTab tab, bool activate = true)
    {
        if (_tabs.Contains(tab))
            return;

        _tabs.Add(tab);

        if (activate || Active is null)
            Active = tab;

        Changed?.Invoke();
    }

    /// <summary>从这一组里拿掉一个标签。拿完的是最后一个就整组作废。</summary>
    public void Remove(SessionTab tab)
    {
        if (!_tabs.Remove(tab))
            return;

        if (ReferenceEquals(Active, tab))
            Active = _tabs.Count > 0 ? _tabs[^1] : null;

        Changed?.Invoke();
    }

    /// <summary>切换当前显示的标签。</summary>
    public void Activate(SessionTab tab)
    {
        if (!_tabs.Contains(tab))
            return;

        Active = tab;
        Changed?.Invoke();
    }

    /// <summary>这一组里有没有这个标签。</summary>
    public bool Contains(SessionTab tab) => _tabs.Contains(tab);

    /// <summary>
    /// 清空这一组的所有标签(不关会话,只是从这一组里摘掉)。
    ///
    /// 用来处理「主窗口退出」这类一次性清场。
    /// </summary>
    public void Clear()
    {
        if (_tabs.Count == 0)
            return;

        _tabs.Clear();
        Active = null;
        Changed?.Invoke();
    }

    /// <summary>
    /// 把当前显示的画面换成这个标签的。
    ///
    /// 【为什么内容要从 ContentHost 里摘下来】
    /// 一个 UI 元素同时只能有一个父节点。标签的画面 (SessionTab.Root)
    /// 从一块屏挪到另一块屏时,旧的那处必须先放手,不然会抛
    /// 「指定的元素已经是另一个元素的逻辑子级」。
    /// </summary>
    public void ShowContent(Predicate<SessionTab>? isVisible = null)
    {
        ContentHost.Children.Clear();

        if (Active is not { } tab)
            return;

        // 分离出去的会话画面归独立窗口 —— 主窗口这边哪怕它还是「当前」,
        // 也不能挂回来:一个元素两个父节点,挂回来等于把独立窗口的画面偷走。
        if (isVisible is not null && !isVisible(tab))
            return;

        // 先从旧父节点摘下来 —— 跨组拖拽标签时,它还挂在原来那组的显示区里。
        if (tab.Root.Parent is Panel old)
            old.Children.Remove(tab.Root);

        ContentHost.Children.Add(tab.Root);
    }
}
