using System.Text.Json.Nodes;

namespace TalosDesk.Agent;

/// <summary>接口协议格式。预制厂商各自固定;自定义接入时由用户选。</summary>
public enum ChatFormat
{
    /// <summary>OpenAI Chat Completions(/chat/completions)。国内厂商兼容模式都是它。</summary>
    OpenAi,

    /// <summary>
    /// Anthropic Messages 协议(/v1/messages,x-api-key + anthropic-version)。
    /// 内容块协议,工具与思考的报文形状都不同;不是某家模型专属,
    /// 任何兼容 Anthropic 协议的网关都能接。
    /// </summary>
    Anthropic,
}

/// <summary>协议 id 与枚举互转。落盘 id:openai / anthropic;老的 "claude" 读进来当 anthropic。</summary>
public static class ChatFormats
{
    public const string OpenAiId = "openai";
    public const string AnthropicId = "anthropic";

    public static ChatFormat Parse(string? id) =>
        string.Equals(id, AnthropicId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(id, "claude", StringComparison.OrdinalIgnoreCase)
            ? ChatFormat.Anthropic
            : ChatFormat.OpenAi;

    public static string Id(ChatFormat format) =>
        format == ChatFormat.Anthropic ? AnthropicId : OpenAiId;

    /// <summary>界面上给人看的协议名。</summary>
    public static string Label(ChatFormat format) =>
        format == ChatFormat.Anthropic ? "Anthropic 协议" : "OpenAI 兼容";
}

/// <summary>
/// 供应商的思考接线方式。由预制厂商目录显式声明(这是供应商给的字段),
/// 决定面板显不显示思考强度、请求里发哪种思考参数 —— 不按模型名猜。
/// 只有没有声明的自定义网关才回落按模型名认推理系。
/// </summary>
public enum ThinkingChannel
{
    /// <summary>不发任何思考参数。</summary>
    None,

    /// <summary>OpenAI 兼容 reasoning_effort(商汤 token 端点原生支持,平台级字段)。</summary>
    Effort,

    /// <summary>DeepSeek:开思考切 deepseek-reasoner,关思考换回 chat。</summary>
    DeepSeekReasoner,

    /// <summary>千问:enable_thinking + thinking_budget。</summary>
    QwenBudget,

    /// <summary>Anthropic Messages:thinking.budget_tokens。</summary>
    ClaudeBudget,
}

/// <summary>
/// 预制厂商的一项。选厂商 → 地址和模型清单自动带出,用户只填自己的 API Key。
/// Thinking 是供应商声明的思考接线方式,面板据此决定显不显示思考强度;
/// ThinkingFields 是该厂商认的通用思考字段(仅 Effort 通道用),不填则只发 reasoning_effort。
/// </summary>
public sealed record ProviderPreset(
    string Id,
    string Name,
    string BaseUrl,
    ChatFormat Format,
    IReadOnlyList<string> Models,
    string Note = "",
    ThinkingChannel Thinking = ThinkingChannel.None,
    ThinkingFields ThinkingFields = ThinkingFields.None);

/// <summary>
/// 设置页与对话框模型选择器共用的厂商视图:预制厂商 + 用户加的自定义(可多个)。
/// 预制的名字/地址/协议/清单来自目录;自定义的全部来自用户配置(Name 是用户起的)。
/// </summary>
public sealed record ProviderView(
    string Id,
    string Name,
    string BaseUrl,
    ChatFormat Format,
    bool Custom,
    IReadOnlyList<string> Models,
    string Note);

/// <summary>
/// 预制厂商目录。
///
/// 【为什么都是 OpenAI 兼容地址】国内厂商(DeepSeek/千问/商汤/Kimi/智谱)全部提供
/// OpenAI 兼容端点,一套客户端就能接;只有 Anthropic 官方走 Messages 协议,
/// 单独一个 ClaudeClient。自定义接入两种格式都可选。
/// </summary>
public static class ProviderCatalog
{
    public const string CustomId = "custom";

