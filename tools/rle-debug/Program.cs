using TalosDesk.Rdp;

// 离线跑交错 RLE 解码:把一个贴片的十六进制码流喂进去,看 opcode 序列和像素数对不对。
// 用法:rledebug <hex 文件> [宽度] [高度] [每像素字节]
if (args.Length < 1)
{
    Console.WriteLine("用法: rledebug <hex 文件> [宽度=64] [高度=64] [每像素字节=2]");
    return 1;
}

var width = args.Length > 1 ? int.Parse(args[1]) : 64;
var height = args.Length > 2 ? int.Parse(args[2]) : 64;
var pixelSize = args.Length > 3 ? int.Parse(args[3]) : 2;

var hex = File.ReadAllText(args[0]).Replace(" ", "").Replace("\r", "").Replace("\n", "");
var data = Convert.FromHexString(hex);
Console.WriteLine($"码流 {data.Length} 字节,{width}x{height}@{pixelSize} 字节像素");

// 先扫不同起始偏移,看哪一个能刚好解出 width*height 像素。
Console.WriteLine("起始偏移扫描:");
for (var offset = 0; offset <= 16; offset++)
{
    var slice = data[offset..];
    RdpRleDecoder.Decompress(slice, pixelSize, width, height);
    Console.WriteLine($"  offset {offset,2}: {RdpRleDecoder.LastPixelsWritten,5} 像素" +
        (RdpRleDecoder.LastPixelsWritten == width * height ? "  <= 刚好" : ""));
}

var pixels = RdpRleDecoder.Decompress(data, pixelSize, width, height);

var expected = width * height;
var ok = RdpRleDecoder.LastPixelsWritten == expected && RdpRleDecoder.LastBytesConsumed == data.Length;
Console.WriteLine($"解出 {RdpRleDecoder.LastPixelsWritten} 像素(期望 {expected})," +
    $"消费 {RdpRleDecoder.LastBytesConsumed}/{data.Length} 字节,停止原因: {RdpRleDecoder.LastStop}" +
    (ok ? "  [OK]" : "  [不完整]"));

// 稀疏采样看画面轮廓:每 8 行 8 列取一个点。
for (var y = 0; y < height; y += 8)
{
    var line = new char[width / 8 + 1];
    for (var x = 0; x < width; x += 8)
    {
        var offset = (y * width + x) * pixelSize;
        var value = pixelSize == 2 ? pixels[offset] | (pixels[offset + 1] << 8) : pixels[offset];
        line[x / 8] = value == 0 ? '.' : value == 0xFFFF ? '#' : '*';
    }
    Console.WriteLine(new string(line));
}

return 0;
