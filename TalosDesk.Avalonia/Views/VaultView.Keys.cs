using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Theming;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace TalosDesk.Views;

/// <summary>
/// 密钥页。认证链早就支持私钥了,缺的只是「登记一下」的地方。
/// 对齐 WPF 壳 Views/VaultView.Keys.cs。
/// </summary>
public partial class VaultView
{
    private void RenderKeysPage()
    {
        var keys = KeyStore.Instance.Keys;
        if (keys.Count == 0)
        {
            RenderPlaceholder(Loc.T("还没有登记私钥"),
                Loc.T("私钥认证不需要在每次连接时重新填路径:在这里登记一次,新增主机时就能直接选。") +
                Loc.T("支持 OpenSSH(ed25519 / rsa / ecdsa)与 PEM;带密码的 OpenSSH 新格式需要先转成 PEM。") +
                Loc.T("推荐配合 ssh-agent 使用,私钥可以完全不落在这台机器上。"));
            return;
        }

        foreach (var key in keys.OrderBy(k => k.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            PageHost.Children.Add(BuildKeyCard(key));
    }

    private Border BuildKeyCard(KeyRecord key)
    {
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var title = ViewText.Plain(key.DisplayName, 13, wrap: false);
        title.FontWeight = FontWeight.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(string.IsNullOrWhiteSpace(key.Summary) ? Loc.T("未知类型") : key.Summary));
        left.Children.Add(titleRow);

        var path = ViewText.Plain(key.Path, 11, "TextDimBrush", mono: true, wrap: false);
        path.Margin = new Thickness(0, 5, 0, 0);
        ToolTip.SetTip(path, key.Path);
        left.Children.Add(path);

        if (!string.IsNullOrWhiteSpace(key.Fingerprint))
        {
            var fingerprint = ViewText.Plain(key.Fingerprint, 11, "TextFaintBrush", mono: true, wrap: false);
            fingerprint.Margin = new Thickness(0, 4, 0, 0);
            ToolTip.SetTip(fingerprint, key.Fingerprint);
            left.Children.Add(fingerprint);
        }

        if (!string.IsNullOrWhiteSpace(key.Note))
        {
            var note = ViewText.Plain(key.Note, 11, "TextFaintBrush");
            note.Margin = new Thickness(0, 4, 0, 0);
            left.Children.Add(note);
        }

        left.Children.Add(BuildKeyStateLine(key));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var test = BuildGhostButton(Loc.T("试登录"), () => TryLoginKey(key));
        test.Margin = new Thickness(0, 0, 6, 0);
        actions.Children.Add(test);
        actions.Children.Add(BuildGhostButton(Loc.T("删除"), () => DeleteKey(key)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);

        return new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(16, 13, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = root,
        };
    }

    private static Border BuildKeyChip(string text)
    {
        return new Border
        {
            Classes = { "chip" },
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBox
            {
                Classes = { "selectable", "chipBox" },
                Text = text,
                TextWrapping = TextWrapping.NoWrap,
            },
        };
    }

    private static StackPanel BuildKeyStateLine(KeyRecord key)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse
        {
            Classes = { "statusDot" },
            Fill = ThemeLookup.Brush(key.Exists ? "OkBrush" : "DangerBrush"),
        };

        var text = ViewText.Plain(
            key.Exists ? Loc.T("文件在位") : Loc.T("文件已经不在了 —— 用到它的主机会退回密码认证"),
            11, key.Exists ? "TextFaintBrush" : "DangerBrush");
        text.Margin = new Thickness(5, 0, 0, 0);

        row.Children.Add(dot);
        row.Children.Add(text);
        return row;
    }

    private async void AddKey()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            return;

        string? filePath;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.T("选择私钥文件"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(Loc.T("私钥文件")) { Patterns = new[] { "id_*", "*.pem", "*.key" } },
                    FilePickerFileTypes.All,
                },
            });

            filePath = files.Count > 0 ? files[0].TryGetLocalPath() : null;
        }
        catch (Exception ex)
        {
            AppLog.Write($"选择私钥文件失败: {ex.Message}");
            return;
        }

        if (string.IsNullOrEmpty(filePath))
            return;

        try
        {
            var record = KeyStore.Instance.Upsert(filePath, System.IO.Path.GetFileName(filePath));
            AppLog.Write($"已登记私钥 {record.Summary} {record.Fingerprint} {record.Path}");
            RefreshKeys();
        }
        catch (Exception ex)
        {
            // 解析失败的消息本身就有处置办法(转格式/去密码),原样带给用户比重新造句有用。
            if (TopLevel.GetTopLevel(this) is Window owner)
                _ = MessageDialog.ShowAsync(owner, Loc.T("这个私钥用不了"), ex.Message);
        }
    }

    private async void TryLoginKey(KeyRecord key)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        if (!key.Exists)
        {
            _ = MessageDialog.ShowAsync(owner, Loc.T("试登录"), Loc.T("私钥文件已经不在了"));
            return;
        }

        var devices = DeviceStore.Instance.Devices
            .Where(d => d.Protocol == HostProtocol.Ssh
                        && !string.IsNullOrWhiteSpace(d.Host)
                        && !string.IsNullOrWhiteSpace(d.User))
            .OrderByDescending(d => string.Equals(d.KeyPath, key.Path, StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => string.IsNullOrWhiteSpace(d.Name) ? d.Host : d.Name,
                StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (devices.Count == 0)
        {
            _ = MessageDialog.ShowAsync(owner, Loc.T("试登录"), Loc.T("还没有 SSH 设备,先去工作区加一台"));
            return;
        }

        var dialog = new KeyProbeDialog(key, devices);
        await dialog.ShowDialog(owner);
    }

    private async void DeleteKey(KeyRecord key)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var message = Loc.T($"从密钥库移除「{key.DisplayName}」?\n\n只删除这里的登记,磁盘上的私钥文件不受影响。");
        if (!await ConfirmDialog.AskAsync(owner, Loc.T("移除私钥"), message))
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
