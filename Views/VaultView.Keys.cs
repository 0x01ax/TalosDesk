using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;

namespace TalosDesk.Views;

/// <summary>
/// 密钥页。认证链早就支持私钥了,缺的只是「登记一下」的地方 ——
/// 之前只能在新增主机时手填一个路径,填错了要到连接失败才发现。
/// </summary>
public partial class VaultView
{
    private void RenderKeysPage()
    {
        var keys = KeyStore.Instance.Keys;
        if (keys.Count == 0)
        {
            RenderPlaceholder("还没有登记私钥",
                "私钥认证不需要在每次连接时重新填路径:在这里登记一次,新增主机时就能直接选。" +
                "支持 OpenSSH(ed25519 / rsa / ecdsa)与 PEM;带密码的 OpenSSH 新格式需要先转成 PEM。" +
                "推荐配合 ssh-agent 使用,私钥可以完全不落在这台机器上。");
            return;
        }

        foreach (var key in keys.OrderBy(k => k.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            PageHost.Children.Add(BuildKeyCard(key));
    }

    private Border BuildKeyCard(KeyRecord key)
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
            Text = key.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(string.IsNullOrWhiteSpace(key.Summary) ? "未知类型" : key.Summary));
        left.Children.Add(titleRow);

        var path = new TextBlock
        {
            Text = key.Path,
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = key.Path,
        };
        path.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        path.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        left.Children.Add(path);

        if (!string.IsNullOrWhiteSpace(key.Fingerprint))
        {
            var fingerprint = new TextBlock
            {
                Text = key.Fingerprint,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = key.Fingerprint,
            };
            fingerprint.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
            fingerprint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            left.Children.Add(fingerprint);
        }

        if (!string.IsNullOrWhiteSpace(key.Note))
        {
            var note = new TextBlock
            {
                Text = key.Note,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            left.Children.Add(note);
        }

        left.Children.Add(BuildKeyStateLine(key));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(BuildGhostButton("删除", () => DeleteKey(key)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private static Border BuildKeyChip(string text)
    {
        var chip = new Border
        {
            Style = (Style)Application.Current.FindResource("ChipBorder"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        chip.Child = new TextBlock
        {
            Text = text,
            Style = (Style)Application.Current.FindResource("ChipText"),
        };
        return chip;
    }

    private static FrameworkElement BuildKeyStateLine(KeyRecord key)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse { Style = (Style)Application.Current.FindResource("StatusDot") };
        dot.SetResourceReference(Shape.FillProperty, key.Exists ? "OkBrush" : "DangerBrush");

        var text = new TextBlock
        {
            Text = key.Exists ? "文件在位" : "文件已经不在了 —— 用到它的主机会退回密码认证",
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, key.Exists ? "TextFaintBrush" : "DangerBrush");

        row.Children.Add(dot);
        row.Children.Add(text);
        return row;
    }

    private void AddKey()
    {
        var owner = Window.GetWindow(this);
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择私钥文件",
            Filter = "私钥文件|id_*;*.pem;*.key|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(owner) != true)
            return;

        try
        {
            var record = KeyStore.Instance.Upsert(dialog.FileName, System.IO.Path.GetFileName(dialog.FileName));
            AppLog.Write($"已登记私钥 {record.Summary} {record.Fingerprint} {record.Path}");
            RefreshKeys();
        }
        catch (Exception ex)
        {
            // 解析失败的消息本身就有处置办法(转格式/去密码),原样带给用户比重新造句有用。
            if (owner is null)
                MessageBox.Show(ex.Message, "这个私钥用不了", MessageBoxButton.OK, MessageBoxImage.Warning);
            else
                MessageBox.Show(owner, ex.Message, "这个私钥用不了", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void DeleteKey(KeyRecord key)
    {
        var owner = Window.GetWindow(this);
        var message = $"从密钥库移除「{key.DisplayName}」?\n\n只删除这里的登记,磁盘上的私钥文件不受影响。";
        var answer = owner is null
            ? MessageBox.Show(message, "移除私钥", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "移除私钥", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        KeyStore.Instance.Remove(key);
        RefreshKeys();
    }

    private void RefreshKeys()
    {
        BuildToolbar();
        PageHost.Children.Clear();
        RenderKeysPage();
    }
}
