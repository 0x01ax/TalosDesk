using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TalosDesk.Sessions;

/// <summary>
/// 工作区:一棵树,叶子是标签组,内部是「块」。
///
/// 【模型】
/// 一个 <see cref="Block"/> 要么是叶子(装着一个 <see cref="TabGroup"/>),
/// 要么是内部节点(把空间按水平或垂直方向分成两块)。
/// 这样「2×2」「1×3」「左上下」这些布局都是同一套数据的不同写法 ——
/// 不需要为每种形状写一套代码。
///
/// 【为什么是树而不是平铺的列表】
/// Xshell 那种多窗格里,分屏可以嵌套:先左右分,再在左边那块上下分。
/// 平铺的列表表达不了「左边那块自己又分成两块」,树能。
///
/// 【它不拥有会话】
/// 会话的生死在 MainWindow。这里只管「这些会话摆在哪」。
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

    /// <summary>找出装着某个会话的组。找不到返回 null。</summary>
    public TabGroup? GroupOf(SessionTab tab) =>
        Groups.FirstOrDefault(g => g.Contains(tab));

    /// <summary>
    /// 把一个会话放进某个组。
    ///
    /// 【为什么还要指定目标组】
    /// 跨组拖拽标签时,会话要从旧组搬到新组。
    /// 只往当前组加的话,拖拽就成了复制 —— 一个会话同时出现在两个地方,
    /// 关哪边都像是关了一半。
    /// </summary>
    public void MoveTo(SessionTab tab, TabGroup target)
    {
        var source = GroupOf(tab);
        if (ReferenceEquals(source, target))
        {
            target.Activate(tab);
            return;
        }

        // 先从旧组摘掉:摘的时候它会触发 Changed,那时它还在新组里也没关系,
        // 反正下一步就要重建布局。
        source?.Remove(tab);
        target.Add(tab);
    }

    /// <summary>
    /// 把一个组劈成两块,新的那块放到原来那块的位置,新组是空的。
    ///
    /// 用来实现「分屏」:当前会话留在原组,新组空着等新的会话进来。
    /// </summary>
    public TabGroup Split(TabGroup target, GroupDirection direction)
    {
        var newGroup = new TabGroup { Direction = direction };
        newGroup.Changed += () => Changed?.Invoke();

        _root = SplitBlock(_root, target, newGroup, direction);
        Changed?.Invoke();
        return newGroup;
    }

    /// <summary>
    /// 把一个组整个移除。
    ///
    /// 移除之后它的兄弟块要顶上来 —— 一个组都没了的工作区没意义。
    /// </summary>
    public void Remove(TabGroup target)
    {
        _root = RemoveBlock(_root, target);
        Changed?.Invoke();
    }

    /// <summary>
    /// 关闭一块分屏:这一组的标签全部并入邻组,然后拆掉这块屏。
    ///
    /// 【为什么是并入而不是关掉】
    /// 分屏里往往还开着活会话,「关闭分屏」该收的是屏幕布局,不是会话 ——
    /// 直接 Dispose 会把用户正在跑的命令一起杀掉。邻组取布局顺序上的前一个,
    /// 第一块被关时就落到后一个,保证标签总有去处。
    ///
    /// 只剩一组时返回 null:工作区至少留一块屏,没分屏可关。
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

    /// <summary>在工作区里找一个空的组,用来放新会话。没有就返回当前唯一那个组。</summary>
    public TabGroup TargetForNewTab()
    {
        // 空的组优先:用户刚分了屏,新会话应该落到那块空屏里。
        var empty = Groups.FirstOrDefault(g => g.Tabs.Count == 0);
        if (empty is not null)
            return empty;

        return Groups.Count > 0 ? Groups[^1] : Groups.First();
    }

    // ---- 树的重建 ----

    /// <summary>
    /// 把「在 target 的位置插一个新组」这件事翻译成对树的重建。
    ///
    /// 做法:找到装着 target 的那块空间,把那块空间换成「两块」——
    /// 第一块是原来的 target,第二块是新组。
    /// 块的方向变了就说明这一层是垂直的。
    /// </summary>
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
    /// 把树铺成实际的 Grid。
    ///
    /// 每个内部节点占一行(或一列),叶子块自己带标签条和内容区。
    /// 内部节点还要放一个 GridSplitter —— 用户能拖着改大小,不然只能按固定比例分。
    /// </summary>
    public void LayoutInto(Grid host)
    {
        host.Children.Clear();
        LayoutBlock(_root, host, 0);
    }

    private void LayoutBlock(Block block, Grid parent, int index)
    {
        if (block.IsLeaf)
        {
            // 【先把这一块从旧父节点摘下来】
            //
            // 一个 UI 元素同时只能有一个父节点。重新铺布局时,组的根容器
            // 还挂在上一轮的容器里 —— 直接 Add 会抛
            // 「指定的元素已经是另一个元素的逻辑子级」。
            //
            // 上一轮的容器虽然已经从屏幕上摘掉了,但它对叶子的引用还在,
            // 所以这里必须显式 Remove,不能指望 Clear() 连带清理。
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

        // 容器是这一轮新建的,不用摘 —— 它本来就只有一个父节点(还没挂上去)。

        var splitter = new GridSplitter
        {
            Background = ThemeLookup.Brush("LineBrush") ?? Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        };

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