    public static readonly IReadOnlyList<ProviderPreset> All = new[]
    {
        new ProviderPreset(
            "deepseek", "DeepSeek",
            "https://api.deepseek.com/v1", ChatFormat.OpenAi,
            new[] { "deepseek-chat", "deepseek-reasoner" },
            "开启思考时自动切换 deepseek-reasoner。",
            ThinkingChannel.DeepSeekReasoner),
        new ProviderPreset(
            "qwen", "阿里云百炼 · 千问",
            "https://dashscope.aliyuncs.com/compatible-mode/v1", ChatFormat.OpenAi,
            new[] { "qwen-plus", "qwen-max", "qwen-turbo", "qwq-plus" },
            "思考开关走 enable_thinking + thinking_budget。",
            ThinkingChannel.QwenBudget),
        new ProviderPreset(
            "sensenova", "商汤日日新",
            "https://token.sensenova.cn/v1", ChatFormat.OpenAi,
            new[] { "sensenova-6.9-flash", "sensenova-6.8-flash-lite", "deepseek-flash" },
            "OpenAI 兼容端点;思考强度走 reasoning_effort + thinking.type,清单里带小眼睛的模型才支持图片输入。",
            ThinkingChannel.Effort, ThinkingFields.Effort | ThinkingFields.ThinkingType),
        new ProviderPreset(
            "kimi", "月之暗面 Kimi",
            "https://api.moonshot.cn/v1", ChatFormat.OpenAi,
            new[] { "kimi-k2-0905-preview", "kimi-k2-thinking-preview", "moonshot-v1-8k", "moonshot-v1-32k" }),
        new ProviderPreset(
            "zhipu", "智谱 GLM",
            "https://open.bigmodel.cn/api/paas/v4", ChatFormat.OpenAi,
            new[] { "glm-4.6", "glm-4.5-air", "glm-4-flash" }),
        new ProviderPreset(
            "openai", "OpenAI",
            "https://api.openai.com/v1", ChatFormat.OpenAi,
            new[] { "gpt-5", "gpt-5-mini", "gpt-4.1", "o4-mini" },
            "推理系模型(o 系/gpt-5)支持思考强度。"),
        new ProviderPreset(
            "anthropic", "Anthropic",
            "https://api.anthropic.com/v1", ChatFormat.Anthropic,
            new[] { "claude-sonnet-4-5", "claude-opus-4-1", "claude-haiku-4-5" },
            "Anthropic 协议;思考走 extended thinking。"),
        new ProviderPreset(
            CustomId, "自定义",
            "", ChatFormat.OpenAi,
            Array.Empty<string>(),
            "手填接口地址与模型名,协议格式可选 OpenAI 兼容或 Anthropic。"),
    };

    public static ProviderPreset ById(string id) =>
        All.FirstOrDefault(p => p.Id == id) ?? All[^1];

    /// <summary>
    /// 是不是自定义厂商 id:保留的 "custom",或预制目录之外的键(custom-2、custom-3…)。
    /// 自定义可以加多个,id 由 Settings.NextCustomId 按序发。
    /// </summary>
    public static bool IsCustomId(string id) =>
        id == CustomId || All.All(p => p.Id != id);
}

/// <summary>
/// 模型能力判定。模型选择器里展示的细节(视觉小眼睛)从这里出,
/// 纯函数,钉测试。
///
/// 原则:有就是有,没有就是没有 —— 不做厂商级一刀切,但也不漏判官方明说的多模态系。
/// 标准 GET /models 只回模型 id、不带能力字段,所以按模型名里的视觉系家族字样判定:
/// 商汤 6.x flash / U1 系官方定位原生多模态(能读图),vl/vision/4o/omni/claude/gemini 等
/// 同理;认不出的一律当不支持,绝不乱标。
/// </summary>
public static class ModelCapabilities
{
    /// <summary>模型名里的视觉系字样:商汤 6.x/U1 原生多模态 + vl / vision / 4o / omni / claude / gemini / gpt-4/5 / 4v / 5v 等。</summary>
    private static readonly string[] VisionPatterns =
    {
        "sensenova-6", "sensenova-u1", "-vl", "vision", "4o", "omni", "claude", "gemini",
        "gpt-4", "gpt-5", "glm-4v", "glm-5v", "-4v", "-5v", "step-v", "pro-v",
    };

