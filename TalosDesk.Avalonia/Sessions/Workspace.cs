using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using TalosDesk.Theming;

namespace TalosDesk.Sessions;

/// <summary>
/// 工作区:一棵树,叶子是标签组,内部是「块」。
/// 块要么是叶子(装着一个标签组),要么是内部节点(把空间按水平或垂直方向分成两块)。
/// 这样「2×2」「1×3」「左上下」都是同一套数据的不同写法。
/// 它不拥有会话 —— 这里只管「这些会话摆在哪」。
/// </summary>
public sealed class Workspace
{
    /// <summary>一个块。</summary>
    public sealed class Block
    {
        /// <summary>叶子块:里面是一个标签组。</summary>
        public TabGroup? Group { get; init; }

        /// <summary>内部节点:两个子块。</summary>
        public Block? First { get; init; }

        /// <summary>内部节点:第二个子块。</summary>
        public Block? Second { get; init; }

        /// <summary>内部节点:分裂方向。</summary>
        public GroupDirection Direction { get; init; } = GroupDirection.Horizontal;

        /// <summary>这是不是叶子块。</summary>
        public bool IsLeaf => Group is not null;

        /// <summary>这一块里所有的组(按从左到右 / 从上到下的顺序)。</summary>
        public IEnumerable<TabGroup> Groups
        {
            get
            {
                if (Group is not null)
                {
                    yield return Group;
                    yield break;
                }

                if (First is not null)
                    foreach (var g in First.Groups)
                        yield return g;

                if (Second is not null)
                    foreach (var g in Second.Groups)
                        yield return g;
            }
        }
    }

    private Block _root;
    private readonly List<GridSplitter> _splitters = new();

    /// <summary>树结构版本:分屏 / 拆屏时递增。结构没变就不重建布局。</summary>
    private int _layoutVersion;

    /// <summary>上一次铺布局的宿主和当时的版本号。</summary>
    private Grid? _laidHost;
    private int _laidVersion = -1;

    /// <summary>工作区的根块。</summary>
    public Block Root => _root;

    /// <summary>所有标签组(按布局顺序)。</summary>
    public IReadOnlyList<TabGroup> Groups => _root.Groups.ToList();

    /// <summary>所有标签组里的所有会话(按布局顺序)。</summary>
    public IReadOnlyList<SessionTab> AllTabs => Groups.SelectMany(g => g.Tabs).ToList();

    /// <summary>结构变了:加了组、删了组、切了方向。主窗口据此重建布局。</summary>
    public event Action? Changed;

    public Workspace()
    {
        var group = new TabGroup();
        group.Changed += () => Changed?.Invoke();
        _root = new Block { Group = group };
    }

    /// <summary>换主题后刷新组与分隔条的颜色。</summary>
    public void ApplyTheme()
    {
        foreach (var group in Groups)
            group.ApplyTheme();

        var line = ThemeLookup.Brush("LineBrush");
        foreach (var splitter in _splitters)
            splitter.Background = line;
    }

    /// <summary>找出装着某个会话的组。找不到返回 null。</summary>
    public TabGroup? GroupOf(SessionTab tab) =>
        Groups.FirstOrDefault(g => g.Contains(tab));

    /// <summary>把一个会话放进某个组(跨组搬动时先从旧组摘掉,不是复制)。</summary>
    public void MoveTo(SessionTab tab, TabGroup target)
    {
        var source = GroupOf(tab);
        if (ReferenceEquals(source, target))
        {
            target.Activate(tab);
            return;
        }

        source?.Remove(tab);
        target.Add(tab);
    }

    /// <summary>
    /// 把一个组劈成两块,新的那块放到原来那块的位置,新组是空的。
    /// 用来实现「分屏」:当前会话留在原组,新组空着等新的会话进来。
    /// </summary>
    public TabGroup Split(TabGroup target, GroupDirection direction)
    {
        var newGroup = new TabGroup { Direction = direction };
        newGroup.Changed += () => Changed?.Invoke();

        _root = SplitBlock(_root, target, newGroup, direction);
        _layoutVersion++;
        Changed?.Invoke();
        return newGroup;
    }

    /// <summary>把一个组整个移除(兄弟块顶上来)。</summary>
    public void Remove(TabGroup target)
    {
        _root = RemoveBlock(_root, target);
        _layoutVersion++;
        Changed?.Invoke();
    }

    /// <summary>
    /// 关闭一块分屏:这一组的标签全部并入邻组,然后拆掉这块屏。
    /// 只剩一组时返回 null:工作区至少留一块屏。
    /// </summary>
    public TabGroup? CloseGroup(TabGroup target)
    {
        var groups = Groups;
        var index = groups.ToList().IndexOf(target);
        if (index < 0 || groups.Count <= 1)
            return null;

        var receiver = index > 0 ? groups[index - 1] : groups[1];
        foreach (var tab in target.Tabs.ToList())
            MoveTo(tab, receiver);

        Remove(target);
        return receiver;
    }

