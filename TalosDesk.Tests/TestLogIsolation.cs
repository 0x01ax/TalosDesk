using System;
using System.IO;
using System.Runtime.CompilerServices;
using TalosDesk;

namespace TalosDesk.Tests;

/// <summary>
/// 装配级日志隔离:测试装配加载就把 AppLog 重定向到临时文件。
/// 不隔离的话,走真实代码路径的测试(主题探针建真 MainWindow、健壮性测试喂坏包、
/// 密钥测试喂假密文)会把「预期中的防御日志」写进用户真实 desktop.log ——
/// 用户打开运行日志面板满屏「拒绝超大 surface / 解密模型密钥失败」,以为应用坏了,
/// 其实安装版一切正常,全是测试门禁的噪声。
/// AppLogTests 等用例仍会按用例重定向到自己的临时文件,与这里互不干扰。
/// </summary>
internal static class TestLogIsolation
{
    [ModuleInitializer]
    internal static void Redirect()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-tests");
        Directory.CreateDirectory(dir);
        AppLog.Redirect(Path.Combine(dir, $"suite-{Environment.ProcessId}.log"));
    }
}