    /// <summary>这个模型能不能吃图(RDP/VNC 画面理解的前提)。认不出视觉系字样就是不支持。</summary>
    public static bool SupportsVision(string providerId, string model)
    {
        var m = model.ToLowerInvariant();
        return VisionPatterns.Any(p => m.Contains(p, StringComparison.Ordinal));
    }

    /// <summary>
    /// 思考参数能不能发(面板是否显思考强度):看供应商声明的接线方式;
    /// 自定义网关乐观显示(字段被 400/422 全拒后学习为关);
    /// 预制但未声明思考接线的厂商只对模型名明确的推理系开。
    /// </summary>
    public static bool SupportsThinking(string providerId, ChatFormat format, string model) =>
        ThinkingCapabilities.Get(providerId, model) is not { AllRejected: true }
        && ThinkingWire.ChannelOf(providerId, format, model) != ThinkingChannel.None;
}

/// <summary>
/// 模型下拉候选项:名字 + 是否真支持视觉(模板里据此显示小眼睛)。
/// 编辑框文本取 ToString,必须回纯模型名。
/// </summary>
public sealed record ModelOption(string Name, bool Vision)
{
    public override string ToString() => Name;
}

/// <summary>
/// 思考参数装配:把「开关 + 强度」翻译成各家接口的真实报文形状。
///
/// 纯函数,不碰网络 —— 各厂商参数名差异大(reasoning_effort / enable_thinking /
/// thinking.budget_tokens / 切 reasoner 模型),装配错了接口直接 400,
/// 所以这一层单独钉测试。
/// </summary>
public static class ThinkingWire
{
    /// <summary>
    /// 装配结果。ModelOverride 非空时替换请求模型;Extra 合并进请求体顶层;
    /// DropTemperature 为 true 时不发 temperature(推理模型不收它);
    /// ClaudeBudget 非空时走 Claude 的 thinking 块。
    /// </summary>
    public sealed record Plan(
        string? ModelOverride,
        JsonObject? Extra,
        bool DropTemperature,
        int? ClaudeBudget);

    /// <summary>
    /// 解析供应商的思考接线方式:Anthropic 协议走 budget;预制厂商看目录里声明的字段
    /// (DeepSeek 切 reasoner / 千问 budget / 商汤 reasoning_effort);
    /// 自定义网关一律走通用字段通道(先乐观全发,被拒后自适应剪枝);
    /// 预制但未声明的厂商只对模型名明确的推理系开,普通模型不发避免 400。
    /// </summary>
    public static ThinkingChannel ChannelOf(string providerId, ChatFormat format, string model)
    {
        if (format == ChatFormat.Anthropic)
            return ThinkingChannel.ClaudeBudget;

        if (ProviderCatalog.IsCustomId(providerId))
            return ThinkingChannel.Effort;

        var declared = ProviderCatalog.ById(providerId).Thinking;
        if (declared != ThinkingChannel.None)
            return declared;

        return LooksLikeReasoningModel(model) ? ThinkingChannel.Effort : ThinkingChannel.None;
    }

