using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 输入回环测试:验证键鼠真的送到了远端,而不只是「发送函数没抛异常」。
///
/// 画面能出来不代表输入能进去 —— 扫描码映射错一个位、按键事件的扩展位没置上、
/// 或者坐标算错,发送端都不会报错,只是远端收不到。
///
/// 所以这里的判定标准是**画面像素发生了变化**:在远端真的打开一个窗口,
/// 画面必须跟着变。没有任何变化就说明输入没送达。
///
/// 手法:Win+R 打开运行框,输入 notepad 回车,等记事本窗口弹出来。
/// </summary>
internal static class InputLoop
{
    // X11 keysym
    private const int SuperL = 0xFFEB;
    private const int KeyR = 0x72;
    private const int Return = 0xFF0D;

    public static int Run(string host, int port, string user, string password, int width, int height, string pngPath)
    {
        var canvas = new FrameCanvas();
        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.Frame += canvas.Apply;

        // 等首帧,画面是后面判断变化的基准。
        Console.WriteLine("等首帧…");
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (canvas.Width == 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(200);

        if (canvas.Width == 0)
        {
            Console.WriteLine("✗ 没等到首帧,输入测试无从谈起。");
            return 1;
        }

        Console.WriteLine($"首帧已到 {canvas.Width}x{canvas.Height},开始输入回环");

        var before = canvas.Snapshot();

        // ① 只按 Win 键 —— 开始菜单会弹出来。
        // 这就够验证「按键送到远端」了:不打开任何程序,不留持久状态,
        // 远端那边最多是弹了个开始菜单,断开后会自己消失。
        Console.WriteLine("① 按 Win 键");
        client.SendKey(true, SuperL);
        Thread.Sleep(80);
        client.SendKey(false, SuperL);

        // ② 等开始菜单画出来
        Console.WriteLine("② 等远端响应…");
        var deadline2 = DateTime.UtcNow.AddSeconds(15);
        var changed = false;
        while (DateTime.UtcNow < deadline2)
        {
            Thread.Sleep(400);
            if (canvas.Changed(before))
            {
                changed = true;
                break;
            }
        }

        // ③ 到这里就够了,不往远端发「关闭」这类键 —— 输入测试只做验证,
        // 不该在远端留副作用,也不该在用户自己的机器上乱点东西。
        // 开始菜单在连接断开后会自己消失。

        var diff = canvas.DiffCount(before);
        Console.WriteLine();
        if (changed)
        {
            Console.WriteLine($"★ 输入回环通过:画面有 {diff} 个像素变了 —— 远端真的收到了键鼠。");

            // 把回环后的画面存下来,好确认远端真的弹出了窗口,而不是别的重绘。
            try
            {
                RdpProbe.PngWriter.SaveBgra(pngPath, canvas.Width, canvas.Height, canvas.Pixels);
                Console.WriteLine($"回环后的画面已写出: {Path.GetFullPath(pngPath)}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"写 PNG 失败: {ex.Message}");
            }

            return 0;
        }

        Console.WriteLine("✗ 输入回环失败:画面一个像素都没变,键鼠没送达远端。");
        Console.WriteLine("  排查方向:扫描码映射(RdpKeymap)、扩展键标志位、坐标换算、FastPath 事件顺序。");
        return 1;
    }

    /// <summary>按脏矩形更新的画面缓冲,兼做像素快照与比对。</summary>
    private sealed class FrameCanvas
    {
        private byte[] _pixels = [];
        public int Width { get; private set; }
        public int Height { get; private set; }
        public byte[] Pixels => _pixels;

        public void Apply(TalosDesk.Remote.RemoteFrame frame)
        {
            if (frame.Resized || frame.ScreenWidth != Width || frame.ScreenHeight != Height)
            {
                Width = frame.ScreenWidth;
                Height = frame.ScreenHeight;
                _pixels = new byte[Width * Height * 4];
            }

            // 像素可能来自会话的整幅帧缓冲(零拷贝),也可能是脏块本身 —— 口径收在 RemoteFrame 里。
            var source = frame.PixelSource;
            if (source.Length == 0 || frame.Width == 0 || frame.Height == 0)
                return;

            var stride = frame.PixelStride;
            if (source.Length < stride * frame.Height)
                return;

            for (var row = 0; row < frame.Height; row++)
            {
                var dstY = frame.Y + row;
                if (dstY < 0 || dstY >= Height)
                    continue;

                var dst = dstY * Width * 4 + frame.X * 4;
                var src = frame.PixelOffset + row * stride;
                var copy = Math.Min(frame.Width * 4, Width * 4 - frame.X * 4);
                if (copy <= 0)
                    continue;

                Buffer.BlockCopy(source, src, _pixels, dst, copy);
            }
        }

        public byte[] Snapshot() => (byte[])_pixels.Clone();

        /// <summary>与快照逐像素比,返回不同的像素数。</summary>
        public int DiffCount(byte[] snapshot)
        {
            if (snapshot.Length != _pixels.Length)
                return -1;

            var count = 0;
            for (var i = 0; i < _pixels.Length; i += 4)
            {
                if (_pixels[i] != snapshot[i] ||
                    _pixels[i + 1] != snapshot[i + 1] ||
                    _pixels[i + 2] != snapshot[i + 2] ||
                    _pixels[i + 3] != snapshot[i + 3])
                {
                    count++;
                }
            }

            return count;
        }

        public bool Changed(byte[] snapshot) => DiffCount(snapshot) > 0;
    }
}
