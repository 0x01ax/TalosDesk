namespace TalosDesk.Agent;

/// <summary>
/// 耗时文案:思考/操作行直接报「思考了 8.3s」这种秒数,不写「点击展开」这类动词话术
/// (模仿 Qoder 的 "Thought for 8s")。内容仍可点标题展开,但话术只报时间。
///
/// 纯函数,钉测试:格式改起来只动这一处。
/// </summary>
public static class Elapsed
{
    /// <summary>不到一分钟报秒(一位小数);满一分钟报「Xm Ys」。</summary>
    public static string Describe(TimeSpan span)
    {
        var total = span.TotalSeconds;
        if (total < 60)
            return $"{total:0.#}s";

        var minutes = (int)(total / 60);
        var secs = (int)(total % 60);
        return $"{minutes}m {secs}s";
    }
}
