using System;
using System.IO;
using System.Threading;

namespace TalosDesk.Tests;

/// <summary>
/// 清临时目录。假服务端收尸时 python 进程可能还攥着 ready.txt / port.txt,
/// 一次性 Delete 会撞 IOException 直接漏在 %TEMP% 里(实测一次跑完能留几十个 talos-stub-*),
/// 所以这里退避重试几次,实在删不掉也不让测试失败。
/// </summary>
internal static class TempClean
{
    public static void Delete(string? folder, int attempts = 5)
    {
        if (string.IsNullOrEmpty(folder))
            return;

        for (var i = 0; i < attempts; i++)
        {
            try
            {
                if (Directory.Exists(folder))
                    Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception)
            {
                // 句柄没放:等一拍再来
            }

            Thread.Sleep(100 * (i + 1));
        }
    }
}
