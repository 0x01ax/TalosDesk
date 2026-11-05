namespace RdpProbe;

/// <summary>
/// 旧探针的占位入口。
///
/// tools\probe-rdp\Program.cs 原本有两千多行、十几次 NLA 时序/密钥派生/封包形状的
/// 对照实验,后来被 tools\rdp-check 整体取代了 —— 新工具直接调产品代码
/// TalosDesk.Rdp.RdpClient,链路更短,排查时不用再猜「现在跑的是哪个变体」。
///
/// Program.cs 本身在一次错误的 UTF-8 批量读写里被损毁(GBK 编码的中文变成了 5995 处
/// U+FFFD 替换字符),已经编译不过,所以从编译列表里摘了出来,文件本体仍留在目录里
/// 作为历史排查证据。本文件只负责让这个项目还能构建,不再提供任何功能。
/// </summary>
internal static class Deprecated
{
    private static int Main(string[] args)
    {
        Console.WriteLine("这个旧探针已经废弃了。");
        Console.WriteLine("请改用 tools\\rdp-check:dotnet run --project tools\\rdp-check\\RdpCheck.csproj -- <host> <port> <user> <password>");
        return 1;
    }
}
