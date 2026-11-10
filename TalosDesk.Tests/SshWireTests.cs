using System.Numerics;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 报文编解码。这些字节直接决定服务端认不认,错一位就是握手失败,
/// 所以断言写成「逐字节相等」而不是「能读回来」——后者对称错的编码是盲的。
/// </summary>
public class SshWireTests
{
    [Fact]
    public void StringUsesFourByteLengthPrefix()
    {
        var bytes = new SshWriter().String("abc").ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c' }, bytes);
    }

    [Fact]
    public void EmptyStringStillWritesPrefix()
    {
        var bytes = new SshWriter().String("").ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bytes);
    }

    [Fact]
    public void UInt32IsBigEndian()
    {
        var bytes = new SshWriter().UInt32(0x01020304).ToArray();

        Assert.Equal(new byte[] { 1, 2, 3, 4 }, bytes);
    }

    [Fact]
    public void BoolIsOneByte()
    {
        Assert.Equal(new byte[] { 1 }, new SshWriter().Bool(true).ToArray());
        Assert.Equal(new byte[] { 0 }, new SshWriter().Bool(false).ToArray());
    }

    [Fact]
    public void NameListIsCommaJoinedString()
    {
        var bytes = new SshWriter().NameList(new[] { "a", "b" }).ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 3, (byte)'a', (byte)',', (byte)'b' }, bytes);
    }

    [Fact]
    public void MpintOfSmallPositiveNumberHasNoPadding()
    {
        var bytes = new SshWriter().Mpint(BigInteger.One).ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 1, 1 }, bytes);
    }

    [Fact]
    public void MpintPadsHighBitSoItIsNotReadAsNegative()
    {
        // 0x80 当首字节在补码里是负数,必须前置 0x00
        var bytes = new SshWriter().Mpint(new BigInteger(0x80)).ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 2, 0x00, 0x80 }, bytes);
    }

    [Fact]
    public void MpintOfZeroIsEmptyPayload()
    {
        var bytes = new SshWriter().Mpint(BigInteger.Zero).ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bytes);
    }

    [Fact]
    public void MpintOfNegativeNumberKeepsSignByte()
    {
        var bytes = new SshWriter().Mpint(BigInteger.MinusOne).ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 1, 0xFF }, bytes);
    }

    [Fact]
    public void ReaderRoundTripsMixedFields()
    {
        var bytes = new SshWriter()
            .Byte(90)
            .String("direct-tcpip")
            .UInt32(7)
            .Bool(true)
            .ToArray();

        var reader = new SshReader(bytes, 1);
        Assert.Equal("direct-tcpip", System.Text.Encoding.UTF8.GetString(reader.String()));
        Assert.Equal(7u, reader.UInt32());
        Assert.True(reader.Bool());
        Assert.Equal(0, reader.Remaining);
    }

    [Fact]
    public void ReaderStartsAtGivenOffset()
    {
        // 通道数据前面挂着类型字节和接收窗口,MCS 解出来的载荷都带这个偏移
        var bytes = new SshWriter().Byte(94).String("payload").ToArray();

        var reader = new SshReader(bytes, 1);

        Assert.Equal("payload", System.Text.Encoding.UTF8.GetString(reader.String()));
    }

    [Fact]
    public void ReaderRejectsStringLongerThanBuffer()
    {
        // 长度前缀说 100 字节,实际只有 2 字节:必须报错而不是读越界
        var bytes = new byte[] { 0, 0, 0, 100, (byte)'a', (byte)'b' };
        var reader = new SshReader(bytes);

        Assert.ThrowsAny<Exception>(() => reader.String());
    }
}
