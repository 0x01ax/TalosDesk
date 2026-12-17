using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TalosDesk.Agent;

/// <summary>
/// 脱离主窗口后的助手窗口(对齐 <see cref="Sessions.DetachedSessionWindow"/> 的手法)。
///
/// 【关键:对话本身不重建】
/// 脱离只是把主窗口右列里同一个 AgentPanel 挪进这个窗口,
/// 历史、流式连接、排队与审批状态都还在那一份实例里。
///
/// 关窗(×) = 收起助手,不销毁对话;收回主窗口点标题栏的收回图标。
/// </summary>
public partial class AgentWindow : Window
{
    /// <summary>用户点了标题栏的收回图标:不收起助手,把面板搬回主窗口右列。</summary>
    public event Action? ReattachRequested;

    /// <summary>XAML 编译器要求的无参构造;面板由 <see cref="Attach"/> 挂进来。</summary>
    public AgentWindow()
    {
        InitializeComponent();
        // 宽度沿用用户在右列拖出来的偏好。
        Width = AppPreferences.Instance.AgentPanelWidth;
    }

    /// <summary>把面板挂进窗口。面板同时只能有一个父节点,挂之前先从原宿主摘掉。</summary>
    public void Attach(Control content)
    {
        if (content.Parent is Panel old)
            old.Children.Remove(content);
        PanelHost.Children.Add(content);
    }

    /// <summary>把面板从窗口摘走(收回主窗口 / 关窗收起时用)。</summary>
    public void DetachContent()
    {
        foreach (var child in PanelHost.Children.ToList())
            PanelHost.Children.Remove(child);
    }

    private void OnReattach(object? sender, RoutedEventArgs e) => ReattachRequested?.Invoke();
}
