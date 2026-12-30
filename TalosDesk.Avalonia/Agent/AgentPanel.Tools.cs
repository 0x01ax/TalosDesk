using System.Text.Json;
using TalosDesk.Agent.Knowledge;

namespace TalosDesk.Agent;

/// <summary>
/// 对话面板的工具层:声明(BuildTools)、路由(RouteAsync)、上下文拼装(WireHistory),
/// 以及审批卡片的参数摘要(ApprovalPayload)。与 WPF 壳同一份内容。
/// </summary>
internal sealed partial class AgentPanel
{
    private List<ToolSpec> BuildTools()
    {
        var tools = new List<ToolSpec>(TerminalTools.Specs) { ExecTools.Spec };
        tools.AddRange(ConnectTools.Specs);
        tools.AddRange(HostTools.Specs);
        tools.AddRange(ForwardTools.Specs);
        tools.AddRange(ClipboardTools.Specs);
        tools.AddRange(DiagTools.Specs);
        tools.AddRange(SftpTools.Specs);
        if (_settings.IsVisionAvailable)
            tools.AddRange(RemoteTools.Specs);
        if (KnowledgeStore.HasDocuments())
        {
            tools.Add(KnowledgeTool.Spec);
            tools.Add(KnowledgeTool.ListSpec);
        }
        // 自我升级的写入端始终可用:哪怕库还是空的,也能存下第一条经验。
        tools.Add(KnowledgeWriter.SaveKnowledgeSpec);
        tools.Add(KnowledgeWriter.SaveLessonSpec);
        tools.Add(LessonTools.ManageSpec);
        // 任务待办:多步任务列步骤、随做随勾,面板展示为底部待办条与时间线卡片。
        tools.Add(TodoTools.Spec);
        return tools;
    }

    /// <summary>
    /// 工具名 → 执行器。按名字精确派发,不再靠一串 if 的前后顺序 ——
    /// remote_set_clipboard 这类「同前缀、不同模块」的工具曾靠注释提醒保持顺序,换个位置就派错人。
    /// </summary>
    private static readonly Dictionary<string, Func<ToolCall, ToolContext, CancellationToken, Task<string>>> Routers
        = new(StringComparer.Ordinal)
        {
            ["search_knowledge"] = (c, x, ct) => KnowledgeTool.ExecuteAsync(c, x.Settings, ct),
            ["list_knowledge"] = (_, _, _) => Task.FromResult(KnowledgeTool.ListDocuments()),
            ["save_knowledge"] = (c, x, ct) => KnowledgeWriter.SaveKnowledgeAsync(c, x.Settings, ct),
            ["save_lesson"] = (c, _, _) => Task.FromResult(KnowledgeWriter.SaveLesson(c)),
            ["manage_lessons"] = (c, _, _) => Task.FromResult(LessonTools.Execute(c)),
            [ExecTools.Name] = (c, x, ct) => ExecTools.ExecuteAsync(c, x, ct),
            ["list_hosts"] = HostTools.ExecuteAsync,
            ["get_host"] = HostTools.ExecuteAsync,
            ["save_host"] = HostTools.ExecuteAsync,
            ["delete_host"] = HostTools.ExecuteAsync,
            ["list_proxies"] = HostTools.ExecuteAsync,
            ["list_forwards"] = ForwardTools.ExecuteAsync,
            ["add_forward"] = ForwardTools.ExecuteAsync,
            ["start_forward"] = ForwardTools.ExecuteAsync,
            ["stop_forward"] = ForwardTools.ExecuteAsync,
            ["remove_forward"] = ForwardTools.ExecuteAsync,
            ["get_clipboard"] = ClipboardTools.ExecuteAsync,
            ["set_clipboard"] = ClipboardTools.ExecuteAsync,
            ["remote_set_clipboard"] = ClipboardTools.ExecuteAsync,
            ["read_app_log"] = DiagTools.ExecuteAsync,
            ["self_diagnose"] = DiagTools.ExecuteAsync,
            ["app_info"] = DiagTools.ExecuteAsync,
            ["probe_connection"] = DiagTools.ExecuteAsync,
            ["connect_session"] = ConnectTools.ExecuteAsync,
            ["focus_session"] = ConnectTools.ExecuteAsync,
            ["disconnect_session"] = (c, x, _) => Task.FromResult(ConnectTools.DisconnectSession(c, x)),
            [TodoTools.Name] = (c, x, _) => Task.FromResult(TodoTools.Execute(c, x)),
        };

