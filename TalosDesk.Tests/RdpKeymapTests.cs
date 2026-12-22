using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 键盘 keysym → PS/2 扫描码换算。
/// 重点钉住三类容易丢键/错键的输入:大写字母 keysym、小键盘数字与导航、
/// 以及必须带 Extended 位的扩展键。
/// </summary>
public class RdpKeymapTests
{
    [Theory]
    [InlineData('a', (ushort)0x1E)]
    [InlineData('z', (ushort)0x2C)]
    [InlineData('m', (ushort)0x32)]
    public void LowercaseLettersMapToPs2ScanCodes(int keysym, ushort expected)
    {
        Assert.True(RdpKeymap.TryMap(keysym, out var scanCode, out var extended));
        Assert.Equal(expected, scanCode);
        Assert.False(extended);
    }

    [Theory]
    [InlineData('A', (ushort)0x1E)]
    [InlineData('Z', (ushort)0x2C)]
    [InlineData('M', (ushort)0x32)]
    public void UppercaseLettersMapToTheSameKeyAsLowercase(int keysym, ushort expected)
    {
        // 有些入口直接给 'A'~'Z' 字符 keysym:物理键位和小写是同一颗键,不能丢。
        Assert.True(RdpKeymap.TryMap(keysym, out var scanCode, out var extended));
        Assert.Equal(expected, scanCode);
        Assert.False(extended);
    }

    [Theory]
    [InlineData('0', (ushort)0x0B)]
    [InlineData('1', (ushort)0x02)]
    [InlineData('9', (ushort)0x0A)]
    public void MainRowDigitsMapWithZeroOnTheRight(int keysym, ushort expected)
    {
        Assert.True(RdpKeymap.TryMap(keysym, out var scanCode, out var extended));
        Assert.Equal(expected, scanCode);
        Assert.False(extended);
    }

    [Theory]
    [InlineData(0xFFB0, (ushort)0x52)]   // KP_0
    [InlineData(0xFFB1, (ushort)0x4F)]   // KP_1
    [InlineData(0xFFB7, (ushort)0x47)]   // KP_7
    [InlineData(0xFFB9, (ushort)0x49)]   // KP_9
    public void KeypadDigitsMapToKeypadScanCodes(int keysym, ushort expected)
    {
        Assert.True(RdpKeymap.TryMap(keysym, out var scanCode, out var extended));
        Assert.Equal(expected, scanCode);
        Assert.False(extended);
    }

    [Theory]
    [InlineData(0xFF95, (ushort)0x47)]   // KP_Home
    [InlineData(0xFF96, (ushort)0x4B)]   // KP_Left
    [InlineData(0xFF97, (ushort)0x48)]   // KP_Up
    [InlineData(0xFF98, (ushort)0x4D)]   // KP_Right
    [InlineData(0xFF99, (ushort)0x50)]   // KP_Down
    [InlineData(0xFF9A, (ushort)0x49)]   // KP_Page_Up
    [InlineData(0xFF9B, (ushort)0x51)]   // KP_Page_Down
    [InlineData(0xFF9C, (ushort)0x4F)]   // KP_End
    [InlineData(0xFF9D, (ushort)0x4C)]   // KP_Begin
    [InlineData(0xFF9E, (ushort)0x52)]   // KP_Insert
    [InlineData(0xFF9F, (ushort)0x53)]   // KP_Delete
    public void KeypadNavigationKeysAreExtended(int keysym, ushort expected)
    {
        // 不带 Extended 位会被服务端当成小键盘上的数字键。
        Assert.True(RdpKeymap.TryMap(keysym, out var scanCode, out var extended));
        Assert.Equal(expected, scanCode);
        Assert.True(extended);
    }

    [Fact]
    public void KeypadEnterIsExtendedReturnScanCode()
    {
        Assert.True(RdpKeymap.TryMap(0xFF8D, out var scanCode, out var extended));
        Assert.Equal((ushort)0x1C, scanCode);
        Assert.True(extended);

        // 主键盘 Return 不带 Extended 位
        Assert.True(RdpKeymap.TryMap(0xFF0D, out scanCode, out extended));
        Assert.Equal((ushort)0x1C, scanCode);
        Assert.False(extended);
    }