    public static Plan Build(ModelEndpoint ep)
    {
        // auto 在这里没有提问文本可算,先落到中档;面板发请求前会按本轮问题解析成具体档位。
        var level = ResolveLevel(ep.ThinkingLevel, null);
        var channel = ChannelOf(ep.ProviderId, ep.Format, ep.Model);

        switch (channel)
        {
            case ThinkingChannel.ClaudeBudget:
                return ep.ThinkingEnabled
                    ? new Plan(null, null, true, ClaudeBudgetOf(level))
                    : new Plan(null, null, false, null);

            case ThinkingChannel.DeepSeekReasoner:
                if (!ep.ThinkingEnabled)
                {
                    // DeepSeek 关着思考却选了 reasoner:换回 chat,不然白烧思考 token。
                    return ep.Model == "deepseek-reasoner"
                        ? new Plan("deepseek-chat", null, false, null)
                        : new Plan(null, null, false, null);
                }
                return new Plan("deepseek-reasoner", null, true, null);

            case ThinkingChannel.QwenBudget:
                if (!ep.ThinkingEnabled)
                    // 千问部分模型默认开思考:显式关掉必须发 enable_thinking:false。
                    return new Plan(null, new JsonObject { ["enable_thinking"] = false }, false, null);
                var qwen = new JsonObject
                {
                    ["enable_thinking"] = true,
                    ["thinking_budget"] = level switch
                    {
                        "low" => 4096,
                        "high" => 32768,
                        "extreme" => 38912,
                        _ => 16384,
                    },
                };
                return new Plan(null, qwen, false, null);

            case ThinkingChannel.Effort:
                return BuildGeneric(ep, level);

            default:
                return new Plan(null, null, false, null);
        }
    }

    /// <summary>reasoning_effort 的规范档位(从关到最强),学习到的允许枚举按这个顺序映射。</summary>
    internal static readonly string[] CanonicalEfforts =
        { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" };

    /// <summary>
    /// 该端点认哪些通用思考字段:自定义网关乐观全发(靠 400/422 学习剪枝);
    /// 预制厂商按目录声明;未声明字段的预制厂商只发最通用的 reasoning_effort。
    /// </summary>
    internal static ThinkingFields DeclaredFields(ModelEndpoint ep)
    {
        if (ProviderCatalog.IsCustomId(ep.ProviderId))
            return ThinkingFields.All;
        var fields = ProviderCatalog.ById(ep.ProviderId).ThinkingFields;
        return fields != ThinkingFields.None ? fields : ThinkingFields.Effort;
    }

    /// <summary>极致档能不能原生发 max:自定义网关与商汤系原生档位含 max,其余回落 high。</summary>
    internal static bool NativeMaxAllowed(ModelEndpoint ep) =>
        ProviderCatalog.IsCustomId(ep.ProviderId)
        || ep.ProviderId == "sensenova"
        || LooksLikeSenseNovaThinkingModel(ep.Model);

    /// <summary>
    /// 把面板的四档强度映射到接口接受的值:认识允许枚举就挑最接近的规范档;
    /// 枚举未知时用默认回落(极致档在支持 max 的网关发 max,否则 high)。
    /// </summary>
    internal static string? MapEffort(string level, IReadOnlyList<string>? allowed, bool allowNativeMax)
    {
        var desired = level switch
        {
            "low" => 2,
            "medium" => 3,
            "high" => 4,
            "extreme" => allowNativeMax ? 6 : 4,
            _ => 3,
        };

        if (allowed is null || allowed.Count == 0)
            return level == "extreme" ? (allowNativeMax ? "max" : "high") : level;

        string? best = null;
        var bestDist = int.MaxValue;
        foreach (var raw in allowed)
        {
            var value = raw.Trim().ToLowerInvariant();
            if (value.Length == 0)
                continue;
            var tier = Array.IndexOf(CanonicalEfforts, value);
            if (tier < 0)
                tier = 4;
            var dist = Math.Abs(tier - desired);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = value;
            }
        }
        return best;
    }

    /// <summary>从允许枚举里挑 thinking.type:开思考优先 enabled,关思考只认 disabled。</summary>
    internal static string? PickThinkingType(IReadOnlyList<string>? allowed, bool enabled)
    {
        if (allowed is null || allowed.Count == 0)
            return enabled ? "enabled" : "disabled";
        var prefs = enabled ? new[] { "enabled", "auto", "adaptive" } : new[] { "disabled" };
        foreach (var pref in prefs)
            if (allowed.Contains(pref))
                return pref;
        return null;
    }

