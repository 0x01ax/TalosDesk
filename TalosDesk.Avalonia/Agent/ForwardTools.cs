using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using TalosDesk.Hosts;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的端口转发能力:与「工具 → 端口转发」页同一份规则清单、同一个 ForwardRunner。
/// 对齐 WPF 壳 Agent/ForwardTools。
///
/// 凭据口径与 UI 启动按钮一致:清单里存过密码就直接用,没存就弹应用自己的密码框 ——
/// 密码不过模型的手。启动放后台线程,等状态落到 Running/Failed 再回执。
/// </summary>
internal static class ForwardTools
{
    /// <summary>面板构造时注入:弹密码框要的宿主窗口。</summary>
    public static Func<Window?>? OwnerProvider { get; set; }

    private const string ListSchema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    private static readonly string AddSchema = $$"""
        {
          "type": "object",
          "properties": {
            "device": { "type": "string", "description": {{ToolSpec.Quote("隧道绑在哪台 SSH 主机:id/名字/地址(list_hosts 可查)")}} },
            "direction": { "type": "string", "description": {{ToolSpec.Quote("local(-L 把远端服务拉到本机监听) / remote(-R 让服务端监听后回连本机),默认 local")}} },
            "listen_port": { "type": "integer", "description": {{ToolSpec.Quote("监听端口;0 或省略表示让系统/服务端分配")}} },
            "bind_host": { "type": "string", "description": {{ToolSpec.Quote("监听地址,默认 127.0.0.1")}} },
            "target_host": { "type": "string", "description": {{ToolSpec.Quote("目标地址(-L 是服务端视角,-R 是本机视角),默认 127.0.0.1")}} },
            "target_port": { "type": "integer", "description": {{ToolSpec.Quote("目标端口")}} },
            "name": { "type": "string", "description": {{ToolSpec.Quote("规则名,省略用路由文本")}} },
            "note": { "type": "string", "description": {{ToolSpec.Quote("备注")}} }
          },
          "required": ["device", "target_port"]
        }
        """;

