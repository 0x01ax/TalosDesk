using System.IO;
using TalosDesk.Notes;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 代码片段与独立笔记库:增删改、落盘往返、损坏文件容错、筛选、终端输入转换。
/// 全部落临时目录,不碰用户目录里的那份。
/// </summary>
public class NotesStoreTests
{
    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "talos-notes-" + Guid.NewGuid().ToString("N"), "notes.json");

    private static void Cleanup(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
        catch
        {
            // 临时目录清不掉不影响断言。
        }
    }

    [Fact]
    public void NewStoreStartsEmpty()
    {
        var path = TempPath();
        try
        {
            var store = new NotesStore(path);
            Assert.Empty(store.Snippets);
            Assert.Empty(store.Notes);
            Assert.False(File.Exists(path));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void AddSnippetTrimsAndPrepend()
    {
        var path = TempPath();
        try
        {
            var store = new NotesStore(path);
            var first = store.AddSnippet("  看磁盘  ", "  df -h  ", "  巡检用  ");
            var second = store.AddSnippet("看内存", "free -m");

            Assert.Equal("看磁盘", first.Name);
            Assert.Equal("df -h", first.Command);
            Assert.Equal("巡检用", first.Note);
            Assert.Equal("", second.Note);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(first.Id, store.Snippets[1].Id);
            Assert.Equal(second.Id, store.Snippets[0].Id);
            Assert.True(first.UpdatedUtc > DateTime.UtcNow.AddMinutes(-1));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void UpdateAndRemoveSnippet()
    {
        var path = TempPath();
        try
        {
            var store = new NotesStore(path);
            var item = store.AddSnippet("旧名", "echo 1");
            var before = item.UpdatedUtc;

            Assert.True(store.UpdateSnippet(item.Id, "新名", "echo 2", "备注"));
            Assert.Equal("新名", item.Name);
            Assert.Equal("echo 2", item.Command);
            Assert.Equal("备注", item.Note);
            Assert.True(item.UpdatedUtc >= before);

            Assert.False(store.UpdateSnippet("missing", "x", "y"));
            Assert.False(store.RemoveSnippet("missing"));
            Assert.True(store.RemoveSnippet(item.Id));
            Assert.Empty(store.Snippets);
            Assert.False(store.RemoveSnippet(item.Id));
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void AddUpdateRemoveNote()
    {
        var path = TempPath();
        try
        {
            var store = new NotesStore(path);
            var note = store.AddNote("  割接步骤  ", "  1. 备份\n2. 切换  ");
            Assert.Equal("割接步骤", note.Title);
            Assert.Equal("1. 备份\n2. 切换", note.Content);

            Assert.True(store.UpdateNote(note.Id, "割接步骤 v2", "补充回滚"));
            Assert.Equal("割接步骤 v2", note.Title);
            Assert.Equal("补充回滚", note.Content);

            Assert.False(store.UpdateNote("missing", "x", "y"));
            Assert.False(store.RemoveNote("missing"));
            Assert.True(store.RemoveNote(note.Id));
            Assert.Empty(store.Notes);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void SaveAndLoadRoundTrip()
    {
        var path = TempPath();
        try
        {
            var store = new NotesStore(path);
            var snippet = store.AddSnippet("命令片段", "printf \"a\\nb\"\nuname -a", "含引号与换行");
            var note = store.AddNote("标题", "正文第一行\n正文第二行");

            var reloaded = new NotesStore(path);
            var loadedSnippet = Assert.Single(reloaded.Snippets);
            Assert.Equal(snippet.Id, loadedSnippet.Id);
            Assert.Equal(snippet.Name, loadedSnippet.Name);
            Assert.Equal(snippet.Command, loadedSnippet.Command);
            Assert.Equal(snippet.Note, loadedSnippet.Note);

            var loadedNote = Assert.Single(reloaded.Notes);
            Assert.Equal(note.Id, loadedNote.Id);
            Assert.Equal(note.Title, loadedNote.Title);
            Assert.Equal(note.Content, loadedNote.Content);
            Assert.Equal(note.UpdatedUtc, loadedNote.UpdatedUtc);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void CorruptFileLoadsEmptyWithoutThrowing()
    {
        var path = TempPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ not valid json");

            var store = new NotesStore(path);
            Assert.Empty(store.Snippets);
            Assert.Empty(store.Notes);

            // 坏档后仍可继续写入。
            store.AddSnippet("可用", "ls");
            Assert.Single(new NotesStore(path).Snippets);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void LoadSkipsEntriesWithoutId()
    {
        var path = TempPath();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, """
                {
                  "snippets": [ { "id": "", "name": "无主" }, { "id": "abc", "name": "有效", "command": "ls" } ],
                  "notes": [ { "id": "", "title": "无主" }, { "id": "def", "title": "有效笔记", "content": "内容" } ]
                }
                """);

            var store = new NotesStore(path);
            Assert.Equal("abc", Assert.Single(store.Snippets).Id);
            Assert.Equal("def", Assert.Single(store.Notes).Id);
        }
        finally
        {
            Cleanup(path);
        }
    }

    [Fact]
    public void FilterSnippetsMatchesAllFieldsIgnoringCase()
    {
        var snippets = new[]
        {
            new SnippetRecord { Id = "1", Name = "Disk Check", Command = "df -h", Note = "巡检" },
            new SnippetRecord { Id = "2", Name = "内存", Command = "free -M", Note = "MEMORY usage" },
            new SnippetRecord { Id = "3", Name = "日志", Command = "tail -f /var/log/syslog", Note = "" },
        };

        Assert.Equal(3, NotesStore.FilterSnippets(snippets, null).Count());
        Assert.Equal(3, NotesStore.FilterSnippets(snippets, "   ").Count());
        Assert.Equal("1", Assert.Single(NotesStore.FilterSnippets(snippets, "disk")).Id);
        Assert.Equal("1", Assert.Single(NotesStore.FilterSnippets(snippets, "DF -H")).Id);
        Assert.Equal("2", Assert.Single(NotesStore.FilterSnippets(snippets, "memory")).Id);
        Assert.Equal("3", Assert.Single(NotesStore.FilterSnippets(snippets, "SYSLOG")).Id);
        Assert.Empty(NotesStore.FilterSnippets(snippets, "不存在"));
    }

    [Fact]
    public void FilterNotesMatchesTitleAndContentIgnoringCase()
    {
        var notes = new[]
        {
            new NoteRecord { Id = "1", Title = "Edge Gateway", Content = "NAT rules" },
            new NoteRecord { Id = "2", Title = "机房巡检", Content = "先看机柜温度" },
        };

        Assert.Equal(2, NotesStore.FilterNotes(notes, "").Count());
        Assert.Equal("1", Assert.Single(NotesStore.FilterNotes(notes, "gateway")).Id);
        Assert.Equal("1", Assert.Single(NotesStore.FilterNotes(notes, "nat")).Id);
        Assert.Equal("2", Assert.Single(NotesStore.FilterNotes(notes, "温度")).Id);
        Assert.Empty(NotesStore.FilterNotes(notes, "missing"));
    }

    [Fact]
    public void ToTerminalInputNormalizesNewlinesAndAppendsEnter()
    {
        Assert.Equal("ls\r", NotesStore.ToTerminalInput("ls"));
        Assert.Equal("ls\r", NotesStore.ToTerminalInput("ls\n"));
        Assert.Equal("ls\r", NotesStore.ToTerminalInput("ls\r\n\r\n"));
        Assert.Equal("a\rb\rc\r", NotesStore.ToTerminalInput("a\nb\nc"));
        Assert.Equal("a\rb\r", NotesStore.ToTerminalInput("a\r\nb"));
        Assert.Equal("a\rb\r", NotesStore.ToTerminalInput("a\rb"));
        Assert.Equal("", NotesStore.ToTerminalInput(""));
        Assert.Equal("", NotesStore.ToTerminalInput("\n\n"));
    }
}
