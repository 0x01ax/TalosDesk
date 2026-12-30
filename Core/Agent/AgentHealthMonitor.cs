using System.Text.Json;

namespace TalosDesk.Agent;

public sealed record ToolHealthEntry(string Name, int Calls, int Failures, long AverageMs, string LastError);

public sealed record ExceptionEntry(string Source, string Message, DateTime TimeUtc);

public sealed record UiStallSummary(int Count, long MaxMs, string LastActivity);

/// <summary>
/// Agent 与界面的轻量健康账本:工具调用耗时/失败率、最近异常、UI 卡顿汇总。
///
/// 只在工具返回、异常或 UI 卡顿报告这些低频点写一次(微秒级内存操作,不进收帧/心跳路径),
/// 让 self_diagnose 与模型看到「工具本身老出错」和「远端命令返回非零」的区别。
/// </summary>
public sealed class AgentHealthMonitor
{
    public const int MaxExceptions = 20;

    public static AgentHealthMonitor Shared { get; } = new();

    private sealed class ToolBucket
    {
        public int Calls;
        public int Failures;
        public long TotalMs;
        public string LastError = "";
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, ToolBucket> _tools = new(StringComparer.Ordinal);
    // 链表头插新条目:最多 20 条,取最近异常是 O(limit),无移位分配。
    private readonly LinkedList<ExceptionEntry> _exceptions = new();
    private int _stallCount;
    private long _stallMaxMs;
    private string _stallLastActivity = "";

    public void RecordTool(string name, long elapsedMs, bool failed, string? resultPreview)
    {
        if (string.IsNullOrEmpty(name))
            return;

        lock (_gate)
        {
            if (!_tools.TryGetValue(name, out var bucket))
            {
                bucket = new ToolBucket();
                _tools[name] = bucket;
            }
            bucket.Calls++;
            bucket.TotalMs += Math.Max(0, elapsedMs);
            if (failed || IsFailureResult(resultPreview))
            {
                bucket.Failures++;
                if (!string.IsNullOrWhiteSpace(resultPreview))
                    bucket.LastError = Truncate(resultPreview.Trim(), 200);
            }
        }
    }

    public IReadOnlyList<ToolHealthEntry> TopTools(int limit)
    {
        if (limit <= 0)
            return Array.Empty<ToolHealthEntry>();

        lock (_gate)
        {
            return _tools
                .OrderByDescending(kv => kv.Value.Failures)
                .ThenByDescending(kv => kv.Value.Calls)
                .Take(limit)
                .Select(kv => new ToolHealthEntry(
                    kv.Key,
                    kv.Value.Calls,
                    kv.Value.Failures,
                    kv.Value.Calls == 0 ? 0 : kv.Value.TotalMs / kv.Value.Calls,
                    kv.Value.LastError))
                .ToList();
        }
    }

    public void RecordException(string source, Exception? ex)
    {
        var message = Truncate(ex?.Message ?? "(无异常对象)", 500);
        lock (_gate)
        {
            _exceptions.AddFirst(new ExceptionEntry(source ?? "", message, DateTime.UtcNow));
            while (_exceptions.Count > MaxExceptions)
                _exceptions.RemoveLast();
        }
    }

    public IReadOnlyList<ExceptionEntry> RecentExceptions(int limit)
    {
        if (limit <= 0)
            return Array.Empty<ExceptionEntry>();

        lock (_gate)
        {
            return _exceptions.Take(Math.Min(limit, MaxExceptions)).ToList();
        }
    }

    public void RecordUiStall(long ms, string activity)
    {
        lock (_gate)
        {
            _stallCount++;
            if (ms > _stallMaxMs)
                _stallMaxMs = ms;
            _stallLastActivity = activity ?? "";
        }
    }

    public UiStallSummary UiStalls
    {
        get
        {
            lock (_gate)
                return new UiStallSummary(_stallCount, _stallMaxMs, _stallLastActivity);
        }
    }

    /// <summary>
    /// 判断工具结果是不是「工具自身执行失败」。只看结构化 ok 字段与开头的明确错误前缀,
    /// 不把日志正文里顺带出现的「失败」二字误判成工具故障;远端命令非零退出(nonzero_exit)也不算工具故障。
    /// </summary>
    public static bool IsFailureResult(string? result)
    {
        if (string.IsNullOrWhiteSpace(result))
            return false;

        var text = result.TrimStart();
        if (text.StartsWith("工具执行失败", StringComparison.Ordinal))
            return true;

        if (text[0] != '{')
            return false;

        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!doc.RootElement.TryGetProperty("ok", out var okProp)
                || (okProp.ValueKind != JsonValueKind.True && okProp.ValueKind != JsonValueKind.False))
                return false;
            if (okProp.ValueKind == JsonValueKind.True)
                return false;

            if (doc.RootElement.TryGetProperty("error_kind", out var kindProp)
                && string.Equals(kindProp.GetString(), "nonzero_exit", StringComparison.Ordinal))
                return false;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
