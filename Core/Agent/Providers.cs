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
/// 预制厂商的一项。选厂商 → 地址和模型清单自动带出,用户只填自己的 API Key。
/// </summary>
public sealed record ProviderPreset(
    string Id,
    string Name,
    string BaseUrl,
    ChatFormat Format,
    IReadOnlyList<string> Models,
    string Note = "");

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
            "开启思考时自动切换 deepseek-reasoner。"),
        new ProviderPreset(
            "qwen", "阿里云百炼 · 千问",
            "https://dashscope.aliyuncs.com/compatible-mode/v1", ChatFormat.OpenAi,
            new[] { "qwen-plus", "qwen-max", "qwen-turbo", "qwq-plus" },
            "思考开关走 enable_thinking + thinking_budget。"),
        new ProviderPreset(
            "sensenova", "商汤日日新",
            "https://token.sensenova.cn/v1", ChatFormat.OpenAi,
            new[] { "sensenova-6.8-flash-lite", "sensenova-6.7-flash-lite" },
            "OpenAI 兼容端点;清单里带小眼睛的模型才支持图片输入,可作视觉模型。"),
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
    /// 思考参数能不能发:Anthropic 协议全系支持;DeepSeek/千问靠开关切 reasoner 或 budget;
    /// OpenAI 系只有推理系模型收 reasoning_effort。
    /// </summary>
    public static bool SupportsThinking(string providerId, ChatFormat format, string model) =>
        format == ChatFormat.Anthropic
        || providerId is "deepseek" or "qwen"
        || ThinkingWire.LooksLikeReasoningModel(model);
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

    public static Plan Build(ModelEndpoint ep)
    {
        // auto 在这里没有提问文本可算,先落到中档;面板发请求前会按本轮问题解析成具体档位。
        var level = ResolveLevel(ep.ThinkingLevel, null);

        if (ep.Format == ChatFormat.Anthropic)
        {
            return ep.ThinkingEnabled
                ? new Plan(null, null, true, ClaudeBudgetOf(level))
                : new Plan(null, null, false, null);
        }

        if (!ep.ThinkingEnabled)
        {
            // DeepSeek 关着思考却选了 reasoner:换回 chat,不然白烧思考 token。
            return ep.ProviderId == "deepseek" && ep.Model == "deepseek-reasoner"
                ? new Plan("deepseek-chat", null, false, null)
                : new Plan(null, null, false, null);
        }

        switch (ep.ProviderId)
        {
            case "deepseek":
                return new Plan("deepseek-reasoner", null, true, null);

            case "qwen":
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

            default:
                // OpenAI 系:只有推理系模型收 reasoning_effort,发给普通模型会 400。
                // 接口只认 low/medium/high,极致档在线上回落为 high,避免未知枚举被拒。
                var effort = level == "extreme" ? "high" : level;
                return LooksLikeReasoningModel(ep.Model)
                    ? new Plan(null, new JsonObject { ["reasoning_effort"] = effort }, true, null)
                    : new Plan(null, null, false, null);
        }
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

    /// <summary>模型名看起来是不是推理系(o 系 / gpt-5 / 带 thinking、reasoner、qwq 字样)。</summary>
    public static bool LooksLikeReasoningModel(string model)
    {
        var m = model.ToLowerInvariant();
        return m.StartsWith("o1") || m.StartsWith("o3") || m.StartsWith("o4")
            || m.Contains("gpt-5") || m.Contains("thinking") || m.Contains("reasoner") || m.Contains("qwq");
    }
}