    /// <summary>
    /// 派发一次工具调用。表内精确命中优先;表外的只认两组前缀 ——
    /// sftp_* 归文件传输、remote_* 归画面操作,其余兜底给终端模块(含 run_command)。
    /// </summary>
    private static async Task<string> RouteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await RouteCoreAsync(call, context, ct).ConfigureAwait(false);
            AgentHealthMonitor.Shared.RecordTool(call.Function.Name, sw.ElapsedMilliseconds, false, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            // 用户主动停止不是工具故障,不计失败也不误报异常。
            throw;
        }
        catch (Exception ex)
        {
            AgentHealthMonitor.Shared.RecordException("tool:" + call.Function.Name, ex);
            AgentHealthMonitor.Shared.RecordTool(call.Function.Name, sw.ElapsedMilliseconds, true, ex.Message);
            throw;
        }
    }

    private static async Task<string> RouteCoreAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        var name = call.Function.Name;
        if (Routers.TryGetValue(name, out var execute))
            return await execute(call, context, ct);
        if (name.StartsWith("sftp_", StringComparison.Ordinal))
            return await SftpTools.ExecuteAsync(call, context, ct);
        if (name.StartsWith("remote_", StringComparison.Ordinal))
            return await RemoteTools.ExecuteAsync(call, context, ct);
        return await TerminalTools.ExecuteAsync(call, context, ct);
    }

    private List<ChatMessage> WireHistory()
    {
        var prompt = BuildSystemPrompt();

        var list = new List<ChatMessage>(_history.Count + 1)
        {
            new() { Role = "system", Content = prompt },
        };
        // 按当前模型的上下文窗口裁剪历史,免得长对话超限被接口拒。
        var ep = _settings.ActiveEndpoint();
        list.AddRange(ContextTrimmer.Apply(_history, prompt, ep.ContextWindow, ep.MaxOutputTokens, TokenFactor));
        return list;
    }

    /// <summary>
    /// 系统提示按当前配置拼成:视觉/知识库/习得守则三段都随开关与库存走。
    /// 用量芯片、裁剪、压缩都拿这一份去算,不再各自拼一套。
    /// </summary>
    private string BuildSystemPrompt()
    {
        var prompt = SystemPrompt;
        if (_settings.IsVisionAvailable)
            prompt += VisionPromptSection;
        if (KnowledgeStore.HasDocuments())
            prompt += KnowledgePromptSection;
        // 自我升级的行为层:有启用的习得守则就注入。走共享缓存,每步都拼一次不能读盘。
        prompt += LessonStore.SharedPromptSection();
        return prompt;
    }

    /// <summary>校准系数按「厂商::模型」隔离:换模型不该继承上一个模型的偏差。</summary>
    private string ActiveModelKey => Settings.ModelKey(_settings.ActiveProviderId, _settings.ActiveEndpoint().Model);

    private double TokenFactor => TokenCalibration.Factor(ActiveModelKey);

    /// <summary>当前模型的上下文窗口(工具结果限长、用量对照用)。</summary>
    private int? ContextWindowOfActive => _settings.ActiveEndpoint().ContextWindow;

    /// <summary>审批卡片:命令给原文,SFTP 给结构化摘要,其余工具保留参数 JSON。</summary>
    private static string ApprovalPayload(ToolCall call)
    {
        if (ApprovalPolicy.IsShellCommandTool(call.Function.Name))
            return ReadCommand(call.Function.Arguments);
        if (SftpTools.IsSftpTool(call.Function.Name))
        {
            try { return SftpToolIntent.Parse(call.Function.Name, call.Function.Arguments).Summary; }
            catch (InvalidOperationException ex) { return Loc.T($"参数无效,操作不会执行: {ex.Message}"); }
        }
        return call.Function.Arguments;
    }

    private static string ReadCommand(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return doc.RootElement.TryGetProperty("command", out var command)
                ? command.GetString() ?? Loc.T("(空命令)")
                : Loc.T("(空命令)");
        }
        catch
        {
            return json;
        }
    }

    /// <summary>工具执行上下文:会话来源、活动终端、模型配置与三个壳回调。</summary>
    private ToolContext BuildToolContext() => new()
    {
        Sessions = () => HostSessionProvider?.Invoke() ?? Array.Empty<HostSession>(),
        ActivePane = () => PaneProvider?.Invoke(),
        Settings = _settings,
        Connect = ConnectProvider,
        Disconnect = DisconnectProvider,
        Focus = FocusProvider,
        UpdateTodos = OnTodosUpdated,
        FileChanged = OnFileChanged,
        UiHealthProvider = UiWatchdog.DescribeHealth,
    };
}
