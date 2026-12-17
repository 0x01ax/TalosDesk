using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using TalosDesk.Agent.Knowledge;
using TalosDesk.Controls;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 知识库管理:上传 / 粘贴 / 拖拽 / 整文件夹 → 解析分块入库 → 列表管理。
/// 检索本身在对话里由 search_knowledge 工具完成,这里只管资料进出。
///
/// 三种导入入口最终都汇到同一条管线:展开文件夹 → 筛支持的格式 →
/// 逐个解析入库(同内容幂等去重)→ 配了 embedding 再算向量。
/// 批量导入不再逐个弹窗打断,最后一次性汇总「新增/已存在/失败」。
/// 对齐 WPF 壳 Agent/Knowledge/KnowledgeWindow。
/// </summary>
internal sealed class KnowledgeWindow : Window
{
    private readonly Settings _settings;
    private readonly KnowledgeStore _store = KnowledgeStore.Load();
    private bool _busy;
    private bool _clearArmed;

    private readonly StackPanel _docList = new();
    private readonly StackPanel _lessonList = new();
    private readonly Border _lessonSection;
    private readonly TextBox _statusText;
    private readonly TextBox _hintText;
    private readonly Button _uploadButton;
    private readonly Button _pasteButton;
    private readonly Button _folderButton;
    private readonly Button _clearButton;

    public KnowledgeWindow(Settings settings)
    {
        _settings = settings;

        Title = Loc.T("知识库");
        Width = 680;
        Height = 560;
        MinWidth = 520;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeLookup.Brush("BgBrush");
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorations = WindowDecorations.BorderOnly;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        root.Children.Add(new ChromeBar { ShowMaximize = false });

        // ---- 工具行:三种导入入口 + 清空 + 状态 ----
        var tools = new Grid { Margin = new Thickness(16, 12, 16, 8) };
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetRow(tools, 1);
        root.Children.Add(tools);

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        tools.Children.Add(actions);

        _uploadButton = ToolButton(Loc.T("上传资料…"), primary: true);
        _uploadButton.Click += async (_, _) => await OnUploadAsync();
        actions.Children.Add(_uploadButton);

        _pasteButton = ToolButton(Loc.T("粘贴文本…"));
        _pasteButton.Click += async (_, _) => await OnPasteAsync();
        actions.Children.Add(_pasteButton);

        _folderButton = ToolButton(Loc.T("导入文件夹…"));
        _folderButton.Click += async (_, _) => await OnImportFolderAsync();
        actions.Children.Add(_folderButton);

        _clearButton = ToolButton(Loc.T("清空知识库"), margin: new Thickness(12, 0, 0, 0));
        _clearButton.Click += OnClear;
        actions.Children.Add(_clearButton);

        _statusText = ViewText.Plain("", 11.5, "TextDimBrush", wrap: false);
        _statusText.HorizontalAlignment = HorizontalAlignment.Right;
        _statusText.VerticalAlignment = VerticalAlignment.Center;
        _statusText.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(_statusText, 1);
        tools.Children.Add(_statusText);

        // ---- 文档清单 ----
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(16, 0, 16, 8),
            Content = _docList,
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        // ---- 习得守则:助手自我升级的行为层,可停用/删除 = 可回滚 ----
        var lessonStack = new StackPanel();
        lessonStack.Children.Add(new TextBlock
        {
            Text = Loc.T("习得守则"),
            FontSize = 10.5,
            Margin = new Thickness(0, 4, 0, 4),
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
        });
        lessonStack.Children.Add(new ScrollViewer
        {
            MaxHeight = 110,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _lessonList,
        });

        _lessonSection = new Border
        {
            Padding = new Thickness(16, 0, 16, 8),
            Child = lessonStack,
        };
        Grid.SetRow(_lessonSection, 3);
        root.Children.Add(_lessonSection);

        // ---- 底部说明 ----
        _hintText = ViewText.Plain("", 11.5, "TextFaintBrush");
        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Padding = new Thickness(16, 10),
            Child = _hintText,
        };
        Grid.SetRow(footer, 4);
        root.Children.Add(footer);

