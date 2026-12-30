namespace TalosDesk.Agent;

/// <summary>把底部待办行映射回对话历史下标:优先落到该任务第一次进入 in_progress 的那一步。</summary>
public static class TodoJumpLocator
{
    public static int FindTargetIndex(IReadOnlyList<ChatMessage> history, TodoItem item)
    {
        var target = (item.Content ?? "").Trim();
        if (target.Length == 0)
            return -1;

        var firstInProgress = -1;
        var firstContaining = -1;

        for (var i = 0; i < history.Count; i++)
        {
            var calls = history[i].ToolCalls;
            if (calls is null)
                continue;

            foreach (var call in calls)
            {
                if (call.Function.Name != TodoTools.Name)
                    continue;
                if (!TodoTools.TryParse(call.Function.Arguments, out var items, out _))
                    continue;

                foreach (var entry in items)
                {
                    if (!string.Equals(entry.Content.Trim(), target, StringComparison.Ordinal))
                        continue;
                    if (firstContaining < 0)
                        firstContaining = i;
                    if (entry.Status == TodoStatus.InProgress && firstInProgress < 0)
                        firstInProgress = i;
                }
            }
        }

        if (firstInProgress >= 0)
            return firstInProgress;
        if (firstContaining >= 0)
            return firstContaining;

        for (var i = 0; i < history.Count; i++)
        {
            var msg = history[i];
            if (msg.Role == "assistant" && msg.Content is not null
                && msg.Content.Contains(target, StringComparison.Ordinal))
                return i;
        }

        return -1;
    }
}