    [Theory]
    [InlineData(0xFF50, (ushort)0x47)]   // Home
    [InlineData(0xFF57, (ushort)0x4F)]   // End
    [InlineData(0xFF55, (ushort)0x49)]   // PageUp
    [InlineData(0xFF56, (ushort)0x51)]   // PageDown
    [InlineData(0xFF63, (ushort)0x52)]   // Insert
    [InlineData(0xFFFF, (ushort)0x53)]   // Delete
    [InlineData(0xFF51, (ushort)0x4B)]   // Left
    [InlineData(0xFF52, (ushort)0x48)]   // Up
    [InlineData(0xFF53, (ushort)0x4D)]   // Right
    [InlineData(0xFF54, (ushort)0x50)]   // Down
    [InlineData(0xFFE4, (ushort)0x1D)]   // Control_R
    [InlineData(0xFFEA, (ushort)0x38)]   // Alt_R
    [InlineData(0xFFEB, (ushort)0x5B)]   // Super_L
    [InlineData(0xFFEC, (ushort)0x5C)]   // Super_R
    [InlineData(0xFF7F, (ushort)0x45)]   // NumLock
    [InlineData(0xFF67, (ushort)0x5D)]   // Menu
    [InlineData(0xFFAF, (ushort)0x35)]   // KP_Divide
    public void EditingAndModifierExtensionKeysSetTheExtendedBit(int keysym, ushort expected)
    {
        Assert.True(RdpKeymap.TryMap(keysym, out var scanCode, out var extended));
        Assert.Equal(expected, scanCode);
        Assert.True(extended);
    }

    [Fact]
    public void NonExtendedModifiersAndKeypadOperatorsStayUnextended()
    {
        Assert.True(RdpKeymap.TryMap(0xFFE1, out var scan, out var ext));
        Assert.Equal((ushort)0x2A, scan);          // Shift_L
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFE2, out scan, out ext));
        Assert.Equal((ushort)0x36, scan);          // Shift_R
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFE3, out scan, out ext));
        Assert.Equal((ushort)0x1D, scan);          // Control_L
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFE9, out scan, out ext));
        Assert.Equal((ushort)0x38, scan);          // Alt_L
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFAB, out scan, out ext));
        Assert.Equal((ushort)0x4E, scan);          // KP_Add
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFAD, out scan, out ext));
        Assert.Equal((ushort)0x4A, scan);          // KP_Subtract
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFAE, out scan, out ext));
        Assert.Equal((ushort)0x53, scan);          // KP_Decimal
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFAA, out scan, out ext));
        Assert.Equal((ushort)0x37, scan);          // KP_Multiply
        Assert.False(ext);
    }

    [Fact]
    public void FunctionKeysMapInOrderAndF11F12AreNotExtended()
    {
        Assert.True(RdpKeymap.TryMap(0xFFBE, out var f1, out var ext));
        Assert.Equal((ushort)0x3B, f1);
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFC7, out var f10, out ext));
        Assert.Equal((ushort)0x44, f10);
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFC8, out var f11, out ext));
        Assert.Equal((ushort)0x57, f11);
        Assert.False(ext);

        Assert.True(RdpKeymap.TryMap(0xFFC9, out var f12, out ext));
        Assert.Equal((ushort)0x58, f12);
        Assert.False(ext);
    }

    [Fact]
    public void PauseUsesExtended1FlagAndUnknownKeysymIsRejected()
    {
        // Pause 在 PS/2 上是 E1 前缀键:码值写 0x45 并置 Extended1,不带 Extended。
        // 若只发 0x45 且不带 Extended1,服务端会把它当成 NumLock。
        Assert.True(RdpKeymap.TryMap(0xFF13, out var scan, out var ext, out var ext1));
        Assert.Equal((ushort)0x45, scan);
        Assert.False(ext);
        Assert.True(ext1);

        // 普通键不受 Extended1 影响。
        Assert.True(RdpKeymap.TryMap('a', out scan, out ext, out ext1));
        Assert.Equal((ushort)0x1E, scan);
        Assert.False(ext);
        Assert.False(ext1);

        Assert.False(RdpKeymap.TryMap(0x1234, out _, out _, out _));
    }

    [Fact]
    public void FastPathPauseSetsExtended1EventFlagAndSyncEventCarriesToggleBits()
    {
        // FastPath 键盘事件 2 字节:eventHeader 低 5 位里 bit2 = Extended1(0x04),bit0 = release。
        var down = RdpInput.KeyEvent(0x45, down: true, extended: false, extended1: true);
        Assert.Equal(new byte[] { 0x04, 0x45 }, down);

        var up = RdpInput.KeyEvent(0x45, down: false, extended: false, extended1: true);
        Assert.Equal(new byte[] { 0x05, 0x45 }, up);

        // 同步事件:eventCode=3 占高 3 位(0x60),scroll=0x01、num=0x02、caps=0x04。
        Assert.Equal(new byte[] { 0x61 }, RdpInput.SyncEvent(numLock: false, capsLock: false, scrollLock: true));
        Assert.Equal(new byte[] { 0x66 }, RdpInput.SyncEvent(numLock: true, capsLock: true, scrollLock: false));

        var pdu = RdpInput.BuildFastPathSync(numLock: true, capsLock: false, scrollLock: true);
        Assert.Equal(new byte[] { 0x04, 0x03, 0x63 }, pdu);
    }
}
