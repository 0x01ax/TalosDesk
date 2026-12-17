using System.Text;

namespace TalosDesk.Agent;

/// <summary>
/// run_command 的增量输出采集:订阅终端明文钩子,只收「命令发出后新增」的输出,
/// 不再抓屏幕末 30 行(长输出会丢头部)。收尾靠「提示符重新出现」,沉默兜底。
/// 纯逻辑钉单测;事件订阅与等待循环在 TerminalTools。
/// </summary>
public sealed class CommandOutput
{
    /// <summary>采集上限:超长命令输出保住尾部,内存不失控。</summary>
    private const int CapChars = 256_000;

    private readonly object _gate = new();
    private readonly StringBuilder _text = new();

    /// <summary>终端 Feed 线程与读取线程不是同一个,append/取快照都要锁。</summary>
    public void Append(string chunk)
    {
        lock (_gate)
        {
            _text.Append(chunk);
            if (_text.Length > CapChars)
                _text.Remove(0, _text.Length - CapChars);
        }
    }

    public bool HasText
    {
        get { lock (_gate) return _text.Length > 0; }
    }

    public string Snapshot()
    {
        lock (_gate) return _text.ToString();
    }

    /// <summary>最后一个非空行:提示符通常在末尾且后面没有换行。</summary>
    public string LastLine()
    {
        var lines = Snapshot().Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].TrimEnd('\r', ' ', '\t');
            if (line.Length > 0)
                return line;
        }
        return "";
    }

    /// <summary>发命令前从屏幕上取当前提示符行,作为收尾判定基线。</summary>
    public static string? PromptLineOf(string screenText)
    {
        var lines = screenText.Split('\n');
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].TrimEnd('\r', ' ', '\t');
            if (line.Length > 0)
                return line;
        }
        return null;
    }

    /// <summary>提示符结尾符(# $ &gt; % 等):cd 换目录只变中段,结尾符不变。</summary>
    public static char? SigilOf(string? promptLine)
    {
        if (string.IsNullOrEmpty(promptLine))
            return null;
        var trimmed = promptLine.TrimEnd();
        if (trimmed.Length == 0)
            return null;
        var last = trimmed[^1];
        return last is '#' or '$' or '>' or '%' or '❯' ? last : null;
    }

    /// <summary>
    /// 提示符回来了:末行与发送前完全一致,或以同款结尾符收尾且足够短。
    /// 输出行也可能以 &gt; 等结尾(引用/diff),短行条件压低误判。
    /// </summary>
    public bool PromptReturned(string? promptLine, char? sigil)
    {
        var last = LastLine();
        if (last.Length == 0)
            return false;
        if (promptLine is not null && last == promptLine)
            return true;
        return sigil is char s && last.Length <= 120 && last.EndsWith(s);
    }
}