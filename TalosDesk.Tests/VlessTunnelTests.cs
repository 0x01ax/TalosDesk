using System.IO;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// VLESS 的响应头:服务端在转发数据之前先回 version(1) + 附加项长度(1)。
///
/// 不读掉它的后果非常隐蔽 —— 上层看到的第一个字节永远是 0:
/// 明文 HTTP 变成 "\0\0HTTP/1.1",TLS 客户端的记录头被读成 0x0000,
/// 报出来的却是「帧长度非法」,看起来像服务端不认我们的请求。
///
/// 但也不能在建连时同步等:服务端是「有下行数据才带上这两个字节」,
/// 提前等只会把正常链路等成超时。所以这里是懒读取,由第一次读触发。
/// </summary>
public class VlessTunnelTests
{
    [Fact]
    public async Task ResponseHeaderIsConsumedSoUpperLayersSeeCleanData()
    {
        // 00 00 之后才是真正要转发的字节(TLS 记录头 0x16 0x03 0x03)。
        using var inner = new MemoryStream(new byte[] { 0x00, 0x00, 0x16, 0x03, 0x03, 0x00, 0x05 });
        await using var stream = new VlessResponseStream(inner);

        var buffer = new byte[8];
        var read = await stream.ReadAsync(buffer);

        Assert.Equal(0x16, buffer[0]);
        Assert.Equal(5, read);
    }

    [Fact]
    public async Task ResponseHeaderSkipsAddonPayload()
    {
        // 附加项长度非 0 时,要连附加项一起跳过,否则数据会从附加项中间开始。
        using var inner = new MemoryStream(new byte[] { 0x00, 0x02, 0xAA, 0xBB, 0x16, 0x03 });
        await using var stream = new VlessResponseStream(inner);

        var buffer = new byte[8];
        var read = await stream.ReadAsync(buffer);

        Assert.True(read >= 2);
        Assert.Equal(0x16, buffer[0]);
    }

    [Fact]
    public async Task ServerWithoutResponseHeaderDoesNotLoseBytes()
    {
        // 有的服务端压根不回响应头:首字节不是 0 时,这两个字节必须原样还给上层。
        using var inner = new MemoryStream(new byte[] { 0x47, 0x45, 0x54 }); // "GET"
        await using var stream = new VlessResponseStream(inner);

        var buffer = new byte[8];
        var read = await stream.ReadAsync(buffer);
        Assert.Equal("GE", System.Text.Encoding.ASCII.GetString(buffer, 0, read));

        // 部分读是合法的:剩下的那个字节下一次读接着给,不能丢。
        var rest = await stream.ReadAsync(buffer.AsMemory(read));
        Assert.Equal("T", System.Text.Encoding.ASCII.GetString(buffer, read, rest));
    }

    [Fact]
    public async Task TruncatedStreamYieldsWhatWasRead()
    {
        using var inner = new MemoryStream(new byte[] { 0x16 });
        await using var stream = new VlessResponseStream(inner);

        var buffer = new byte[8];
        var read = await stream.ReadAsync(buffer);

        Assert.Equal(0x16, buffer[0]);
        Assert.Equal(1, read);
    }
}
