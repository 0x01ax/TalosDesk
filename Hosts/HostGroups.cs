namespace TalosDesk.Hosts;

/// <summary>
/// 主机分组的数据操作:列名、重命名、删除。
///
/// 【为什么单独一个静态类】
/// 树(SessionTree)只管画和发事件,落盘归 DeviceStore / AppPreferences;
/// 这里的函数只改传进来的对象,不碰单例也不碰 UI —— 单元测试直接喂列表。
///
/// 分组是单层的,与 DeviceRecord.Group 字符串模型一致。
/// 「默认分组」是显示出来的兜底段,不是一个真的分组名 ——
/// 设备不指定分组(Group 为空)就归它。
/// </summary>
public static class HostGroups
{
    public const string Ungrouped = "默认分组";

    /// <summary>
    /// 树上该露出的分组名:设备里的 Group 值 ∪ 持久化的空分组,
    /// 去重(忽略大小写)、按当前文化排序。「默认分组」由树自己兜底,不在这里。
    /// </summary>
    public static List<string> Names(IEnumerable<DeviceRecord> devices, IEnumerable<string> persisted) =>
        devices.Select(d => d.Group)
            .Concat(persisted)
            .Where(g => !string.IsNullOrWhiteSpace(g) && g != Ungrouped)
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(g => g, StringComparer.CurrentCulture)
            .ToList();

    /// <summary>
    /// 重命名分组:组内设备的 Group 批量改新名,空分组清单里的旧名跟着换。
    /// 返回改了几台设备。调用方负责把改过的设备 Upsert 落盘。
    /// </summary>
    public static int Rename(IEnumerable<DeviceRecord> devices, IList<string> persisted,
        string oldName, string newName)
    {
        var moved = 0;
        foreach (var device in devices.Where(d => Same(d.Group, oldName)).ToList())
        {
            device.Group = newName;
            // 分组被用户改过名:这台从此归人管,识别器不再动它。
            device.GroupAuto = false;
            moved++;
        }

        var hadEmpty = persisted.Any(g => Same(g, oldName));
        RemoveAll(persisted, oldName);

        // 原来是个空分组(没有设备撑着名字)—— 新名字得留在清单里,不然树上一刷新就没了。
        if (hadEmpty && moved == 0 && !persisted.Any(g => Same(g, newName)))
            persisted.Add(newName);

        return moved;
    }

    /// <summary>
    /// 删除分组:组内设备全部归默认分组(Group 置空),空分组清单里的名字剔掉。
    /// 返回挪了几台设备。设备本身一台都不删 —— 删的是「文件夹」,不是里面的机器。
    /// </summary>
    public static int Delete(IEnumerable<DeviceRecord> devices, IList<string> persisted, string name)
    {
        var moved = 0;
        foreach (var device in devices.Where(d => Same(d.Group, name)).ToList())
        {
            device.Group = "";
            // 用户把这个分组删了:是人的决定,识别器不许再把它归回同名分组。
            device.GroupAuto = false;
            moved++;
        }

        RemoveAll(persisted, name);
        return moved;
    }

    private static bool Same(string a, string b) =>
        string.Equals(a, b, StringComparison.CurrentCultureIgnoreCase);

    private static void RemoveAll(IList<string> list, string name)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (Same(list[i], name))
                list.RemoveAt(i);
        }
    }
}