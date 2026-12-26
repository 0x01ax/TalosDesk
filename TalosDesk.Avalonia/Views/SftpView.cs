using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Theming;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// SFTP 视图:本机 / 远端双栏,底部是传输记录。
///
/// 远端连接是独立的一条 SSH 连接(见 SftpClient),和终端里那条会话互不影响 ——
/// 关了终端不会把文件传到一半掐掉。
///
/// 【为什么是代码构筑】
/// Avalonia 壳里代码构筑 + RefreshTheme 重建,是这套界面的统一做法:
/// 主题色是快照取来的,换主题就重建一遍,不留 StaticResource 的旧色。
/// </summary>
public sealed partial class SftpView : UserControl, IDisposable
{
    private DeviceRecord? _device;
    private SftpClient? _client;
    private SftpClientContext? _clientContext;
    private CancellationTokenSource? _lifetime = new();
    private CancellationTokenSource? _connectionCts;
    private int _connectionGeneration;
    private bool _disposed;
    private string _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string _remotePath = "/";

    // 重建时要还原的文案:主题一换 BuildUi 全部重来,界面不能跟着失忆。
    private string _status = Loc.T("未连接");
    private string _remoteTitle = Loc.T("远端");
    private string _remotePathText = "/";

    // ---- 界面元件(每次重建都换一批) ----
    private Panel _popupHost = null!;
    private TextBlock _hostPickerText = null!;
    private Button _hostPicker = null!;
    private Button _connectButton = null!;
    private Button _disconnectButton = null!;
    private Button _cancelButton = null!;
    private TextBox _statusText = null!;
    private TextBlock _remoteTitleText = null!;
    private TextBox _remotePathBox = null!;
    private TextBox _localPathBox = null!;
    private StackPanel _localList = null!;
    private StackPanel _remoteList = null!;
    private StackPanel _transferList = null!;
    private Button _uploadButton = null!;
    private Button _downloadButton = null!;
    private Button _editButton = null!;
    private Button _permissionsButton = null!;

    public SftpView()
    {
        BuildUi();
        LoadLocal();
        RenderRemotePlaceholder(Loc.T("还没有连接。点上面的主机选择器:选一台已保存的,或者快速连接一台。"));
    }

    private Window? Owner => TopLevel.GetTopLevel(this) as Window;

    // ---- 界面 ----

