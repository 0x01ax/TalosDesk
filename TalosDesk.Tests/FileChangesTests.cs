using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 变更文件记录(Qoder 式「变更文件」条)的纯逻辑:行数/增删统计、
/// SFTP 意图翻译、同文件合并、旧存档历史回放、会话往返与新增文案。
/// </summary>
public class FileChangesTests
{
    private static ToolCall Call(string name, string args, string id = "t1") => new()
    {
        Id = id,
        Function = new FunctionCall { Name = name, Arguments = args },
    };

    // ---- 行数与 diff ----

    [Theory]
    [InlineData(null, 0)]
    [InlineData("", 0)]
    [InlineData("a", 1)]
    [InlineData("a\n", 1)]
    [InlineData("a\nb", 2)]
    [InlineData("a\nb\n", 2)]
    [InlineData("a\n\n", 2)]
    public void CountLinesIgnoresTrailingNewline(string? text, int expected)
    {
        Assert.Equal(expected, FileChanges.CountLines(text));
    }

    [Fact]
    public void DiffLinesCountsCommonHeadAndTail()
    {
        Assert.Equal((0, 0), FileChanges.DiffLines("a\nb\nc", "a\nb\nc"));
        Assert.Equal((1, 1), FileChanges.DiffLines("a\nold\nc", "a\nnew\nc"));
        Assert.Equal((2, 0), FileChanges.DiffLines("a", "a\nb\nc"));
        Assert.Equal((0, 2), FileChanges.DiffLines("a\nb\nc", "a"));
        // CRLF 与 LF 视为同一行,不因换行符风格多算增删。
        Assert.Equal((0, 0), FileChanges.DiffLines("a\r\nb\r\n", "a\nb\n"));
    }

    // ---- 意图翻译 ----

    [Fact]
    public void WriteIntentBecomesAddOrModifyWithContentLines()
    {
        var create = FileChanges.FromToolCall(Call("sftp_write",
            """{"session":"prod","path":"/etc/cfg","content":"a\nb\n","overwrite":false}"""));
        Assert.NotNull(create);
        Assert.Equal("/etc/cfg", create!.Path);
        Assert.Equal("prod", create.Session);
        Assert.Equal(FileChangeKind.Added, create.Kind);
        Assert.Equal(2, create.Added);
        Assert.Equal(0, create.Removed);
        Assert.True(create.IsAccepted);

        var overwrite = FileChanges.FromToolCall(Call("sftp_write",
            """{"session":"prod","path":"/etc/cfg","content":"x\ny\nz"}"""));
        Assert.NotNull(overwrite);
        Assert.Equal(FileChangeKind.Modified, overwrite!.Kind);
        Assert.Equal(3, overwrite.Added);
    }

    [Fact]
    public void DeleteRenameDownloadMapToKinds()
    {
        var del = FileChanges.FromToolCall(Call("sftp_delete",
            """{"session":"s","path":"/tmp/old.log"}"""));
        Assert.Equal(FileChangeKind.Deleted, del!.Kind);
        Assert.Equal("/tmp/old.log", del.Path);

        var rename = FileChanges.FromToolCall(Call("sftp_rename",
            """{"session":"s","old_path":"/tmp/a","new_path":"/tmp/b"}"""));
        Assert.Equal(FileChangeKind.Renamed, rename!.Kind);
        Assert.Equal("/tmp/b", rename.Path);
        Assert.Equal("/tmp/a", rename.OldPath);

        var download = FileChanges.FromToolCall(Call("sftp_download",
            """{"session":"s","remote_path":"/etc/cfg","local_path":"C:\\tmp\\cfg"}"""));
        Assert.Equal("C:\\tmp\\cfg", download!.Path);
        Assert.Equal(FileChangeKind.Modified, download.Kind);
    }

