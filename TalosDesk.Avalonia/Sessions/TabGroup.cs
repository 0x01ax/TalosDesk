using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using TalosDesk.Theming;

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
/// 每组一条标签条,分屏后归属自明。会话的生死归主窗口管,这里只管显示哪一个。
/// </summary>
public sealed class TabGroup
{
    private readonly List<SessionTab> _tabs = new();
    private readonly Border _stripBorder;

    /// <summary>这一组往哪个方向分裂。左右分屏和上下分屏的区别就在这儿。</summary>
    public GroupDirection Direction { get; internal set; } = GroupDirection.Horizontal;

    /// <summary>这一组的标签条。外部往里填按钮。</summary>
    public StackPanel StripHost { get; } = new()
    {
        Orientation = Avalonia.Layout.Orientation.Horizontal,
        VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
        Margin = new Thickness(7, 0, 7, 0),
    };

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
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(29) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _stripBorder = new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1),
            Background = ThemeLookup.Brush("TabStripBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Child = new ScrollViewer
            {
                // 标签多的时候要能横向滚;纵向一定关掉 —— 一条 29px 的标签条竖着滚没法用。
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = StripHost,
            },
        };

        Grid.SetRow(_stripBorder, 0);
        Grid.SetRow(ContentHost, 1);
        Root.Children.Add(_stripBorder);
        Root.Children.Add(ContentHost);
    }

    /// <summary>换主题后刷新标签条底色与描边。</summary>
    public void ApplyTheme()
    {
        _stripBorder.Background = ThemeLookup.Brush("TabStripBrush");
        _stripBorder.BorderBrush = ThemeLookup.Brush("LineBrush");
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

    /// <summary>清空这一组的所有标签(不关会话,只是从这一组里摘掉)。</summary>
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
    /// 一个 UI 元素同时只能有一个父节点:跨组挪动时先从旧父节点摘下来。
    ///
    /// 【已经是同一个画面时原地不动】不能无脑 Clear 再挂回去:
    /// 把含焦点的窗格从可视树上摘下来,Avalonia 会立刻清掉焦点,
    /// 远程窗格的键盘托管跟着释放 —— 表现就是点进远程画面后按键掉回本机。
    /// </summary>
    public void ShowContent(Predicate<SessionTab>? isVisible = null)
    {
        if (Active is not { } tab || (isVisible is not null && !isVisible(tab)))
        {
            ContentHost.Children.Clear();
            return;
        }

        if (ContentHost.Children.Count == 1 && ReferenceEquals(ContentHost.Children[0], tab.Root))
            return;

        ContentHost.Children.Clear();

        // 先从旧父节点摘下来 —— 跨组拖拽标签时,它还挂在原来那组的显示区里。
        if (tab.Root.Parent is Panel old)
            old.Children.Remove(tab.Root);

        ContentHost.Children.Add(tab.Root);
    }
}
