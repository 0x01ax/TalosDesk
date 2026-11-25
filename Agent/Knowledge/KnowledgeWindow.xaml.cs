using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using TalosDesk.Chrome;
using TalosDesk.Theming;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 知识库管理:上传 / 粘贴 / 拖拽 / 整文件夹 → 解析分块入库 → 列表管理。
/// 检索本身在对话里由 search_knowledge 工具完成,这里只管资料进出。
///
/// 三种导入入口最终都汇到同一条管线:展开文件夹 → 筛支持的格式 →
/// 逐个解析入库(同内容幂等去重)→ 配了 embedding 再算向量。
/// 批量导入不再逐个弹窗打断,最后一次性汇总「新增/已存在/失败」。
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
                Text = "还没有资料。点上方按钮上传/粘贴,或把文件、文件夹直接拖进来。助手回答时会先检索这里。",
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
            ? "支持 txt/md/log/csv/json/xml/yaml/ini/html/pdf/docx;可拖拽文件或文件夹入库。已配置 embedding,检索为语义 + 关键词混合。"
            : "支持 txt/md/log/csv/json/xml/yaml/ini/html/pdf/docx;可拖拽文件或文件夹入库。当前为本地关键词检索;在设置 → 模型里配置 embedding 可升级为语义检索。";

        RefreshLessons();
    }

    // ---- 习得守则(自我升级的可回滚管理) ----

    private void RefreshLessons()
    {
        var store = LessonStore.Load();
        // 一条守则都没有时整段藏掉,不占位。
        LessonSection.Visibility = store.Lessons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LessonList.Children.Clear();
        foreach (var lesson in store.Lessons.OrderByDescending(l => l.AddedUtc))
            LessonList.Children.Add(BuildLessonRow(store, lesson));
    }

    private Border BuildLessonRow(LessonStore store, Lesson lesson)
    {
        var text = new TextBlock
        {
            Text = lesson.Enabled ? lesson.Text : lesson.Text + "(已停用)",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, lesson.Enabled ? "TextDimBrush" : "TextFaintBrush");

        var toggle = new Button { Content = lesson.Enabled ? "停用" : "启用" };
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        toggle.Click += (_, _) => { store.SetEnabled(lesson.Id, !lesson.Enabled); RefreshLessons(); };

        var remove = new Button { Content = "删除", Margin = new Thickness(6, 0, 0, 0) };
        remove.SetResourceReference(FrameworkElement.StyleProperty, "FlatButton");
        remove.Click += (_, _) => { store.Remove(lesson.Id); RefreshLessons(); };

        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(toggle);
        actions.Children.Add(remove);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(text);
        grid.Children.Add(actions);

        return new Border { Child = grid, Margin = new Thickness(0, 0, 0, 4) };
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

    // ---- 导入入口 ----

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

        await ImportPathsAsync(picker.FileNames);
    }

    private async void OnImportFolder(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var picker = new OpenFolderDialog { Title = "选择要批量入库的文件夹(递归导入支持的格式)" };
        if (picker.ShowDialog(this) != true)
            return;

        await ImportPathsAsync(new[] { picker.FolderName });
    }

    private async void OnPaste(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var result = PasteTextDialog.Ask(this);
        if (result is not { } paste)
            return;

        await ImportTextAsync(paste.Name, paste.Text);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_busy && e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
            await ImportPathsAsync(paths);
    }

    // ---- 统一导入管线 ----

    /// <summary>展开文件夹、筛出支持的文件,交给 <see cref="ImportFilesAsync"/>。</summary>
    private async Task ImportPathsAsync(IReadOnlyList<string> paths)
    {
        if (_busy)
            return;

        var files = new List<string>();
        foreach (var path in paths)
        {
            if (Directory.Exists(path))
                files.AddRange(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)
                    .Where(DocumentParser.IsSupported));
            else if (DocumentParser.IsSupported(path))
                files.Add(path);
        }

        if (files.Count == 0)
        {
            StatusText.Text = "没有可入库的文件(格式不支持)";
            return;
        }

        await ImportFilesAsync(files);
    }

    private async Task ImportFilesAsync(IReadOnlyList<string> files)
    {
        SetBusy(true);
        var added = 0;
        var existed = 0;
        var errors = new List<string>();

        try
        {
            foreach (var path in files)
            {
                var name = Path.GetFileName(path);
                StatusText.Text = $"解析中: {name}";
                try
                {
                    // 解析可能慢(大 PDF),放线程池;入库与向量回 UI 线程。
                    var text = await Task.Run(() => DocumentParser.ExtractText(path));
                    // 快照里已有这个 id → 同内容幂等命中,不算新增。
                    var known = _store.Docs.Select(d => d.Id).ToHashSet();
                    var doc = _store.AddDocument(name, text);
                    if (known.Contains(doc.Id))
                    {
                        existed++;
                        continue;
                    }

                    added++;
                    Refresh();
                    await EmbedIfConfiguredAsync(doc);
                }
                catch (Exception ex)
                {
                    errors.Add($"{name}: {ex.Message}");
                }
            }
        }
        finally
        {
            SetBusy(false);
            Refresh();
        }

        ReportResult(added, existed, errors);
    }

    private async Task ImportTextAsync(string name, string text)
    {
        SetBusy(true);
        var errors = new List<string>();
        var added = 0;
        var existed = 0;
        try
        {
            var known = _store.Docs.Select(d => d.Id).ToHashSet();
            var doc = _store.AddDocument(name, text);
            if (known.Contains(doc.Id))
                existed++;
            else
            {
                added++;
                await EmbedIfConfiguredAsync(doc);
            }
        }
        catch (Exception ex)
        {
            errors.Add($"{name}: {ex.Message}");
        }
        finally
        {
            SetBusy(false);
            Refresh();
        }

        ReportResult(added, existed, errors);
    }

    private async Task EmbedIfConfiguredAsync(KnowledgeDoc doc)
    {
        if (!_settings.IsEmbeddingConfigured)
            return;

        StatusText.Text = $"算向量: {doc.Name}({doc.Chunks.Count} 块)";
        try
        {
            await _store.EmbedDocumentAsync(doc, _settings, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // 向量算失败不该连累已入库的正文 —— 本地 BM25 仍可用。
            AppLog.Write($"知识库向量计算失败({doc.Name}): {ex.Message}");
        }
    }

    private void ReportResult(int added, int existed, List<string> errors)
    {
        var parts = new List<string>();
        if (added > 0) parts.Add($"新增 {added} 份");
        if (existed > 0) parts.Add($"已存在 {existed} 份(跳过)");
        if (errors.Count > 0) parts.Add($"失败 {errors.Count} 个");
        StatusText.Text = parts.Count > 0 ? string.Join(",", parts) : "没有变化";

        if (errors.Count > 0)
        {
            var detail = string.Join("\n", errors.Take(8));
            if (errors.Count > 8)
                detail += $"\n… 等共 {errors.Count} 个";
            MessageBox.Show(this, detail, "部分资料入库失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UploadButton.IsEnabled = !busy;
        PasteButton.IsEnabled = !busy;
        FolderButton.IsEnabled = !busy;
        ClearButton.IsEnabled = !busy;
    }

    // ---- 资料管理 ----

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
