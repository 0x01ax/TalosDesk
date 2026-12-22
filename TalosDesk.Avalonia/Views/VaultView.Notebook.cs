using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Controls;
using TalosDesk.Notes;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 代码片段页与独立笔记页:两个页共用一种卡片排法,只是字段和动作不同。
/// 片段能一键发进当前终端;笔记只存文字,不绑在任何主机上。
/// </summary>
public partial class VaultView
{
    /// <summary>当前筛选词。切页时清掉,页内增删改后保留。</summary>
    private string _notebookFilter = "";

    private void RenderSnippetsPage() => RenderNotebookPage(snippets: true);

    private void RenderNotesPage() => RenderNotebookPage(snippets: false);

    private void RenderNotebookPage(bool snippets)
    {
        var store = NotesStore.Instance;
        var total = snippets ? store.Snippets.Count : store.Notes.Count;
        if (total == 0)
        {
            if (snippets)
                RenderPlaceholder(Loc.T("还没有代码片段"),
                    Loc.T("把常用的命令、巡检脚本或配置片段存起来,一键发送到当前终端或复制。"));
            else
                RenderPlaceholder(Loc.T("还没有笔记"),
                    Loc.T("把随手记录、排障思路和交接事项存在这里;与主机的「备注」各存各的。"));
            return;
        }

        var list = new StackPanel();
        void FillList()
        {
            list.Children.Clear();
            if (snippets)
            {
                var items = NotesStore.FilterSnippets(store.Snippets, _notebookFilter).ToList();
                if (items.Count == 0)
                {
                    list.Children.Add(BuildNotebookEmptyHint(Loc.T("没有匹配的片段")));
                    return;
                }

                foreach (var item in items)
                    list.Children.Add(BuildSnippetCard(item));
            }
            else
            {
                var items = NotesStore.FilterNotes(store.Notes, _notebookFilter).ToList();
                if (items.Count == 0)
                {
                    list.Children.Add(BuildNotebookEmptyHint(Loc.T("没有匹配的笔记")));
                    return;
                }

                foreach (var item in items)
                    list.Children.Add(BuildNoteCard(item));
            }
        }

        var filterRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 12),
        };
        filterRow.Children.Add(new TextBlock
        {
            Text = Loc.T("筛选"),
            FontSize = 11,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });

        var filterBox = new TextBox
        {
            Classes = { "field" },
            Width = 240,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            Text = _notebookFilter,
        };
        filterBox.TextChanged += (_, _) =>
        {
            _notebookFilter = filterBox.Text ?? "";
            FillList();
        };
        filterRow.Children.Add(filterBox);
        PageHost.Children.Add(filterRow);

        FillList();
        PageHost.Children.Add(list);
    }

    private static Control BuildNotebookEmptyHint(string text)
    {
        var box = ViewText.Plain(text, 11.5, "TextDimBrush");
        box.Margin = new Thickness(2, 4, 0, 0);
        return box;
    }

    private static Border BuildNotebookCardShell(Control left, StackPanel actions)
    {
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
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

    private static void AddNotebookMeta(StackPanel left, DateTime updatedUtc)
    {
        var meta = ViewText.Plain(Loc.T($"更新于 {Humanize(updatedUtc.ToLocalTime())}"), 10.5, "TextFaintBrush");
        meta.Margin = new Thickness(0, 6, 0, 0);
        left.Children.Add(meta);
    }

    private Border BuildSnippetCard(SnippetRecord snippet)
    {
        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var title = ViewText.Plain(snippet.Name, 13, wrap: false);
        title.FontWeight = FontWeight.SemiBold;
        left.Children.Add(title);

        var command = new Border
        {
            Background = ThemeLookup.Brush("BgInsetBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 7, 0, 0),
            Child = ViewText.Plain(snippet.Command, 11.5, "TextBrush", mono: true),
        };
        left.Children.Add(command);

        if (!string.IsNullOrWhiteSpace(snippet.Note))
        {
            var note = ViewText.Plain(snippet.Note, 11, "TextDimBrush");
            note.Margin = new Thickness(0, 6, 0, 0);
            left.Children.Add(note);
        }

        AddNotebookMeta(left, snippet.UpdatedUtc);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
        };
        actions.Children.Add(BuildGhostButton(Loc.T("发送到终端"), () => SendSnippetToTerminal(snippet)));
        actions.Children.Add(BuildGhostButton(Loc.T("复制"), () => CopyNotebookText(snippet.Command, Loc.T("片段已复制"))));
        actions.Children.Add(BuildGhostButton(Loc.T("编辑"), () => EditSnippet(snippet)));
        actions.Children.Add(BuildGhostButton(Loc.T("删除"), () => DeleteSnippet(snippet)));
        SpaceActions(actions);

        return BuildNotebookCardShell(left, actions);
    }

    private Border BuildNoteCard(NoteRecord note)
    {
        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var title = ViewText.Plain(note.Title, 13, wrap: false);
        title.FontWeight = FontWeight.SemiBold;
        left.Children.Add(title);

        var content = new Border
        {
            Background = ThemeLookup.Brush("BgInsetBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 7, 0, 0),
            Child = ViewText.Plain(note.Content, 11.5, "TextBrush"),
        };
        left.Children.Add(content);

        AddNotebookMeta(left, note.UpdatedUtc);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
        };
        actions.Children.Add(BuildGhostButton(Loc.T("复制"), () => CopyNotebookText(note.Content, Loc.T("笔记已复制"))));
        actions.Children.Add(BuildGhostButton(Loc.T("编辑"), () => EditNote(note)));
        actions.Children.Add(BuildGhostButton(Loc.T("删除"), () => DeleteNote(note)));
        SpaceActions(actions);

        return BuildNotebookCardShell(left, actions);
    }

    private void SendSnippetToTerminal(SnippetRecord snippet)
    {
        var input = NotesStore.ToTerminalInput(snippet.Command);
        if (input.Length > 0)
            SendToTerminalRequested?.Invoke(input);
    }

    private async void CopyNotebookText(string text, string doneMessage)
    {
        if (string.IsNullOrEmpty(text))
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        try
        {
            await clipboard.SetTextAsync(text);
            ShowPageFlash(doneMessage, true);
        }
        catch
        {
            ShowPageFlash(Loc.T("剪贴板被占用"), false);
        }
    }

    private async void AddSnippet()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var draft = await NotebookDialog.TryAskSnippetAsync(owner, null);
        if (draft is null)
            return;

        NotesStore.Instance.AddSnippet(draft.Name, draft.Command, draft.Note);
        RefreshNotebook();
    }

    private async void EditSnippet(SnippetRecord snippet)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var draft = await NotebookDialog.TryAskSnippetAsync(owner, snippet);
        if (draft is null)
            return;

        NotesStore.Instance.UpdateSnippet(snippet.Id, draft.Name, draft.Command, draft.Note);
        RefreshNotebook();
    }

    private async void DeleteSnippet(SnippetRecord snippet)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        if (!await ConfirmDialog.AskAsync(owner, Loc.T("删除代码片段"), Loc.T($"删除代码片段「{snippet.Name}」?")))
            return;

        NotesStore.Instance.RemoveSnippet(snippet.Id);
        RefreshNotebook();
    }

    private async void AddNote()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var draft = await NotebookDialog.TryAskNoteAsync(owner, null);
        if (draft is null)
            return;

        NotesStore.Instance.AddNote(draft.Title, draft.Content);
        RefreshNotebook();
    }

    private async void EditNote(NoteRecord note)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var draft = await NotebookDialog.TryAskNoteAsync(owner, note);
        if (draft is null)
            return;

        NotesStore.Instance.UpdateNote(note.Id, draft.Title, draft.Content);
        RefreshNotebook();
    }

    private async void DeleteNote(NoteRecord note)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        if (!await ConfirmDialog.AskAsync(owner, Loc.T("删除笔记"), Loc.T($"删除笔记「{note.Title}」?")))
            return;

        NotesStore.Instance.RemoveNote(note.Id);
        RefreshNotebook();
    }

    private void RefreshNotebook()
    {
        if (CurrentSection is not (VaultSection.Snippets or VaultSection.Notes))
            return;

        BuildToolbar();
        PageHost.Children.Clear();
        RenderNotebookPage(CurrentSection == VaultSection.Snippets);
    }
}
