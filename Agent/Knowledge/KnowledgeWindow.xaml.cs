using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using TalosDesk.Chrome;
using TalosDesk.Theming;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 知识库管理:上传资料 → 解析分块入库 → 列表管理。
/// 检索本身在对话里由 search_knowledge 工具完成,这里只管资料进出。
/// </summary>
public partial class KnowledgeWindow : Window
{
    private readonly Settings _settings;
    private KnowledgeStore _store;
    private bool _busy;
    private bool _clearArmed;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    public KnowledgeWindow(Settings settings)
    {
        InitializeComponent();
        ChromeHost.Apply(this);
        ThemeController.Attach(this);

        _settings = settings;
        _store = KnowledgeStore.Load();
        Refresh();
    }

    private void Refresh()
    {
        DocList.Children.Clear();

        if (_store.Docs.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "还没有资料。点「上传资料…」加入运维手册、配置文档、故障记录等,助手回答时会先检索这里。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 8, 0, 0),
            };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            DocList.Children.Add(empty);
        }

        foreach (var doc in _store.Docs.OrderByDescending(d => d.AddedUtc))
        {
            DocList.Children.Add(BuildRow(doc));
        }

        StatusText.Text = $"{_store.Docs.Count} 份资料 · {_store.ChunkCount} 块";
        HintText.Text = _settings.IsEmbeddingConfigured
            ? "支持 txt / md / log / csv / json / pdf / docx。已配置 embedding,检索为语义 + 关键词混合。"
            : "支持 txt / md / log / csv / json / pdf / docx。当前为本地关键词检索;在设置 → 模型里配置 embedding 可升级为语义检索。";
    }

    private Border BuildRow(KnowledgeDoc doc)
    {
        var name = new TextBlock
        {
            Text = doc.Name,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var meta = new TextBlock
        {
            Text = $"{doc.Chunks.Count} 块 · {doc.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var info = new StackPanel();
        info.Children.Add(name);
        info.Children.Add(meta);

        var remove = new Button
        {
            Content = "删除",
            Tag = doc.Id,
            VerticalAlignment = VerticalAlignment.Center,
        };
        remove.SetResourceReference(FrameworkElement.StyleProperty, "DialogButton");
        remove.Click += OnRemoveDoc;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(info, 0);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(info);
        grid.Children.Add(remove);

        var row = new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 8, 8),
            Margin = new Thickness(0, 0, 0, 6),
        };
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        row.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        return row;
    }

    private async void OnUpload(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var picker = new OpenFileDialog
        {
            Multiselect = true,
            Filter = DocumentParser.FileDialogFilter,
            Title = "选择要入库的资料",
        };
        if (picker.ShowDialog(this) != true)
            return;

        _busy = true;
        UploadButton.IsEnabled = false;

        try
        {
            foreach (var path in picker.FileNames)
            {
                StatusText.Text = $"解析中: {Path.GetFileName(path)}";
                try
                {
                    // 解析可能慢(大 PDF),放线程池;入库与向量回 UI 线程。
                    var text = await Task.Run(() => DocumentParser.ExtractText(path));
                    var doc = _store.AddDocument(Path.GetFileName(path), text);
                    Refresh();

                    if (_settings.IsEmbeddingConfigured)
                    {
                        StatusText.Text = $"算向量: {doc.Name}({doc.Chunks.Count} 块)";
                        await _store.EmbedDocumentAsync(doc, _settings, CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, $"{Path.GetFileName(path)}\n{ex.Message}", "入库失败",
                        MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
        }
        finally
        {
            _busy = false;
            UploadButton.IsEnabled = true;
            Refresh();
        }
    }

    private void OnRemoveDoc(object sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string id })
            return;

        _store.RemoveDocument(id);
        Refresh();
    }

    /// <summary>清空是两步:第一下把按钮变成「确认清空?」,再一下才真清。</summary>
    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (!_clearArmed)
        {
            _clearArmed = true;
            ClearButton.Content = "确认清空?";
            return;
        }

        _clearArmed = false;
        ClearButton.Content = "清空知识库";
        _store.Clear();
        Refresh();
    }
}