    private static readonly string RuleSchema = $$"""
        {
          "type": "object",
          "properties": {
            "rule": { "type": "string", "description": {{ToolSpec.Quote("转发规则的 id 或名字(list_forwards 可查)")}} }
          },
          "required": ["rule"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "list_forwards",
            Loc.T("列出端口转发规则与实时状态:id、名字、绑定的主机、-L/-R、路由、运行中/重连中/失败原因。"),
            ListSchema),
        new ToolSpec(
            "add_forward",
            Loc.T("新建一条端口转发规则(落盘,与转发页「新增」同效)。建完不会自动启动,用 start_forward 起隧道。"),
            AddSchema),
        new ToolSpec(
            "start_forward",
            Loc.T("启动一条转发规则的隧道。存过密码自动复用,没存会弹应用密码框问用户。返回实际监听端口或失败原因。"),
            RuleSchema),
        new ToolSpec("stop_forward", Loc.T("停掉一条正在跑的转发隧道(规则保留)。"), RuleSchema),
        new ToolSpec("remove_forward", Loc.T("停掉并删除一条转发规则。不可撤销;直接调用,应用会弹审批卡让用户确认。"), RuleSchema),
    };

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            return call.Function.Name switch
            {
                "list_forwards" => List(),
                "add_forward" => Add(args),
                "start_forward" => await StartAsync(args, ct),
                "stop_forward" => Stop(args),
                "remove_forward" => Remove(args),
                _ => Loc.T($"没有这个工具: {call.Function.Name}"),
            };
        }
        catch (OperationCanceledException)
        {
            return Loc.T("已取消");
        }
        catch (Exception ex)
        {
            return Loc.T($"转发操作失败: {ex.Message}");
        }
    }

    private static string List()
    {
        var rules = ForwardStore.Instance.Rules;
        if (rules.Count == 0)
            return Loc.T("(还没有转发规则)");

        var lines = rules.Select(r =>
        {
            var device = ForwardStore.Instance.FindDevice(r);
            var status = ForwardRunner.Instance.Status(r.Id);
            var state = status.State switch
            {
                ForwardState.Running => Loc.T($"运行中 {status.Detail}"),
                ForwardState.Starting => Loc.T("正在建立隧道"),
                ForwardState.Reconnecting => Loc.T($"重连中 {status.Detail}"),
                ForwardState.Failed => Loc.T($"失败: {status.Error}"),
                _ => Loc.T("未启动"),
            };
            var owner = device is null ? Loc.T("(设备已删除)") : NameOrHost(device);
            return $"{r.Id} | {r.Name} | {owner} | {r.DirectionLabel} | {r.RouteText} | {state}";
        });
        return string.Join("\r\n", lines);
    }

    private static string Add(JsonElement args)
    {
        var selector = args.TryGetProperty("device", out var d) ? d.GetString() : null;
        var device = HostTools.Resolve(DeviceStore.Instance.Devices, selector, out var error);
        if (device is null)
            return error!;
        if (device.Protocol != HostProtocol.Ssh)
            return Loc.T($"端口转发只走 SSH,{NameOrHost(device)} 是 {device.ProtocolName} 连接。");

        var rule = BuildRule(args, device.Id, out var buildError);
        if (rule is null)
            return buildError!;

        ForwardStore.Instance.Upsert(rule);
        return Loc.T($"已新建转发规则「{rule.Name}」({rule.DirectionLabel} {rule.RouteText}),id={rule.Id}。用 start_forward 启动。");
    }

    private static async Task<string> StartAsync(JsonElement args, CancellationToken ct)
    {
        var rule = ResolveRule(args, out var error);
        if (rule is null)
            return error!;

        var device = ForwardStore.Instance.FindDevice(rule);
        if (device is null)
            return Loc.T("规则绑的设备已从清单删除,起不了隧道。先 save_host 补一台或 add_forward 换绑。");

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        var password = DeviceStore.ReadPassword(device) ?? "";
        if (string.IsNullOrWhiteSpace(device.User) || (!hasKey && password.Length == 0))
        {
            // 与转发页启动按钮同一条路:弹应用自己的密码框,凭据不过模型。
            var owner = OwnerProvider?.Invoke();
            if (owner is null)
                return Loc.T("密码框被取消,隧道没起。");

            var asked = await Dispatcher.UIThread.InvokeAsync(() => PasswordPrompt.TryAskAsync(owner, device));
            if (asked is null)
                return Loc.T("密码框被取消,隧道没起。");
            password = asked;
        }

        var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
        if (hasKey && string.IsNullOrEmpty(keyPassphrase))
        {
            var owner = OwnerProvider?.Invoke();
            if (owner is null)
                return Loc.T("私钥口令输入被取消,隧道没起。");

            var asked = await Dispatcher.UIThread.InvokeAsync(() => PasswordPrompt.TryAskKeyPassphraseAsync(owner, device));
            if (asked is null)
                return Loc.T("私钥口令输入被取消,隧道没起。");
            keyPassphrase = asked;
        }

        // Agent 可以询问凭据,但绝不提供交互式主机指纹确认。
        _ = Task.Run(() => ForwardRunner.Instance.Start(rule, device, password, keyPassphrase, hostKeyAcceptor: null), ct);

        // 建连+认证几百毫秒到十几秒;等状态落地再回执,别把「正在建立」当结果。
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(400, ct);
            var status = ForwardRunner.Instance.Status(rule.Id);
            if (status.State == ForwardState.Running)
                return Loc.T($"隧道已起:{status.Detail}");
            if (status.State == ForwardState.Failed)
                return Loc.T($"隧道启动失败:{status.Error}");
        }

        var last = ForwardRunner.Instance.Status(rule.Id);
        return Loc.T($"20 秒内没起完,当前状态:{last.State} {last.Detail} {last.Error}。用 list_forwards 继续看。");
    }

    private static string Stop(JsonElement args)
    {
        var rule = ResolveRule(args, out var error);
        if (rule is null)
            return error!;

        ForwardRunner.Instance.Stop(rule.Id);
        return Loc.T($"已停掉「{rule.Name}」的隧道,规则保留。");
    }

    private static string Remove(JsonElement args)
    {
        var rule = ResolveRule(args, out var error);
        if (rule is null)
            return error!;

        ForwardRunner.Instance.Stop(rule.Id);
        ForwardStore.Instance.Remove(rule);
        return Loc.T($"已停掉并删除转发规则「{rule.Name}」。");
    }

    /// <summary>按 id 或名字找规则。</summary>
    internal static ForwardRule? ResolveRule(JsonElement args, out string? error)
    {
        error = null;
        var selector = args.TryGetProperty("rule", out var r) ? r.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(selector))
        {
            error = Loc.T("rule 不能空:填 list_forwards 里的 id 或名字。");
            return null;
        }

        var rules = ForwardStore.Instance.Rules;
        var rule = rules.FirstOrDefault(x => x.Id.Equals(selector, StringComparison.OrdinalIgnoreCase))
            ?? rules.FirstOrDefault(x => x.Name.Equals(selector, StringComparison.OrdinalIgnoreCase));
        if (rule is null)
            error = Loc.T($"没有叫 {selector} 的转发规则。先 list_forwards 看有哪些。");
        return rule;
    }

    /// <summary>组装规则:方向/地址/端口认不出回错误让模型自己改。</summary>
    internal static ForwardRule? BuildRule(JsonElement args, string deviceId, out string? error)
    {
        error = null;
        if (!args.TryGetProperty("target_port", out var tp) || !tp.TryGetInt32(out var targetPort)
            || targetPort is <= 0 or > 65535)
        {
            error = Loc.T("target_port 必须是 1~65535 的整数。");
            return null;
        }

        var direction = ForwardDirection.Local;
        if (args.TryGetProperty("direction", out var dv))
        {
            var parsed = dv.GetString()?.Trim().ToLowerInvariant() switch
            {
                "local" or "-l" or "l" => ForwardDirection.Local,
                "remote" or "-r" or "r" => ForwardDirection.Remote,
                _ => (ForwardDirection?)null,
            };
            if (parsed is null)
            {
                error = Loc.T($"不认识的方向: {dv.GetString()}。可用 local / remote。");
                return null;
            }
            direction = parsed.Value;
        }

        var listenPort = 0;
        if (args.TryGetProperty("listen_port", out var lp) && lp.TryGetInt32(out var lpv))
        {
            if (lpv is < 0 or > 65535)
            {
                error = Loc.T("listen_port 必须是 0~65535(0 表示自动分配)。");
                return null;
            }
            listenPort = lpv;
        }

        var rule = new ForwardRule
        {
            DeviceId = deviceId,
            Direction = direction,
            ListenPort = listenPort,
            TargetPort = targetPort,
            BindHost = args.TryGetProperty("bind_host", out var bh) && !string.IsNullOrWhiteSpace(bh.GetString())
                ? bh.GetString()!.Trim()
                : "127.0.0.1",
            TargetHost = args.TryGetProperty("target_host", out var th) && !string.IsNullOrWhiteSpace(th.GetString())
                ? th.GetString()!.Trim()
                : "127.0.0.1",
            Note = args.TryGetProperty("note", out var n) ? n.GetString() ?? "" : "",
        };
        rule.Name = args.TryGetProperty("name", out var nm) && !string.IsNullOrWhiteSpace(nm.GetString())
            ? nm.GetString()!.Trim()
            : rule.RouteText;
        return rule;
    }

    private static string NameOrHost(DeviceRecord d) =>
        string.IsNullOrWhiteSpace(d.Name) ? d.Host : d.Name;
}
