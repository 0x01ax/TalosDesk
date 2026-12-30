using System.Text;
using System.Text.Json;

namespace TalosDesk.Agent;

public enum StepLoopAction
{
    None,
    Nudge,
    Stop,
}

/// <summary>
/// 取消单轮步数硬上限后的防死循环兜底:按连续完全重复的工具签名(工具名+归一参数)计数。
/// 6 次只软提醒一次(照常执行,不打断长任务);同参且同结果达 30 次才判死循环暂停。纯轮询读取豁免。
/// </summary>
public sealed class StepLoopGuard
{
    public const int NudgeAfterRepeats = 6;
    public const int StopAfterRepeats = 30;

    public const string NudgePrompt =
        "[系统] 检测到连续多次重复完全相同的工具调用，若已拿到所需信息请直接推进下一步或总结收尾，避免原地循环。";

    private static readonly HashSet<string> PollingTools = new(StringComparer.Ordinal)
    {
        "read_terminal",
    };

    private string? _lastSignature;
    private string? _lastResultSignature;
    private int _repeatCount;
    private int _sameResultCount;
    private bool _nudged;

    public StepLoopAction Observe(IReadOnlyList<ToolCall> calls, IReadOnlyList<string> results)
    {
        if (calls.Count == 0 || calls.All(c => PollingTools.Contains(c.Function.Name)))
        {
            Reset();
            return StepLoopAction.None;
        }

        var signature = BuildSignature(calls);
        var resultSignature = string.Join("\n", results);

        if (!string.Equals(signature, _lastSignature, StringComparison.Ordinal))
        {
            _lastSignature = signature;
            _repeatCount = 1;
            _nudged = false;
        }
        else
        {
            _repeatCount++;
        }

        if (_repeatCount == 1 || !string.Equals(resultSignature, _lastResultSignature, StringComparison.Ordinal))
        {
            _lastResultSignature = resultSignature;
            _sameResultCount = 1;
        }
        else
        {
            _sameResultCount++;
        }

        if (_sameResultCount >= StopAfterRepeats)
            return StepLoopAction.Stop;

        if (_repeatCount >= NudgeAfterRepeats && !_nudged)
        {
            _nudged = true;
            return StepLoopAction.Nudge;
        }

        return StepLoopAction.None;
    }

    private void Reset()
    {
        _lastSignature = null;
        _lastResultSignature = null;
        _repeatCount = 0;
        _sameResultCount = 0;
        _nudged = false;
    }

    private static string BuildSignature(IReadOnlyList<ToolCall> calls)
    {
        var sb = new StringBuilder();
        foreach (var call in calls)
        {
            sb.Append(call.Function.Name).Append('(').Append(NormalizeJson(call.Function.Arguments)).Append(')');
        }
        return sb.ToString();
    }

    private static string NormalizeJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "{}";
        try
        {
            using var doc = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
                WriteCompact(doc.RootElement, writer);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return string.Join("", json.Where(c => !char.IsWhiteSpace(c)));
        }
    }

    private static void WriteCompact(JsonElement element, Utf8JsonWriter writer)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var prop in element.EnumerateObject())
                {
                    writer.WritePropertyName(prop.Name);
                    WriteCompact(prop.Value, writer);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCompact(item, writer);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
