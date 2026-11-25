using System.IO;
using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 习得守则:幂等去重、提示词只注入启用中的守则。临时路径/纯内存,不碰真实库。
/// </summary>
public class LessonStoreTests
{
    [Fact]
    public void AddIsIdempotentByText()
    {
        var path = Path.Combine(Path.GetTempPath(), "talos-lessons-" + Guid.NewGuid().ToString("N"), "lessons.json");
        try
        {
            var store = new LessonStore();
            Assert.True(store.Add("连接失败先查代理再重试", path));
            // 同文本(去空白、忽略大小写)不重复记。
            Assert.False(store.Add("  连接失败先查代理再重试  ", path));
            Assert.Single(store.Lessons);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void EmptyTextIsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), "talos-lessons-" + Guid.NewGuid().ToString("N"), "lessons.json");
        try
        {
            var store = new LessonStore();
            Assert.False(store.Add("   ", path));
            Assert.Empty(store.Lessons);
        }
        finally
        {
            try { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void NearDuplicateLessonIsRejected()
    {
        var path = Path.Combine(Path.GetTempPath(), "talos-lessons-" + Guid.NewGuid().ToString("N"), "lessons.json");
        try
        {
            var store = new LessonStore();
            Assert.True(store.Add("先检查代理再重试连接", path));
            // 只差一个语气词尾,近乎重复 → 不重复记。
            Assert.False(store.Add("先检查代理再重试连接吧", path));
            Assert.Single(store.Lessons);
        }
        finally
        {
            try { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void DistinctLessonsAreBothKept()
    {
        var path = Path.Combine(Path.GetTempPath(), "talos-lessons-" + Guid.NewGuid().ToString("N"), "lessons.json");
        try
        {
            var store = new LessonStore();
            Assert.True(store.Add("先查代理", path));
            Assert.True(store.Add("先检查磁盘空间", path));
            Assert.Equal(2, store.Lessons.Count);
        }
        finally
        {
            try { if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true); } catch { }
        }
    }

    [Fact]
    public void PromptSectionListsOnlyEnabledLessons()
    {
        var store = new LessonStore
        {
            Lessons = new List<Lesson>
            {
                new() { Id = "a", Text = "先查代理", Enabled = true },
                new() { Id = "b", Text = "这条已停用", Enabled = false },
            },
        };

        var section = store.BuildPromptSection();
        Assert.Contains("先查代理", section);
        Assert.DoesNotContain("这条已停用", section);
    }

    [Fact]
    public void EmptyStoreHasNoPromptSection()
    {
        Assert.Equal(string.Empty, new LessonStore().BuildPromptSection());
        // 全是停用的守则也等同于没有。
        var store = new LessonStore
        {
            Lessons = new List<Lesson> { new() { Id = "a", Text = "x", Enabled = false } },
        };
        Assert.Equal(string.Empty, store.BuildPromptSection());
    }
}