        Content = root;

        // 文件、文件夹直接拖进窗口即可入库。
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, OnDragOver);
        DragDrop.AddDropHandler(this, OnDrop);

        Refresh();
    }

    private static Button ToolButton(string text, bool primary = false, Thickness? margin = null)
    {
        var button = new Button
        {
            Classes = { primary ? "primary" : "dialog" },
            Content = text,
            Margin = margin ?? default,
        };
        AutomationProperties.SetName(button, text);
        return button;
    }

    // ---- 刷新 ----

    private void Refresh()
    {
        _docList.Children.Clear();

        if (_store.Docs.Count == 0)
        {
            var empty = ViewText.Plain(
                Loc.T("还没有资料。点上方按钮上传/粘贴,或把文件、文件夹直接拖进来。助手回答时会先检索这里。"),
                12, "TextDimBrush");
            empty.Margin = new Thickness(0, 8, 0, 0);
            _docList.Children.Add(empty);
        }

        foreach (var doc in _store.Docs.OrderByDescending(d => d.AddedUtc))
            _docList.Children.Add(BuildRow(doc));

        _statusText.Text = Loc.T($"{_store.Docs.Count} 份资料 · {_store.ChunkCount} 块");
        _hintText.Text = _settings.IsEmbeddingConfigured
            ? Loc.T("支持 txt/md/log/csv/json/xml/yaml/ini/html/pdf/docx;可拖拽文件或文件夹入库。已配置 embedding,检索为语义 + 关键词混合。")
            : Loc.T("支持 txt/md/log/csv/json/xml/yaml/ini/html/pdf/docx;可拖拽文件或文件夹入库。当前为本地关键词检索;在设置 → 模型里配置 embedding 可升级为语义检索。");

        RefreshLessons();
    }

    private void RefreshLessons()
    {
        var store = LessonStore.Load();
        // 一条守则都没有时整段藏掉,不占位。
        _lessonSection.IsVisible = store.Lessons.Count > 0;
        _lessonList.Children.Clear();
        foreach (var lesson in store.Lessons.OrderByDescending(l => l.AddedUtc))
            _lessonList.Children.Add(BuildLessonRow(store, lesson));
    }

    private Border BuildLessonRow(LessonStore store, Lesson lesson)
    {
        var text = ViewText.Plain(
            lesson.Enabled ? lesson.Text : lesson.Text + Loc.T("(已停用)"),
            11.5, lesson.Enabled ? "TextDimBrush" : "TextFaintBrush");
        text.VerticalAlignment = VerticalAlignment.Center;

        var toggle = new Button
        {
            Classes = { "flat" },
            Content = lesson.Enabled ? Loc.T("停用") : Loc.T("启用"),
        };
        toggle.Click += (_, _) =>
        {
            store.SetEnabled(lesson.Id, !lesson.Enabled);
            RefreshLessons();
        };

        var remove = new Button
        {
            Classes = { "flat" },
            Content = Loc.T("删除"),
            Margin = new Thickness(6, 0, 0, 0),
        };
        remove.Click += (_, _) =>
        {
            store.Remove(lesson.Id);
            RefreshLessons();
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(toggle);
        actions.Children.Add(remove);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(actions);

        return new Border { Child = grid, Margin = new Thickness(0, 0, 0, 4) };
    }

    private Border BuildRow(KnowledgeDoc doc)
    {
        var name = ViewText.Plain(doc.Name, 12.5);
        var meta = ViewText.Plain(
            Loc.T($"{doc.Chunks.Count} 块 · {doc.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm}"),
            11, "TextFaintBrush");
        meta.Margin = new Thickness(0, 2, 0, 0);

        var info = new StackPanel();
        info.Children.Add(name);
        info.Children.Add(meta);

        var remove = new Button
        {
            Classes = { "dialog" },
            Content = Loc.T("删除"),
            Tag = doc.Id,
            VerticalAlignment = VerticalAlignment.Center,
        };
        remove.Click += OnRemoveDoc;

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(info);
        Grid.SetColumn(remove, 1);
        grid.Children.Add(remove);

        return new Border
        {
            Child = grid,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 8, 8),
            Margin = new Thickness(0, 0, 0, 6),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Background = ThemeLookup.Brush("BgElevBrush"),
        };
    }

    // ---- 导入入口 ----

    private async Task OnUploadAsync()
    {
        if (_busy)
            return;

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            return;

        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Loc.T("选择要入库的资料"),
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType(Loc.T("支持的资料"))
                {
                    Patterns = DocumentParser.SupportedExtensions.Select(e => "*" + e).ToArray(),
                },
                FilePickerFileTypes.All,
            },
        });
        if (files.Count == 0)
            return;

        var paths = files.Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .ToArray();
        await ImportPathsAsync(paths);
    }

    private async Task OnImportFolderAsync()
    {
        if (_busy)
            return;

        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            return;

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("选择要批量入库的文件夹(递归导入支持的格式)"),
            AllowMultiple = false,
        });
        if (folders.Count == 0)
            return;

        var paths = folders.Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => p!)
            .ToArray();
        await ImportPathsAsync(paths);
    }

    private async Task OnPasteAsync()
    {
        if (_busy)
            return;

        var paste = await PasteTextDialog.AskAsync(this);
        if (paste is not { } entry)
            return;

        await ImportTextAsync(entry.Name, entry.Text);
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = !_busy && RemoteDrag.HasLocalFiles(e.DataTransfer)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var paths = RemoteDrag.LocalFilesOf(e.DataTransfer);
        if (paths.Length > 0)
            await ImportPathsAsync(paths);
    }

    // ---- 统一导入管线 ----

    /// <summary>展开文件夹、筛出支持的文件,交给导入主循环。</summary>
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
            _statusText.Text = Loc.T("没有可入库的文件(格式不支持)");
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
                _statusText.Text = Loc.T($"解析中: {name}");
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

        _statusText.Text = Loc.T($"算向量: {doc.Name}({doc.Chunks.Count} 块)");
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
        if (added > 0) parts.Add(Loc.T($"新增 {added} 份"));
        if (existed > 0) parts.Add(Loc.T($"已存在 {existed} 份(跳过)"));
        if (errors.Count > 0) parts.Add(Loc.T($"失败 {errors.Count} 个"));
        _statusText.Text = parts.Count > 0 ? string.Join(",", parts) : Loc.T("没有变化");

        if (errors.Count > 0)
        {
            var detail = string.Join("\n", errors.Take(8));
            if (errors.Count > 8)
                detail += Loc.T($"\n… 等共 {errors.Count} 个");
            _ = MessageDialog.ShowAsync(this, Loc.T("部分资料入库失败"), detail);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        _uploadButton.IsEnabled = !busy;
        _pasteButton.IsEnabled = !busy;
        _folderButton.IsEnabled = !busy;
        _clearButton.IsEnabled = !busy;
    }

    // ---- 资料管理 ----

    private void OnRemoveDoc(object? sender, RoutedEventArgs e)
    {
        if (_busy || sender is not Button { Tag: string id })
            return;

        _store.RemoveDocument(id);
        Refresh();
    }

    /// <summary>清空是两步:第一下把按钮变成「确认清空?」,再一下才真清。</summary>
    private void OnClear(object? sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (!_clearArmed)
        {
            _clearArmed = true;
            _clearButton.Content = Loc.T("确认清空?");
            return;
        }

        _clearArmed = false;
        _clearButton.Content = Loc.T("清空知识库");
        _store.Clear();
        Refresh();
    }
}
