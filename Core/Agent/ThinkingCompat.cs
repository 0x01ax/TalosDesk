using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace TalosDesk.Agent;

/// <summary>
/// 思考参数的通用字段集。OpenAI 兼容网关常见的思考写法就这四种:
/// reasoning_effort / thinking.type / enable_thinking / chat_template_kwargs.thinking。
/// 预制厂商声明自己认哪些;自定义网关先全发,被 400/422 拒掉哪个就学掉哪个,
/// 不用每家厂商单独硬编码。
/// </summary>
[Flags]
public enum ThinkingFields
{
    None = 0,
    Effort = 1,
    ThinkingType = 2,
    EnableThinking = 4,
    ChatTemplate = 8,
    All = Effort | ThinkingType | EnableThinking | ChatTemplate,
}

/// <summary>
/// 某个「厂商::模型」实测学到的思考字段能力。全部可空:null = 还没被拒绝过(乐观尝试),
/// true/false = 网关接受/拒绝该字段。Efforts / ThinkingTypes 是错误报文里列出的允许枚举。
/// </summary>
public sealed class ThinkingCapability
{
    public bool? Effort { get; set; }
    public bool? ThinkingType { get; set; }
    public bool? EnableThinking { get; set; }
    public bool? ChatTemplate { get; set; }

    /// <summary>网关在错误里列出的 reasoning_effort 允许值(如 none/low/medium/high/max)。</summary>
    public List<string>? Efforts { get; set; }

    /// <summary>网关在错误里列出的 thinking.type 允许值(如 enabled/disabled/adaptive/auto)。</summary>
    public List<string>? ThinkingTypes { get; set; }

    /// <summary>四种字段都被明确拒绝:这家网关对这个模型根本不吃思考参数。</summary>
    public bool AllRejected =>
        Effort == false && ThinkingType == false && EnableThinking == false && ChatTemplate == false;

    public ThinkingCapability Clone() => new()
    {
        Effort = Effort,
        ThinkingType = ThinkingType,
        EnableThinking = EnableThinking,
        ChatTemplate = ChatTemplate,
        Efforts = Efforts is null ? null : new List<string>(Efforts),
        ThinkingTypes = ThinkingTypes is null ? null : new List<string>(ThinkingTypes),
    };

    public bool SameAs(ThinkingCapability other) =>
        Effort == other.Effort && ThinkingType == other.ThinkingType
        && EnableThinking == other.EnableThinking && ChatTemplate == other.ChatTemplate
        && SameList(Efforts, other.Efforts) && SameList(ThinkingTypes, other.ThinkingTypes);

    private static bool SameList(List<string>? a, List<string>? b) =>
        (a is null && b is null)
        || (a is not null && b is not null && a.SequenceEqual(b));
}

/// <summary>
/// 学到的思考能力,按「厂商::模型」记;仿 TokenCalibration 的 Seed/Snapshot 模式落盘,
/// 重启不必重新撞一遍 400。学习变化时 Changed 通知面板刷新思考行并落盘。
/// </summary>
public static class ThinkingCapabilities
{
    private static readonly Dictionary<string, ThinkingCapability> Caps = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    /// <summary>某模型学到的能力;没学过返回 null(调用方按全未知乐观处理)。</summary>
    public static ThinkingCapability? Get(string providerId, string model)
    {
        var key = Settings.ModelKey(providerId, model);
        lock (Gate)
            return Caps.TryGetValue(key, out var cap) ? cap.Clone() : null;
    }

    /// <summary>写入一条学习结果;有实际变化才触发 Changed。返回是否变化。</summary>
    public static bool Set(string providerId, string model, ThinkingCapability cap)
    {
        var key = Settings.ModelKey(providerId, model);
        lock (Gate)
        {
            if (Caps.TryGetValue(key, out var old) && old.SameAs(cap))
                return false;
            Caps[key] = cap.Clone();
        }
        Changed?.Invoke();
        return true;
    }

    /// <summary>把落盘的能力灌回内存(启动时一次)。</summary>
    internal static void Seed(IReadOnlyDictionary<string, ThinkingCapability> saved)
    {
        lock (Gate)
        {
            foreach (var (key, cap) in saved)
            {
                if (!string.IsNullOrEmpty(key) && cap is not null)
                    Caps[key] = cap.Clone();
            }
        }
    }

    /// <summary>当前快照:存配置时顺带落盘。</summary>
    internal static Dictionary<string, ThinkingCapability> Snapshot()
    {
        lock (Gate)
            return Caps.ToDictionary(kv => kv.Key, kv => kv.Value.Clone(), StringComparer.Ordinal);
    }

    internal static void Forget(string providerId, string model)
    {
        var key = Settings.ModelKey(providerId, model);
        lock (Gate)
            Caps.Remove(key);
    }