    /// <summary>装配结果里实际发出去的是哪些思考字段(自适应学习据此判断还能剪谁)。</summary>
    internal static ThinkingFields SentFields(JsonObject? extra)
    {
        var fields = ThinkingFields.None;
        if (extra is null)
            return fields;
        if (extra.ContainsKey("reasoning_effort"))
            fields |= ThinkingFields.Effort;
        if (extra["thinking"] is JsonObject)
            fields |= ThinkingFields.ThinkingType;
        if (extra.ContainsKey("enable_thinking"))
            fields |= ThinkingFields.EnableThinking;
        if (extra.ContainsKey("chat_template_kwargs"))
            fields |= ThinkingFields.ChatTemplate;
        return fields;
    }

    /// <summary>
    /// 通用字段装配:按声明字段 × 学到的能力发思考开关。
    /// 开:reasoning_effort(按允许枚举映射) + thinking:{type:enabled|auto|adaptive} +
    ///     enable_thinking:true + chat_template_kwargs:{thinking:true};
    /// 关:reasoning_effort:none(允许时) + thinking:{type:disabled} + enable_thinking:false +
    ///     chat_template_kwargs:{thinking:false}。字段全被拒就什么都不发。
    /// </summary>
    private static Plan BuildGeneric(ModelEndpoint ep, string level)
    {
        var fields = DeclaredFields(ep);
        var cap = ThinkingCapabilities.Get(ep.ProviderId, ep.Model) ?? new ThinkingCapability();
        var extra = new JsonObject();

        if (ep.ThinkingEnabled)
        {
            if (fields.HasFlag(ThinkingFields.Effort) && cap.Effort != false)
            {
                var effort = MapEffort(level, cap.Efforts, NativeMaxAllowed(ep));
                if (effort is not null && effort != "none")
                    extra["reasoning_effort"] = effort;
            }
            if (fields.HasFlag(ThinkingFields.ThinkingType) && cap.ThinkingType != false)
            {
                var type = PickThinkingType(cap.ThinkingTypes, enabled: true);
                if (type is not null)
                    extra["thinking"] = new JsonObject { ["type"] = type };
            }
            if (fields.HasFlag(ThinkingFields.EnableThinking) && cap.EnableThinking != false)
                extra["enable_thinking"] = true;
            if (fields.HasFlag(ThinkingFields.ChatTemplate) && cap.ChatTemplate != false)
                extra["chat_template_kwargs"] = new JsonObject { ["thinking"] = true };
        }
        else
        {
            if (fields.HasFlag(ThinkingFields.Effort) && cap.Effort != false
                && (cap.Efforts is null || cap.Efforts.Contains("none")))
                extra["reasoning_effort"] = "none";
            if (fields.HasFlag(ThinkingFields.ThinkingType) && cap.ThinkingType != false)
            {
                var type = PickThinkingType(cap.ThinkingTypes, enabled: false);
                if (type is not null)
                    extra["thinking"] = new JsonObject { ["type"] = type };
            }
            if (fields.HasFlag(ThinkingFields.EnableThinking) && cap.EnableThinking != false)
                extra["enable_thinking"] = false;
            if (fields.HasFlag(ThinkingFields.ChatTemplate) && cap.ChatTemplate != false)
                extra["chat_template_kwargs"] = new JsonObject { ["thinking"] = false };
        }

        if (extra.Count == 0)
            return new Plan(null, null, false, null);
        return new Plan(null, extra, ep.ThinkingEnabled, null);
    }

    public static string NormalizeLevel(string? level) =>
        level is "auto" or "low" or "medium" or "high" or "extreme" ? level : "auto";

    /// <summary>自动档按提问难度挑强度;显式档位原样返回。</summary>
    public static string ResolveLevel(string? configured, string? question)
    {
        var level = NormalizeLevel(configured);
        return level == "auto" ? AutoLevelOf(question) : level;
    }

