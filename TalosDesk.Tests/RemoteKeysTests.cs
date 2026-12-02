using System.Windows.Input;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 自定义远程组合键:按键 → keysym 序列的换算,以及落盘前的清洗。
///
/// 这两条是「用户录的组合发出去还是不是他按的那几个键」的全部依据 ——
/// 名字错了只是菜单里难看,键码错了就是发错键。
/// </summary>
public class RemoteKeysTests
{
    [Fact]
    public void FromKeyPutsModifiersFirstInFixedOrder()
    {
        var command = RemoteKeys.FromKey(Key.F5, ModifierKeys.Control | ModifierKeys.Alt);

        Assert.NotNull(command);
        Assert.Equal("Ctrl+Alt+F5", command!.Label);
        Assert.Equal(new[] { 0xFFE3, 0xFFE9, 0xFFC2 }, command.Keysyms);
    }

    [Fact]
    public void FromKeyKeepsShiftBeforeAlt()
    {
        // 修饰键顺序固定 Ctrl/Shift/Alt/Win,不跟着系统报的先后变。
        var command = RemoteKeys.FromKey(Key.Tab, ModifierKeys.Alt | ModifierKeys.Shift);

        Assert.Equal("Shift+Alt+Tab", command!.Label);
        Assert.Equal(new[] { 0xFFE1, 0xFFE9, 0xFF09 }, command.Keysyms);
    }

    [Fact]
    public void FromKeySendsSingleWinAsItself()
    {
        var command = RemoteKeys.FromKey(Key.LWin, ModifierKeys.None);

        Assert.Equal("Win", command!.Label);
        Assert.Equal(new[] { 0xFFEB }, command.Keysyms);
    }

    [Fact]
    public void FromKeyRejectsKeysWithoutKeysym()
    {
        Assert.Null(RemoteKeys.FromKey(Key.F24, ModifierKeys.None));
    }

    [Fact]
    public void SanitizeDropsEmptyAndDuplicateEntries()
    {
        var clean = RemoteKeyStore.Sanitize([
            new RemoteKeyEntry { Label = "空的", Keysyms = [] },
            new RemoteKeyEntry { Label = "自己起的名字", Keysyms = [0x61] },
            new RemoteKeyEntry { Label = "重复的", Keysyms = [0x61] },
        ]);

        var entry = Assert.Single(clean);
        Assert.Equal("自己起的名字", entry.Label);
    }

    [Fact]
    public void SanitizeNamesEntriesThatLostTheirLabel()
    {
        var clean = RemoteKeyStore.Sanitize([
            new RemoteKeyEntry { Label = "   ", Keysyms = [0xFFE3, 0x61] },
        ]);

        Assert.Equal("Ctrl+A", Assert.Single(clean).Label);
    }

    [Fact]
    public void SanitizeCapsKeysymsAndEntryCount()
    {
        var tooLong = new RemoteKeyEntry
        {
            Keysyms = [0x100, 0x101, 0x102, 0x103, 0x104, 0x105, 0x106, 0x107],
        };
        Assert.Equal(RemoteKeyStore.MaxKeysyms, Assert.Single(RemoteKeyStore.Sanitize([tooLong])).Keysyms.Count);

        var many = Enumerable.Range(0, RemoteKeyStore.MaxEntries + 5)
            .Select(i => new RemoteKeyEntry { Label = "K" + i, Keysyms = [0x200 + i] });
        Assert.Equal(RemoteKeyStore.MaxEntries, RemoteKeyStore.Sanitize(many).Count);
    }
}