    [Theory]
    [InlineData("sftp_list", """{"session":"s","path":"/etc"}""")]
    [InlineData("sftp_read", """{"session":"s","path":"/etc/cfg"}""")]
    [InlineData("sftp_mkdir", """{"session":"s","path":"/etc/newdir"}""")]
    [InlineData("run_command", """{"session":"s","command":"ls"}""")]
    [InlineData("sftp_write", """{"session":"s","path":"/x"}""")]
    public void NonChangingOrMalformedCallsProduceNoRecord(string name, string args)
    {
        Assert.Null(FileChanges.FromToolCall(Call(name, args)));
    }

    // ---- 合并 ----

    [Fact]
    public void MergeReplacesSameSessionAndPathInPlace()
    {
        var list = new List<FileChange>();
        FileChanges.Merge(list, new FileChange { Path = "/a", Session = "s1", Kind = FileChangeKind.Added, Added = 5 });
        FileChanges.Merge(list, new FileChange { Path = "/b", Session = "s1", Kind = FileChangeKind.Modified, Added = 1 });
        FileChanges.Merge(list, new FileChange { Path = "/a", Session = "s1", Kind = FileChangeKind.Modified, Added = 2, Removed = 1 });

        Assert.Equal(2, list.Count);
        Assert.Equal("/a", list[0].Path);
        Assert.Equal(FileChangeKind.Modified, list[0].Kind);
        Assert.Equal(2, list[0].Added);
        Assert.Equal(1, list[0].Removed);
        Assert.Equal("/b", list[1].Path);
    }

    [Fact]
    public void MergeKeepsSamePathAcrossDifferentSessionsSeparate()
    {
        var list = new List<FileChange>();
        FileChanges.Merge(list, new FileChange { Path = "/etc/cfg", Session = "s1" });
        FileChanges.Merge(list, new FileChange { Path = "/etc/cfg", Session = "s2" });

        Assert.Equal(2, list.Count);
    }

    [Fact]
    public void RenameMergesIntoOldPathEntryKeepingSingleRow()
    {
        var list = new List<FileChange>();
        FileChanges.Merge(list, new FileChange { Path = "/a", Session = "s", Kind = FileChangeKind.Modified, Added = 3 });
        FileChanges.Merge(list, new FileChange { Path = "/b", OldPath = "/a", Session = "s", Kind = FileChangeKind.Renamed });

        Assert.Single(list);
        Assert.Equal("/b", list[0].Path);
        Assert.Equal("/a", list[0].OldPath);
        Assert.Equal(FileChangeKind.Renamed, list[0].Kind);
    }

    [Fact]
    public void DeniedOperationOverridesStatusOfTheRow()
    {
        var list = new List<FileChange>();
        FileChanges.Merge(list, new FileChange { Path = "/a", Session = "s", Kind = FileChangeKind.Added, Added = 3 });
        FileChanges.Merge(list, new FileChange
        {
            Path = "/a",
            Session = "s",
            Kind = FileChangeKind.Modified,
            Status = FileChangeStatus.Denied,
        });

        Assert.Single(list);
        Assert.True(list[0].IsDenied);
        Assert.False(list[0].IsAccepted);
    }

    // ---- 旧存档历史回放 ----