    private static readonly string[] ComplexWords =
    {
        "分析", "排查", "诊断", "根因", "原因", "设计", "架构", "方案", "优化", "重构",
        "对比", "比较", "证明", "推导", "调试", "修复", "实现", "编写", "解释", "为什么",
        "如何", "怎么", "区别", "原理", "部署", "迁移", "压测", "性能", "安全", "并发",
        "事务", "算法", "协议", "抓包", "拓扑", "死锁", "崩溃", "超时", "丢包", "异常",
        "排障", "验证", "评估", "规划", "审查", "测试",
    };

    private static readonly string[] ExtremeWords =
    {
        "全面", "系统", "深入", "彻底", "完整", "详细", "逐步", "端到端", "多层次", "逐层",
        "复杂", "综合", "高可用", "分布式", "所有", "全部", "大量", "多个",
    };

    /// <summary>
    /// 自动档:按提问难度估计思考强度。
    /// 短句/寒暄→低;常规问答→中;复杂推理/设计→高;明确要求全面深入的多步任务→极致。
    /// 纯启发式,不额外调用模型,结果可预测。
    /// </summary>
    public static string AutoLevelOf(string? question)
    {
        var text = (question ?? "").Trim();
        if (text.Length == 0)
            return "medium";

        var complexHits = CountHits(text, ComplexWords);
        if (text.Length <= 12 && complexHits == 0)
            return "low";

        var score = 0;
        if (text.Length >= 80) score++;
        if (text.Length >= 240) score++;
        if (text.Length >= 600) score++;
        if (text.Contains("```", StringComparison.Ordinal)) score++;
        if (complexHits >= 1) score++;
        if (complexHits >= 3) score++;
        if (HasAny(text, ExtremeWords)) score++;
        if (CountBreaks(text) >= 2) score++;

        return score switch
        {
            <= 1 => "medium",
            2 => "high",
            _ => "extreme",
        };
    }

    private static int CountHits(string text, string[] words)
    {
        var hits = 0;
        foreach (var word in words)
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase))
                hits++;
        return hits;
    }

    private static bool HasAny(string text, string[] words) => CountHits(text, words) > 0;

    private static int CountBreaks(string text)
    {
        var count = 0;
        foreach (var ch in text)
            if (ch is '\n' or '。' or '；' or ';')
                count++;
        return count;
    }

    /// <summary>Claude extended thinking 的预算档位。max_tokens 要在它之上再加输出余量。</summary>
    public static int ClaudeBudgetOf(string level) => level switch
    {
        "low" => 4096,
        "high" => 24576,
        "extreme" => 32768,
        _ => 10240,
    };

    /// <summary>模型名看起来是不是推理系(o 系 / gpt-5 / 带 thinking、reasoner、qwq 字样 / 商汤 6.8、6.9 flash 非 lite)。</summary>
    public static bool LooksLikeReasoningModel(string model)
    {
        var m = model.ToLowerInvariant();
        return m.StartsWith("o1") || m.StartsWith("o3") || m.StartsWith("o4")
            || m.Contains("gpt-5") || m.Contains("thinking") || m.Contains("reasoner") || m.Contains("qwq")
            || LooksLikeSenseNovaThinkingModel(model);
    }

    /// <summary>
    /// 商汤日日新 6.8 / 6.9 flash(非 lite)是思考模型:思考默认开启,
    /// reasoning_effort 原生档位含 max(实测 6.9 接受 none~max,极致档发 max 不回落);
    /// flash-lite 系靠供应商声明的平台级字段给强度,不依赖模型名启发式。
    /// </summary>
    public static bool LooksLikeSenseNovaThinkingModel(string model)
    {
        var m = model.ToLowerInvariant();
        return !m.Contains("lite")
            && (m.Contains("sensenova-6.8-flash") || m.Contains("sensenova-6.9-flash"));
    }
}