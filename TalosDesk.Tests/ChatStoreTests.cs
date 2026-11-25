using System.IO;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 对话存档往返:消息(含工具调用/思考原文)序列化后原样读回。
/// 用 test- 前缀的独立 id,测完即删,不碰用户真实对话。
/// </summary>
public class ChatStoreTests
{
    [Fact]
    public void SessionRoundTripsWithToolsAndThinking()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            var session = new ChatSession
            {
                Id = id,
                Title = "查负载",
                CreatedUtc = DateTime.UtcNow,
                Messages = new List<ChatMessage>
                {
                    new() { Role = "user", Content = "看看负载" },
                    new()
                    {
                        Role = "assistant",
                        Content = "我来执行",
                        Reasoning = "先 uptime",
                        ThinkingRaw = """[{"type":"thinking","thinking":"先 uptime","signature":"sig"}]""",
                        ToolCalls = new List<ToolCall>
                        {
                            new() { Id = "t1", Function = new FunctionCall { Name = "run_command", Arguments = """{"command":"uptime","session":"s1"}""" } },
                        },
                    },
                    new() { Role = "tool", ToolCallId = "t1", Content = "up 3 days" },
                },
            };

            ChatStore.Save(session);
            var loaded = ChatStore.Load(id);

            Assert.NotNull(loaded);
            Assert.Equal("查负载", loaded!.Title);
            Assert.Equal(3, loaded.Messages.Count);
            Assert.Equal("先 uptime", loaded.Messages[1].Reasoning);
            Assert.Contains("sig", loaded.Messages[1].ThinkingRaw);
            Assert.Equal("run_command", loaded.Messages[1].ToolCalls![0].Function.Name);
            Assert.Equal("""{"command":"uptime","session":"s1"}""", loaded.Messages[1].ToolCalls![0].Function.Arguments);
            Assert.Equal("t1", loaded.Messages[2].ToolCallId);
            Assert.True(loaded.UpdatedUtc >= loaded.CreatedUtc);
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    [Fact]
    public void SavedSessionAppearsInListThenDisappearsAfterDelete()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "列表可见性",
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "问" } },
            });

            Assert.Contains(ChatStore.List(), s => s.Id == id && s.Title == "列表可见性" && s.MessageCount == 1);

            ChatStore.Delete(id);
            Assert.DoesNotContain(ChatStore.List(), s => s.Id == id);
            Assert.Null(ChatStore.Load(id));
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    [Fact]
    public void TitleComesFromFirstUserMessageTruncated()
    {
        var messages = new List<ChatMessage>
        {
            new() { Role = "assistant", Content = "先说话的是助手也不算" },
            new() { Role = "user", Content = string.Concat(Enumerable.Repeat("长", 50)) },
        };

        var title = ChatStore.TitleFrom(messages);
        Assert.Equal(new string('长', 30) + "…", title);
    }

    [Fact]
    public void TitleFallsBackWhenNoUserText() =>
        Assert.Equal("新对话", ChatStore.TitleFrom(new List<ChatMessage>()));

    [Fact]
    public void MultilineTitleIsFlattened()
    {
        var title = ChatStore.TitleFrom(new List<ChatMessage>
        {
            new() { Role = "user", Content = "第一行\n第二行" },
        });
        Assert.Equal("第一行 第二行", title);
    }

    [Fact]
    public void PathTraversalInIdIsSanitized()
    {
        // id 里的路径字符被剥掉:不会写到 chats 目录外面。
        var evil = ".." + Path.DirectorySeparatorChar + "test-escape-" + Guid.NewGuid().ToString("N")[..6];
        try
        {
            ChatStore.Save(new ChatSession { Id = evil, Title = "穿越" });

            var files = Directory.Exists(ChatStore.Directory)
                ? Directory.GetFiles(ChatStore.Directory, "*.json")
                : Array.Empty<string>();
            Assert.All(files, f => Assert.StartsWith(ChatStore.Directory, f));
            Assert.False(File.Exists(Path.Combine(Settings.Directory, "test-escape-.json")));
        }
        finally
        {
            ChatStore.Delete(evil);
        }
    }

    [Fact]
    public void NewIdsAreUnique()
    {
        var ids = Enumerable.Range(0, 50).Select(_ => ChatStore.NewId()).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void ListReflectsResavedTitleNotStaleCache()
    {
        // 摘要缓存必须被 Save 主动失效:同 id 改标题后再 List 不能拿旧的。
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "旧标题",
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "问" } },
            });
            Assert.Contains(ChatStore.List(), s => s.Id == id && s.Title == "旧标题");

            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "新标题",
                Messages = new List<ChatMessage>
                {
                    new() { Role = "user", Content = "问" },
                    new() { Role = "assistant", Content = "答" },
                },
            });
            Assert.Contains(ChatStore.List(), s => s.Id == id && s.Title == "新标题" && s.MessageCount == 2);
            Assert.DoesNotContain(ChatStore.List(), s => s.Id == id && s.Title == "旧标题");
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    [Fact]
    public void SaveIsAtomicAndLeavesNoTempFile()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "原子写",
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "问" } },
            });

            // 临时文件必须已被 Move 掉,不留尾巴。
            Assert.True(File.Exists(Path.Combine(ChatStore.Directory, id + ".json")));
            Assert.False(File.Exists(Path.Combine(ChatStore.Directory, id + ".json.tmp")));
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }
}