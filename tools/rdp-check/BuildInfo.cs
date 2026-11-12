using System;
using System.Diagnostics;
using System.Reflection;

namespace RdpCheck;

/// <summary>
/// 判断当前进程是不是 **Debug 构建** —— 性能测量前必看的一件事。
///
/// 【★ 为什么必须有这个】
/// .NET 的 JIT 在 Debug 配置下**几乎不优化**:
///   · 不做内联展开(AggressiveInlining 也被忽略)
///   · 不做循环展开、不消除冗余的边界检查
///   · 每个局部变量都可能落在栈上而不是寄存器里
/// 实测同一段 YUV444→BGRA 代码:
///   Debug  : 24.2ms/帧
///   Release:  4.4ms/帧   ← 差 5.5 倍
///
/// 而 `dotnet run` **默认就是 Debug** —— 一不小心就会把 Debug 的数字
/// 当成线上性能,然后去优化一个根本不存在的瓶颈
/// (曾经据此认定「YUV444→BGRA 占 84%,要做脏矩形优化」,全是白干)。
///
/// 线上 TalosDesk 打包的是 Release,所以任何性能结论都必须用 Release 测。
///
/// 用法:rdpcheck --buildinfo
/// </summary>
internal static class BuildInfo
{
    /// <summary>当前进程是不是 Debug 构建。</summary>
    internal static bool IsDebug { get; }

    /// <summary>本次运行的描述(给日志用)。</summary>
    internal static string Description { get; }

    static BuildInfo()
    {
        // JIT 关优化时,程序集上会带 [Debuggable] 且 IsJITOptimizerDisabled = true。
        var attr = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<System.Diagnostics.DebuggableAttribute>();

        IsDebug = attr is not null &&
                  (attr.DebuggingFlags & System.Diagnostics.DebuggableAttribute.DebuggingModes.DisableOptimizations) != 0;

        Description = IsDebug
            ? "Debug 构建(JIT 未优化)—— 性能数字比线上慢 3~5 倍,不可用于结论!"
            : "Release 构建(已优化)—— 性能数字与线上一致";
    }

    /// <summary>在测量类工具开头打印一行醒目提示。</summary>
    internal static void Warn()
    {
        Console.WriteLine($"⚠ {Description}");
        if (IsDebug)
            Console.WriteLine("  请用 dotnet run -c Release 重跑,否则数字会误导判断。");
        Console.WriteLine();
    }
}