    /// <summary>在工作区里找一个空的组,用来放新会话。没有就返回最后一个组。</summary>
    public TabGroup TargetForNewTab()
    {
        // 空的组优先:用户刚分了屏,新会话应该落到那块空屏里。
        var empty = Groups.FirstOrDefault(g => g.Tabs.Count == 0);
        if (empty is not null)
            return empty;

        return Groups.Count > 0 ? Groups[^1] : Groups.First();
    }

    // ---- 树的重建 ----

    /// <summary>把「在 target 的位置插一个新组」翻译成对树的重建。</summary>
    private static Block SplitBlock(Block block, TabGroup target, TabGroup created, GroupDirection direction)
    {
        if (block.IsLeaf)
        {
            if (ReferenceEquals(block.Group, target))
                return new Block { First = block, Second = new Block { Group = created }, Direction = direction };

            return block;
        }

        var first = SplitBlock(block.First!, target, created, direction);
        if (!ReferenceEquals(first, block.First))
            return new Block { First = first, Second = block.Second, Direction = block.Direction };

        var second = SplitBlock(block.Second!, target, created, direction);
        if (!ReferenceEquals(second, block.Second))
            return new Block { First = block.First, Second = second, Direction = block.Direction };

        return block;
    }

    /// <summary>把一个组从树里摘掉。摘掉之后空出来的位置由兄弟块顶上。</summary>
    private static Block RemoveBlock(Block block, TabGroup target)
    {
        if (block.IsLeaf)
            return ReferenceEquals(block.Group, target) ? new Block { Group = new TabGroup() } : block;

        if (ReferenceEquals(block.First!.Group, target))
            return block.Second!;

        if (ReferenceEquals(block.Second!.Group, target))
            return block.First!;

        var first = RemoveBlock(block.First!, target);
        if (!ReferenceEquals(first, block.First))
            return new Block { First = first, Second = block.Second, Direction = block.Direction };

        var second = RemoveBlock(block.Second!, target);
        if (!ReferenceEquals(second, block.Second))
            return new Block { First = block.First, Second = second, Direction = block.Direction };

        return block;
    }

    /// <summary>
    /// 把树铺成实际的 Grid。每个内部节点占一行(或一列),叶子块自己带标签条和内容区。
    /// 内部节点还要放一个 GridSplitter,用户能拖着改大小。
    /// </summary>
    public void LayoutInto(Grid host)
    {
        // 【树没变、宿主没变、上一轮布局还在:原地不动】
        // 每次 Children.Clear() 重建会把带焦点的窗格从可视树上摘下来,
        // Avalonia 会立刻清掉焦点 —— 远程窗格的键盘托管随之释放,
        // 按键就掉回本机了(激活窗格 → 刷标签条 → 重铺布局就是这条链)。
        if (ReferenceEquals(_laidHost, host) &&
            _laidVersion == _layoutVersion &&
            host.Children.Count > 0)
            return;

        host.Children.Clear();
        _splitters.Clear();
        LayoutBlock(_root, host, 0);
        _laidHost = host;
        _laidVersion = _layoutVersion;
    }

    private void LayoutBlock(Block block, Grid parent, int index)
    {
        if (block.IsLeaf)
        {
            // 一个 UI 元素同时只能有一个父节点:先把它从旧父节点摘下来,再挂到新位置。
            if (block.Group!.Root.Parent is Panel old)
                old.Children.Remove(block.Group.Root);

            Grid.SetColumn(block.Group.Root, 0);
            Grid.SetRow(block.Group.Root, 0);
            parent.Children.Add(block.Group.Root);
            return;
        }

        // 内部节点:先把两个子块各自塞进自己的 Grid,再由这一层的 Grid 排布。
        var container = new Grid();
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var firstHost = new Grid();
        var secondHost = new Grid();
        LayoutBlock(block.First!, firstHost, 0);
        LayoutBlock(block.Second!, secondHost, 0);

        var splitter = new GridSplitter
        {
            Background = ThemeLookup.Brush("LineBrush"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        };
        _splitters.Add(splitter);

        if (block.Direction == GroupDirection.Horizontal)
        {
            // 左右:分隔条在中间那一列,上下撑满。
            Grid.SetColumn(firstHost, 0);
            Grid.SetRow(firstHost, 0);
            Grid.SetColumn(splitter, 1);
            Grid.SetRow(splitter, 0);
            Grid.SetColumn(secondHost, 2);
            Grid.SetRow(secondHost, 0);
            splitter.ResizeDirection = GridResizeDirection.Columns;
        }
        else
        {
            // 上下:分隔条在中间那一行,左右撑满。
            Grid.SetColumn(firstHost, 0);
            Grid.SetRow(firstHost, 0);
            Grid.SetColumn(splitter, 0);
            Grid.SetRow(splitter, 1);
            Grid.SetColumn(secondHost, 0);
            Grid.SetRow(secondHost, 2);
            splitter.ResizeDirection = GridResizeDirection.Rows;
        }

        container.Children.Add(firstHost);
        container.Children.Add(splitter);
        container.Children.Add(secondHost);

        Grid.SetColumn(container, 0);
        Grid.SetRow(container, 0);
        parent.Children.Add(container);
    }
}
