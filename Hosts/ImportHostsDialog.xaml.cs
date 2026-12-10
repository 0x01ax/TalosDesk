using System.Windows;
using System.Windows.Controls;

namespace TalosDesk.Hosts;

/// <summary>
/// 导入主机:扫出本机各客户端的会话,勾几台加进清单。
///
/// 【为什么不是全导】
/// 别人的配置里有跳板别名、通配块、早就没了的测试机。全导进来用户得先删垃圾,
/// 那还不如自己重敲。所以默认只勾「清单里还没有的」,其余留着看得见但不选。
/// </summary>
public partial class ImportHostsDialog : Window
{
    private readonly List<(ImportCandidate Candidate, CheckBox Box)> _rows = new();

    /// <summary>这次真正写进清单的台数。</summary>
    public int ImportedCount { get; private set; }

    public ImportHostsDialog()
    {
        InitializeComponent();

        // 扫描要读注册表与几个 ini,放在窗口显示之后 —— 一进来就卡几百毫秒更难受。
        Loaded += (_, _) => LoadCandidates(HostImport.Scan());
    }

    public static bool TryAsk(Window owner, out int imported)
    {
        var dialog = new ImportHostsDialog { Owner = owner };
        var accepted = dialog.ShowDialog() == true;
        imported = accepted ? dialog.ImportedCount : 0;
        return accepted;
    }

    private void LoadCandidates(IEnumerable<ImportCandidate> candidates)
    {
        ListHost.Children.Clear();
        _rows.Clear();

        var total = 0;
        var existing = 0;
        foreach (var candidate in candidates)
        {
            AddRow(candidate);
            total++;
            if (candidate.Exists)
                existing++;
        }

        SummaryText.Text = total == 0
            ? "本机没找到可导入的会话"
            : $"扫到 {total} 台 · 已在清单 {existing} 台";

        UpdateSelected();
    }

    private void AddRow(ImportCandidate candidate)
    {
        var name = new TextBlock
        {
            Text = candidate.Device.Name,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var detail = new TextBlock
        {
            Text = candidate.Detail,
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var texts = new StackPanel();
        texts.Children.Add(name);
        texts.Children.Add(detail);

        var check = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            Content = texts,
            // 已经在清单里的默认不勾:重复导入只会多出一条一模一样的机器。
            IsChecked = !candidate.Exists,
            IsEnabled = !candidate.Exists,
        };
        check.Checked += (_, _) => UpdateSelected();
        check.Unchecked += (_, _) => UpdateSelected();

        var source = new TextBlock
        {
            Text = candidate.Exists ? "已在清单" : candidate.SourceName,
            FontSize = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 4, 0),
        };
        source.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(check);
        Grid.SetColumn(source, 1);
        grid.Children.Add(source);

        ListHost.Children.Add(new Border
        {
            Padding = new Thickness(6, 5, 6, 5),
            CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 0, 0, 1),
            Child = grid,
        });

        _rows.Add((candidate, check));
    }

    private void UpdateSelected()
    {
        var count = _rows.Count(r => r.Box.IsChecked == true);
        SelectedText.Text = $"已选 {count} 台";
        ImportButton.IsEnabled = count > 0;
    }

    private void OnSelectAll(object sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _rows)
        {
            if (box.IsEnabled)
                box.IsChecked = true;
        }
    }

    /// <summary>粘贴的 ssh 命令 / 地址并进来:和已扫到的按「协议+主机+端口+账户」去重。</summary>
    private void OnParsePaste(object sender, RoutedEventArgs e)
    {
        var text = PasteBox.Text;
        if (string.IsNullOrWhiteSpace(text))
            return;

        var merged = _rows.Select(r => r.Candidate).Concat(HostImport.FromLines(text));
        LoadCandidates(HostImport.Distinct(merged));
        PasteBox.Clear();
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        var chosen = _rows.Where(r => r.Box.IsChecked == true).Select(r => r.Candidate).ToList();
        if (chosen.Count == 0)
            return;

        foreach (var candidate in chosen)
        {
            // 扫出来到点导入之间清单可能变了(另一台机器刚加过),再挡一次。
            if (HostImport.Exists(candidate.Device))
                continue;

            DeviceStore.Instance.Upsert(candidate.Device);
            ImportedCount++;
        }

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
