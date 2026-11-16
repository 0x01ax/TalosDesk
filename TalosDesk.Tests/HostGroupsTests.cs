using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 主机分组的数据操作:列名并集、重命名、删除。
///
/// 【为什么单独测】
/// 树上右键「重命名/删除分组」背后就是这三个纯函数 ——
/// 改错了会把用户的机器归错组,甚至让空分组一刷新就消失。
/// 不碰 DeviceStore 单例和 UI,直接喂列表断言。
/// </summary>
public class HostGroupsTests
{
    private static DeviceRecord Host(string group) => new() { Group = group };

    [Fact]
    public void NamesUnionDevicesAndPersistedWithDedupe()
    {
        // 设备撑着的名字 ∪ 持久化的空分组;大小写不同算同一个组。
        var devices = new[] { Host("beta"), Host("Alpha"), Host("alpha") };
        var persisted = new List<string> { "ALPHA", "gamma" };

        var names = HostGroups.Names(devices, persisted);

        Assert.Equal(new[] { "Alpha", "beta", "gamma" }, names);
    }

    [Fact]
    public void NamesExcludeBlankAndUngrouped()
    {
        // 「默认分组」是树自己兜底画的段,不是一个真的分组名,不能进清单。
        var devices = new[] { Host(""), Host("  "), Host(HostGroups.Ungrouped), Host("real") };

        var names = HostGroups.Names(devices, new List<string> { HostGroups.Ungrouped });

        Assert.Equal(new[] { "real" }, names);
    }

    [Fact]
    public void RenameMovesEveryMemberIgnoringCase()
    {
        var devices = new[] { Host("lab"), Host("LAB"), Host("other") };
        var persisted = new List<string> { "lab" };

        var moved = HostGroups.Rename(devices, persisted, "Lab", "prod");

        Assert.Equal(2, moved);
        Assert.Equal("prod", devices[0].Group);
        Assert.Equal("prod", devices[1].Group);
        Assert.Equal("other", devices[2].Group); // 别组的不受牵连
        Assert.DoesNotContain("lab", persisted);
    }

    [Fact]
    public void RenameEmptyGroupKeepsPersistedEntry()
    {
        // 空分组没有设备撑着名字 —— 旧名换新名后必须留在清单里,
        // 不然树一刷新这个刚建好的文件夹就没了。
        var persisted = new List<string> { "empty" };

        var moved = HostGroups.Rename(Array.Empty<DeviceRecord>(), persisted, "empty", "renamed");

        Assert.Equal(0, moved);
        Assert.Equal(new[] { "renamed" }, persisted);
    }

    [Fact]
    public void RenameIntoExistingPersistedNameDoesNotDuplicate()
    {
        var persisted = new List<string> { "empty", "target" };

        HostGroups.Rename(Array.Empty<DeviceRecord>(), persisted, "empty", "TARGET");

        Assert.Equal(new[] { "target" }, persisted);
    }

    [Fact]
    public void DeleteMovesMembersToUngroupedAndKeepsDevices()
    {
        // 删的是「文件夹」,不是里面的机器 —— 一台设备都不能少。
        var devices = new[] { Host("lab"), Host("lab"), Host("other") };
        var persisted = new List<string> { "lab" };

        var moved = HostGroups.Delete(devices, persisted, "LAB");

        Assert.Equal(2, moved);
        Assert.Equal("", devices[0].Group);
        Assert.Equal("", devices[1].Group);
        Assert.Equal("other", devices[2].Group);
        Assert.Empty(persisted);
        Assert.Equal(3, devices.Length);
    }

    [Fact]
    public void DeleteEmptyGroupOnlyClearsPersisted()
    {
        var devices = new[] { Host("other") };
        var persisted = new List<string> { "empty" };

        var moved = HostGroups.Delete(devices, persisted, "empty");

        Assert.Equal(0, moved);
        Assert.Empty(persisted);
        Assert.Equal("other", devices[0].Group);
    }
}