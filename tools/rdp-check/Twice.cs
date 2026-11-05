using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 同一个进程里「连上 → 关掉 → 再连」,复现用户报的二次连接解密失败。
///
/// Schannel 的 TLS 会话缓存是进程级的:第一次连接成功后缓存了会话票据,
/// 同进程的第二次握手会带上它尝试恢复。要是服务端不认这份缓存(RDP 每条连接
/// 都是全新密钥上下文),双方密钥流错位,第二个连接的 CredSSP 回包就解不开 ——
/// "The decryption operation failed"。分开两次跑探针永远碰不到,因为进程是新的。
/// </summary>
internal static class Twice
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, int holdSeconds)
    {
        for (var round = 1; round <= 2; round++)
        {
            Console.WriteLine($"第 {round} 次连接 {host}:{port} ...");
            try
            {
                using var client = RdpClient.Connect(host, port, user, password,
                    line => Console.WriteLine($"  {line}"), width: width, height: height);
                Thread.Sleep(TimeSpan.FromSeconds(holdSeconds));
                Console.WriteLine($"第 {round} 次连接成功,已保持 {holdSeconds}s 并正常关闭");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"第 {round} 次连接失败: {ex}");
                return 1;
            }

            // 给服务端一点时间把刚才那条会话拆干净,贴近用户「关掉再点」的节奏。
            Thread.Sleep(1000);
        }

        Console.WriteLine("两次连接都成功");
        return 0;
    }
}