    [Fact]
    public void FromHistoryRebuildsStatusFromToolResults()
    {
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = "改配置" },
            new()
            {
                Role = "assistant",
                ToolCalls = new List<ToolCall>
                {
                    Call("sftp_write", """{"session":"s","path":"/etc/a","content":"1\n2\n"}""", "t-ok"),
                    Call("sftp_delete", """{"session":"s","path":"/etc/b"}""", "t-denied"),
                    Call("sftp_write", """{"session":"s","path":"/etc/c","content":"x\n"}""", "t-fail"),
                    Call("sftp_read", """{"session":"s","path":"/etc/d"}""", "t-read"),
                },
            },
            new() { Role = "tool", ToolCallId = "t-ok", Content = "已写入 /etc/a(4 字节)" },
            new() { Role = "tool", ToolCallId = "t-denied", Content = "用户拒绝了这次操作" },
            new() { Role = "tool", ToolCallId = "t-fail", Content = "文件操作失败: 权限不足" },
            new() { Role = "tool", ToolCallId = "t-read", Content = "config text" },
        };

        var changes = FileChanges.FromHistory(history);

        Assert.Equal(3, changes.Count);
        Assert.Equal(FileChangeStatus.Accepted, changes[0].Status);
        Assert.Equal("/etc/a", changes[0].Path);
        Assert.Equal(2, changes[0].Added);
        Assert.True(changes[1].IsDenied);
        Assert.Equal(FileChangeKind.Deleted, changes[1].Kind);
        Assert.True(changes[2].IsFailed);
        Assert.Equal("/etc/c", changes[2].Path);
    }

    [Fact]
    public void FromHistoryMarksDeniedByResultText()
    {
        var history = new List<ChatMessage>
        {
            new()
            {
                Role = "assistant",
                ToolCalls = new List<ToolCall> { Call("sftp_write", """{"session":"s","path":"/etc/a","content":"x"}""") },
            },
            new() { Role = "tool", ToolCallId = "t1", Content = "用户拒绝了这次操作" },
        };

        var changes = FileChanges.FromHistory(history);
        Assert.Single(changes);
        Assert.True(changes[0].IsDenied);
    }

    // ---- 文件名 ----

    [Theory]
    [InlineData("/etc/nginx/nginx.conf", "nginx.conf")]
    [InlineData("C:\\Users\\a\\Desktop\\x.txt", "x.txt")]
    [InlineData("/tmp/dir/", "dir")]
    [InlineData("single.txt", "single.txt")]
    public void FileNameOfTakesLastSegment(string path, string expected)
    {
        Assert.Equal(expected, FileChanges.FileNameOf(path));
    }

    // ---- 会话存档往返 ----

    [Fact]
    public void ChatSessionRoundTripsChanges()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "变更往返",
                CreatedUtc = DateTime.UtcNow,
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "改配置" } },
                Changes = new List<FileChange>
                {
                    new()
                    {
                        Path = "/etc/nginx/nginx.conf",
                        Session = "prod",
                        Kind = FileChangeKind.Modified,
                        Added = 83,
                        Removed = 36,
                        Status = FileChangeStatus.Accepted,
                    },
                    new()
                    {
                        Path = "/tmp/old.log",
                        Session = "prod",
                        Kind = FileChangeKind.Deleted,
                        Status = FileChangeStatus.Denied,
                    },
                },
            });

            var loaded = ChatStore.Load(id);
            Assert.NotNull(loaded);
            Assert.NotNull(loaded!.Changes);
            Assert.Equal(2, loaded.Changes!.Count);
            Assert.Equal("/etc/nginx/nginx.conf", loaded.Changes[0].Path);
            Assert.Equal(83, loaded.Changes[0].Added);
            Assert.Equal(36, loaded.Changes[0].Removed);
            Assert.Equal(FileChangeKind.Modified, loaded.Changes[0].Kind);
            Assert.True(loaded.Changes[0].IsAccepted);
            Assert.True(loaded.Changes[1].IsDenied);
            Assert.Equal(FileChangeKind.Deleted, loaded.Changes[1].Kind);
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    [Fact]
    public void ChatSessionEmptyChangesSurviveAsCleared()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "无变更",
                CreatedUtc = DateTime.UtcNow,
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "你好" } },
                Changes = new List<FileChange>(),
            });

            var loaded = ChatStore.Load(id);
            Assert.NotNull(loaded?.Changes);
            Assert.Empty(loaded!.Changes!);
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    // ---- 新增文案 ----

    [Fact]
    public void ChangesPanelStringsTranslate()
    {
        Assert.Equal("Changed files", Loc.Translate("变更文件", true));
        Assert.Equal("Accepted", Loc.Translate("已接受", true));
        Assert.Equal("Failed", Loc.Translate("失败", true));
        Assert.Equal("3/5 accepted", Loc.Translate("3/5 已接受", true));
    }
}