    /// <summary>学习到新能力后触发(可能来自后台请求线程,订阅方自行切回 UI 线程)。</summary>
    public static event Action? Changed;
}

/// <summary>
/// 思考字段自适应:请求被 400/422 拒绝时读错误报文,认出被拒字段与允许枚举,
/// 记进 ThinkingCapabilities,下一次重发自然收窄或改值 —— 新网关不必逐个适配。
///
/// 报文覆盖三种常见格式:
///  - 枚举:should be one of: [...] / Input should be 'a', 'b' / expected one of `a`, `b`
///  - 字段级:点名 reasoning_effort / thinking.type / enable_thinking / chat_template_kwargs
///  - 笼统的 invalid arguments:按「最冷门→最常用」剪掉一个当前发出的字段
/// </summary>
public static class ThinkingAdapt
{
    private const int MaxBodyChars = 4096;
    private static readonly Regex QuotedToken = new("['\"`]([A-Za-z0-9_\\-]+)['\"`]", RegexOptions.Compiled);
    private static readonly Regex BracketList = new(@"\[([^\]\r\n]{1,400})\]", RegexOptions.Compiled);
    private static readonly Regex SimpleWord = new("^[a-z0-9_\\-]+$", RegexOptions.Compiled);

    private static readonly string[] EnumMarkers =
    {
        "should be one of", "must be one of", "expected one of", "supported values are",
        "supported values:", "supported values", "valid values are", "valid values:",
        "allowed values are", "one of:", "should be", "must be",
    };

    /// <summary>
    /// 读错误报文学习该模型的思考字段能力。有变化返回 true(调用方应重建请求重发);
    /// 报文与字段无关或学不到新东西返回 false。
    /// </summary>
    public static bool TryAdapt(ModelEndpoint ep, string? errorBody)
    {
        if (ep.Format != ChatFormat.OpenAi || string.IsNullOrWhiteSpace(errorBody))
            return false;
        if (ThinkingWire.ChannelOf(ep.ProviderId, ep.Format, ep.Model) != ThinkingChannel.Effort)
            return false;

        var plan = ThinkingWire.Build(ep);
        if (plan.Extra is not { Count: > 0 } extra)
            return false;

        var sent = ThinkingWire.SentFields(extra);
        if (sent == ThinkingFields.None)
            return false;

        var body = errorBody.Length > MaxBodyChars ? errorBody[..MaxBodyChars] : errorBody;
        var lower = body.ToLowerInvariant();

        var namedTemplate = lower.Contains("chat_template_kwargs") || lower.Contains("chat_template");
        var withoutTemplate = namedTemplate
            ? lower.Replace("chat_template_kwargs.thinking", "")
                .Replace("chat_template_kwargs", "")
                .Replace("chat_template", "")
            : lower;
        var namedEnable = withoutTemplate.Contains("enable_thinking");
        var namedEffort = withoutTemplate.Contains("reasoning_effort") || withoutTemplate.Contains("reasoningeffort");
        var namedThinking = withoutTemplate.Contains("thinking.type") || withoutTemplate.Contains("thinking_type")
            || withoutTemplate.Contains("\"thinking\"") || withoutTemplate.Contains("'thinking'")
            || withoutTemplate.Contains("`thinking`") || withoutTemplate.Contains("thinking type");

        var allowed = ParseAllowed(lower);
        var enumForEffort = allowed is { Count: > 0 }
            && (namedEffort || (!namedThinking && LooksLikeEfforts(allowed)));
        var enumForType = allowed is { Count: > 0 }
            && (namedThinking || (!namedEffort && LooksLikeThinkingTypes(allowed)));

        var before = ThinkingCapabilities.Get(ep.ProviderId, ep.Model) ?? new ThinkingCapability();
        var cap = before.Clone();
        var namedAny = namedTemplate || namedEnable || namedEffort || namedThinking;

        if (namedTemplate && sent.HasFlag(ThinkingFields.ChatTemplate))
            cap.ChatTemplate = false;
        if (namedEnable && sent.HasFlag(ThinkingFields.EnableThinking))
            cap.EnableThinking = false;

        if (namedEffort && sent.HasFlag(ThinkingFields.Effort))
        {
            if (enumForEffort)
                ApplyEffortEnum(ep, extra, allowed!, cap);
            else
                cap.Effort = false;
        }
        else if (enumForEffort && sent.HasFlag(ThinkingFields.Effort))
        {
            ApplyEffortEnum(ep, extra, allowed!, cap);
        }

        if (namedThinking && sent.HasFlag(ThinkingFields.ThinkingType))
        {
            if (enumForType)
                ApplyThinkingTypeEnum(ep, extra, allowed!, cap);
            else
                cap.ThinkingType = false;
        }
        else if (enumForType && sent.HasFlag(ThinkingFields.ThinkingType))
        {
            ApplyThinkingTypeEnum(ep, extra, allowed!, cap);
        }

        if (cap.SameAs(before))
        {
            // 报文没点名字段(不少网关只回一句 invalid arguments):
            // 按最冷门到最常用的顺序剪掉一个当前发出的字段,重试自然收窄。
            if (namedAny || !LooksLikeArgumentError(lower))
                return false;
            if (sent.HasFlag(ThinkingFields.ChatTemplate))
                cap.ChatTemplate = false;
            else if (sent.HasFlag(ThinkingFields.EnableThinking))
                cap.EnableThinking = false;
            else if (sent.HasFlag(ThinkingFields.ThinkingType))
                cap.ThinkingType = false;
            else if (sent.HasFlag(ThinkingFields.Effort))
                cap.Effort = false;
            else
                return false;
        }

        return ThinkingCapabilities.Set(ep.ProviderId, ep.Model, cap);
    }

