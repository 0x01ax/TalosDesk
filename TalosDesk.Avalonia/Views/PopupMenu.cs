using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace TalosDesk.Views;

/// <summary>
/// 页面 / 对话框内自绘的弹出菜单(对齐 WPF 壳 ContextMenu + MenuDark 观感)。
/// 菜单挂在调用方给的宿主 Panel 里,点外面自动收,选中一项先收再执行。
/// </summary>
internal static class PopupMenu
{
    public static Popup Show(Panel host, Control anchor, IEnumerable<(string Text, Action? Action)> entries,
        double minWidth = 244) =>
        Show(host, anchor, entries.Select(e => (Text: e.Text, Action: e.Action, Enabled: true)).ToList(), minWidth);

    /// <summary>
    /// 带「能不能点」的重载。
    /// 选主机那类菜单要把不支持的设备也列出来(用户得看见它为什么不在可用列表里),
    /// 但点下去只能是什么都不发生 —— 那种项目用 Enabled=false 画成灰的。
    /// </summary>
    public static Popup Show(Panel host, Control anchor, IEnumerable<(string Text, Action? Action, bool Enabled)> entries,
        double minWidth = 244)
    {
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        Popup? popup = null;

        void Close()
        {
            if (popup is null)
                return;
            popup.IsOpen = false;
            host.Children.Remove(popup);
        }

        foreach (var (text, action, enabled) in entries)
        {
            if (action is null)
            {
                stack.Children.Add(new Border { Classes = { "menuSeparator" } });
                continue;
            }

            var act = action;
            var entry = new Button
            {
                Classes = { "menuEntry" },
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 1, 0, 1),
                IsEnabled = enabled,
                Content = new TextBlock
                {
                    Text = text,
                    FontSize = 10.5,
                    Classes = { "menuText" },
                    VerticalAlignment = VerticalAlignment.Center,
                },
            };
            entry.Click += (_, _) =>
            {
                Close();
                act();
            };
            stack.Children.Add(entry);
        }

        var panel = new Border
        {
            Classes = { "menuPopup" },
            MinWidth = minWidth,
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = stack,
            },
        };

        popup = new Popup
        {
            // 留出投影空间,不然 Popup 会按内容裁剪画布把阴影切掉。
            Child = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(12),
                Child = panel,
            },
            PlacementTarget = anchor,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            VerticalOffset = -5,
            HorizontalOffset = -8,
            IsLightDismissEnabled = true,
        };

        var created = popup;
        created.Closed += (_, _) => host.Children.Remove(created);
        host.Children.Add(created);
        created.IsOpen = true;
        return created;
    }

    public static void Close(Panel host, Popup? popup)
    {
        if (popup is null)
            return;

        popup.IsOpen = false;
        host.Children.Remove(popup);
    }
}