    private void BuildUi()
    {
        _popupHost = new Panel();
        Grid.SetRowSpan(_popupHost, 3);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.Children.Add(_popupHost);
        Content = root;

        root.Children.Add(BuildToolBar());

        var panes = new Grid();
        panes.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        panes.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(5)));
        panes.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        Grid.SetRow(panes, 1);
        root.Children.Add(panes);

        var local = BuildPane(isLocal: true);
        Grid.SetColumn(local, 0);
        panes.Children.Add(local);

        var divider = new Border { Background = ThemeLookup.Brush("BgElevBrush") };
        Grid.SetColumn(divider, 1);
        panes.Children.Add(divider);
        var remote = BuildPane(isLocal: false);
        Grid.SetColumn(remote, 2);
        panes.Children.Add(remote);

        root.Children.Add(BuildTransferArea());

        // 文案与按钮态还原。
        _statusText.Text = _status;
        _hostPickerText.Text = _device is { } device ? DisplayName(device) : Loc.T("选择或输入主机");
        _remoteTitleText.Text = _remoteTitle;
        _remotePathBox.Text = _remotePathText;
        _localPathBox.Text = _localPath;
        UpdateButtons();
        RenderTransfers();
    }

    private Control BuildToolBar()
    {
        var barGrid = new Grid { Margin = new Thickness(18, 0, 18, 0) };
        barGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        barGrid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        left.Children.Add(Text(Loc.T("文件传输"), 15, "TextBrush", FontWeight.SemiBold));

        _hostPickerText = Text(Loc.T("选择或输入主机"), 12, "TextDimBrush");
        _hostPickerText.MaxWidth = 180;
        _hostPickerText.TextTrimming = TextTrimming.CharacterEllipsis;
        _hostPickerText.Margin = new Thickness(6, 0, 6, 0);

        var pickerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        pickerRow.Children.Add(Icon("IconHosts", 12, "TextDimBrush"));
        pickerRow.Children.Add(_hostPickerText);
        pickerRow.Children.Add(Icon("IconChevronDown", 10, "TextFaintBrush"));

        _hostPicker = new Button
        {
            Classes = { "chrome" },
            Height = 26,
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Content = pickerRow,
        };
        ToolTip.SetTip(_hostPicker, Loc.T("选择主机"));
        _hostPicker.Click += (_, _) => OnPickHost();
        left.Children.Add(_hostPicker);

        _connectButton = new Button
        {
            Classes = { "primary" },
            Content = Loc.T("连接"),
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(_connectButton, Loc.T("连接这台主机"));
        _connectButton.Click += (_, _) => OnConnect();
        left.Children.Add(_connectButton);

        _disconnectButton = new Button
        {
            Classes = { "outline" },
            Content = Loc.T("断开"),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false,
        };
        _disconnectButton.Click += (_, _) => Disconnect();
        left.Children.Add(_disconnectButton);

        _cancelButton = new Button
        {
            Classes = { "outline" },
            Content = Loc.T("取消"),
            Margin = new Thickness(4, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false,
        };
        ToolTip.SetTip(_cancelButton, Loc.T("取消正在进行的连接"));
        _cancelButton.Click += (_, _) => OnCancel();
        left.Children.Add(_cancelButton);

        _statusText = ViewText.Plain(_status, 11.5, "TextFaintBrush", wrap: false);
        _statusText.VerticalAlignment = VerticalAlignment.Center;
        _statusText.Margin = new Thickness(12, 0, 0, 0);
        left.Children.Add(_statusText);
        Grid.SetColumn(left, 0);
        barGrid.Children.Add(left);

        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        _uploadButton = new Button
        {
            Classes = { "flat" },
            Content = Loc.T("上传到远端"),
            FontSize = 11,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(4, 0, 0, 0),
        };
        _uploadButton.Click += (_, _) => OnUpload();
        right.Children.Add(_uploadButton);

        _downloadButton = new Button
        {
            Classes = { "flat" },
            Content = Loc.T("下载到本机"),
            FontSize = 11,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(4, 0, 0, 0),
        };
        _downloadButton.Click += (_, _) => OnDownload();
        right.Children.Add(_downloadButton);

        Grid.SetColumn(right, 1);
        barGrid.Children.Add(right);

        var bar = new Border
        {
            Height = 40,
            Background = ThemeLookup.Brush("BgBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = barGrid,
        };
        Grid.SetRow(bar, 0);
        return bar;
    }

    /// <summary>一栏的骨架:34px 的头 + 可滚动的列表。</summary>
    private Control BuildPane(bool isLocal)
    {
        var pane = new Grid { MinWidth = 220 };
        pane.RowDefinitions.Add(new RowDefinition(new GridLength(34)));
        pane.RowDefinitions.Add(new RowDefinition(GridLength.Star));

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        if (isLocal)
            head.Children.Add(Text(Loc.T("本机"), 11.5, "TextFaintBrush"));
        else
        {
            _remoteTitleText = Text(_remoteTitle, 11.5, "TextFaintBrush");
            head.Children.Add(_remoteTitleText);
        }

        if (isLocal)
        {
            _localPathBox = new TextBox
            {
                Classes = { "ghost" },
                Text = _localPath,
                FontSize = 10.5,
                Width = 200,
                Margin = new Thickness(8, 0, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                AcceptsReturn = false,
                TextWrapping = TextWrapping.NoWrap,
            };
            ToolTip.SetTip(_localPathBox, Loc.T("输入本机路径,回车跳过去"));
            _localPathBox.KeyDown += OnLocalPathKeyDown;
            Grid.SetColumn(_localPathBox, 1);
            head.Children.Add(_localPathBox);
        }
        else
        {
            _remotePathBox = ViewText.Plain(_remotePath, 11.5, "TextDimBrush", mono: true, wrap: false);
            _remotePathBox.MaxWidth = 240;
            _remotePathBox.Margin = new Thickness(8, 0, 8, 0);
            _remotePathBox.VerticalAlignment = VerticalAlignment.Center;
            _remotePathBox.VerticalContentAlignment = VerticalAlignment.Center;
            Grid.SetColumn(_remotePathBox, 1);
            head.Children.Add(_remotePathBox);
        }

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        if (isLocal)
        {
            var create = SmallChromeButton(Loc.T("新建文件夹"), 11.5);
            create.Margin = new Thickness(0, 0, 2, 0);
            create.Click += (_, _) => _ = OnNewLocalFolder();
            actions.Children.Add(create);

            var up = SmallIconButton("IconUp", 14, Loc.T("上一级"));
            up.Click += (_, _) => OnLocalUp();
            actions.Children.Add(up);
        }
        else
        {
            _editButton = SmallIconButton("IconEdit", 14, Loc.T("编辑文本"), showToolTip: false);
            _editButton.Click += (_, _) =>
            {
                if (SelectedRemoteAction() is { IsDirectory: false, IsSymbolicLink: false } entry)
                    _ = EditRemoteTextAsync(entry);
            };
            actions.Children.Add(_editButton);
            _permissionsButton = SmallIconButton("IconKey", 14, Loc.T("修改权限"), showToolTip: false);
            _permissionsButton.Click += (_, _) =>
            {
                if (SelectedRemoteAction() is { IsSymbolicLink: false } entry)
                    _ = ChangePermissionsAsync(entry);
            };
            actions.Children.Add(_permissionsButton);

            var create = SmallChromeButton(Loc.T("新建目录"), 11.5);
            create.Margin = new Thickness(0, 0, 2, 0);
            create.Click += (_, _) => _ = NewRemoteFolderAsync();
            actions.Children.Add(create);

            var up = SmallIconButton("IconUp", 14, Loc.T("上一级"));
            up.Click += (_, _) => OnRemoteUp();
            actions.Children.Add(up);

            var refresh = SmallChromeButton(Loc.T("刷新"), 11.5);
            refresh.Margin = new Thickness(2, 0, 0, 0);
            refresh.Click += (_, _) => _ = ReloadRemoteAsync();
            actions.Children.Add(refresh);
        }

        Grid.SetColumnSpan(actions, 2);
        Grid.SetColumn(actions, 2);
        head.Children.Add(actions);

        var headBorder = new Border
        {
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Margin = new Thickness(12, 0, 8, 0),
            Child = head,
        };
        Grid.SetRow(headBorder, 0);
        pane.Children.Add(headBorder);

        var list = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
        if (isLocal)
            _localList = list;
        else
            _remoteList = list;

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list,
        };
        DragDrop.SetAllowDrop(scroll, true);

        if (isLocal)
        {
            DragDrop.AddDragOverHandler(scroll, OnLocalDragOver);
            DragDrop.AddDropHandler(scroll, OnLocalDrop);
        }
        else
        {
            DragDrop.AddDragOverHandler(scroll, OnRemoteDragOver);
            DragDrop.AddDropHandler(scroll, OnRemoteDrop);
        }

        Grid.SetRow(scroll, 1);
        pane.Children.Add(scroll);
        return pane;
    }

    private Control BuildTransferArea()
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition(new GridLength(28)));
        grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        var head = new Grid { Margin = new Thickness(12, 0, 10, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var label = Text(Loc.T("传输"), 11.5, "TextDimBrush");
        label.Margin = new Thickness(12, 0, 0, 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(label);

        var clear = new Button
        {
            Classes = { "flat" },
            Content = Loc.T("清空已完成"),
            FontSize = 11,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
        clear.Click += (_, _) => OnClearTransfers();
        Grid.SetColumn(clear, 1);
        head.Children.Add(clear);
        Grid.SetRow(head, 0);
        grid.Children.Add(head);

        _transferList = new StackPanel { Margin = new Thickness(12, 0, 12, 8) };
        var scroll = new ScrollViewer
        {
            MaxHeight = 132,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _transferList,
        };
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);

        var border = new Border
        {
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = grid,
        };
        Grid.SetRow(border, 2);
        return border;
    }

    /// <summary>换主题后重建(状态文案、主机选择、传输记录都按原样还原)。</summary>
    public void RefreshTheme()
    {
        if (_disposed)
            return;

        BuildUi();
        LoadLocal();

        if (CurrentContext is { } context)
            _ = ReloadRemoteAsync(context);
        else
            RenderRemotePlaceholder(Loc.T("已经断开。"));
    }

    // ---- 小件 ----

    private static TextBlock Text(string text, double fontSize, string brushKey, FontWeight? weight = null)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = fontSize,
            Foreground = ThemeLookup.Brush(brushKey),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (weight is { } value)
            block.FontWeight = value;

        return block;
    }

    private static Path Icon(string key, double size, string brushKey)
    {
        return new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = size,
            Height = size,
            // Path 的 Fill 默认是黑色,封闭几何不置空就会被填成黑块。
            Fill = Brushes.Transparent,
            Stroke = ThemeLookup.Brush(brushKey),
            Data = ThemeLookup.IconGeometry(key),
            Margin = new Thickness(0, 0, 2, 0),
        };
    }

    private static Button SmallChromeButton(string text, double fontSize)
    {
        return new Button
        {
            Classes = { "chrome" },
            Content = text,
            FontSize = fontSize,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            Padding = new Thickness(8, 2, 8, 2),
            VerticalAlignment = VerticalAlignment.Center,
        };
    }

    private static Button SmallIconButton(string iconKey, double size, string tip, bool showToolTip = true)
    {
        var button = new Button
        {
            Classes = { "topToolIcon" },
            Content = Icon(iconKey, size, "TextDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (showToolTip)
            ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        return button;
    }

    private void SetStatus(string text)
    {
        _status = text;
        if (_statusText is not null)
            _statusText.Text = text;
    }

    private SftpEntry? SelectedRemoteAction() => !_disposed && CurrentContext is not null &&
        _remoteSelection.Count == 1
            ? _remoteItems.Where(item => _remoteSelection.Contains(item.Row)).Select(item => item.Entry).SingleOrDefault()
            : null;

    private void UpdateButtons()
    {
        var selected = SelectedRemoteAction();
        if (_editButton is not null)
            _editButton.IsEnabled = selected is { IsDirectory: false, IsSymbolicLink: false };
        if (_permissionsButton is not null)
            _permissionsButton.IsEnabled = selected is { IsSymbolicLink: false };
        if (_connectButton is not null)
            _connectButton.IsEnabled = !_disposed && _client is null && _connectionCts is null;

        if (_disconnectButton is not null)
            _disconnectButton.IsEnabled = _client is not null;

        if (_cancelButton is not null)
            _cancelButton.IsEnabled = _connectionCts is not null;
    }

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    private static string RemoteParent(string path)
    {
        if (path is "" or "/")
            return "/";
        var trimmed = path.TrimEnd('/');
        var index = trimmed.LastIndexOf('/');
        return index <= 0 ? "/" : trimmed[..index];
    }

    private static string RemoteJoin(string directory, string name) =>
        SafePath.CombineRemote(directory, name);
}