    private static void ApplyEffortEnum(ModelEndpoint ep, JsonObject extra, List<string> allowed, ThinkingCapability cap)
    {
        if (ep.ThinkingEnabled)
        {
            var level = ThinkingWire.ResolveLevel(ep.ThinkingLevel, null);
            var mapped = ThinkingWire.MapEffort(level, allowed, ThinkingWire.NativeMaxAllowed(ep));
            var sentValue = (string?)extra["reasoning_effort"];
            if (mapped is not null && mapped != "none" && mapped != sentValue)
                cap.Efforts = allowed;
            else
                cap.Effort = false;
        }
        else if (!allowed.Contains("none"))
        {
            // 关思考时发的是 none;枚举里没有 none 就记下列表(下次不再发),否则只能整字段放弃。
            cap.Efforts = allowed;
        }
        else
        {
            cap.Effort = false;
        }
    }

    private static void ApplyThinkingTypeEnum(ModelEndpoint ep, JsonObject extra, List<string> allowed, ThinkingCapability cap)
    {
        var picked = ThinkingWire.PickThinkingType(allowed, ep.ThinkingEnabled);
        var sentType = (extra["thinking"] as JsonObject)?["type"]?.GetValue<string>();
        if (picked is not null && picked != sentType)
            cap.ThinkingTypes = allowed;
        else
            cap.ThinkingType = false;
    }

    private static List<string>? ParseAllowed(string lower)
    {
        foreach (var marker in EnumMarkers)
        {
            var idx = lower.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0)
                continue;

            var tail = lower[(idx + marker.Length)..];
            var lineEnd = tail.IndexOf('\n');
            if (lineEnd > 0)
                tail = tail[..lineEnd];
            if (tail.Length > 400)
                tail = tail[..400];

            var values = new List<string>();
            foreach (Match m in QuotedToken.Matches(tail))
                AddToken(values, m.Groups[1].Value);

            if (values.Count == 0)
            {
                var bracket = BracketList.Match(tail);
                var source = bracket.Success ? bracket.Groups[1].Value : tail;
                if (!bracket.Success)
                {
                    var dot = source.IndexOf('.');
                    if (dot >= 0)
                        source = source[..dot];
                }
                foreach (var part in source.Split(new[] { ',', '|' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var word = part.Trim()
                        .Trim('.', ';', ':', '(', ')', '"', '\'', '`', '{', '}', '[', ']')
                        .Trim();
                    if (SimpleWord.IsMatch(word))
                        AddToken(values, word);
                }
            }

            if (values.Count > 0)
                return values;
        }
        return null;
    }

    private static void AddToken(List<string> into, string raw)
    {
        var value = raw.Trim().ToLowerInvariant();
        if (value.Length is 0 or > 32 || !SimpleWord.IsMatch(value))
            return;
        if (!into.Contains(value))
            into.Add(value);
    }

    private static bool LooksLikeEfforts(List<string> allowed) =>
        ThinkingWire.CanonicalEfforts.Any(allowed.Contains);

    private static bool LooksLikeThinkingTypes(List<string> allowed) =>
        allowed.Any(v => v is "enabled" or "disabled" or "auto" or "adaptive");

    private static bool LooksLikeArgumentError(string lower) =>
        lower.Contains("invalid argument") || lower.Contains("invalid_argument")
        || lower.Contains("invalid parameter") || lower.Contains("invalid_parameter")
        || lower.Contains("unexpected") || lower.Contains("unrecognized") || lower.Contains("unknown")
        || lower.Contains("extra input") || lower.Contains("extra field") || lower.Contains("additional")
        || lower.Contains("not permitted") || lower.Contains("not allowed")
        || lower.Contains("unsupported") || lower.Contains("not supported");
}
