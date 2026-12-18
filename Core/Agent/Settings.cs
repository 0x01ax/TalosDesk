using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TalosDesk.Hosts;

namespace TalosDesk.Agent;

/// <summary>
/// 模型接入配置。放在用户目录而不是程序目录:
/// 免安装版可能被放在只读路径下,而 key 也不该跟着仓库走。
/// </summary>
public sealed class Settings
{
    /// <summary>
    /// 每个厂商一份独立配置:密钥/地址/模型/协议/思考都跟着厂商走。
    /// 切厂商时界面上只会出现该厂商自己的密钥,绝不串。
    /// </summary>
    public Dictionary<string, ProviderSettings> Providers { get; set; } = new();

    /// <summary>对话框模型选择器里当前选中的厂商 id。</summary>
    public string ActiveProviderId { get; set; } = ProviderCatalog.CustomId;

    /// <summary>一次对话里最多往返几步。防止模型陷在「看输出再试一次」里出不来;
    /// 耗尽时不戛然而止,会让模型拿已有结果总结收尾。</summary>
    public int MaxSteps { get; set; } = 24;

    /// <summary>审批模式:manual(人工确认) / smart(智能确认) / auto(自动执行)。</summary>
    public string ApprovalMode { get; set; } = "manual";

    /// <summary>
    /// 按「厂商::模型」记账的 token 估算系数:上下文口径靠它对齐,
    /// 落盘后重启仍沿用校准结果,不必从 1.0 重新猜。
    /// </summary>
    public Dictionary<string, double> TokenFactors { get; set; } = new();

    /// <summary>
    /// 按「厂商::模型」记账的思考字段能力:自定义网关靠 400/422 自适应学到的
    /// 字段开关与允许枚举,落盘后重启不必重新撞一遍。
    /// </summary>
    public Dictionary<string, ThinkingCapability> ThinkingCaps { get; set; } = new();

    /// <summary>
    /// 思考默认值迁移标记:旧配置的 thinkingEnabled=false 是两态时代的默认关,
    /// 读入时改成 null(自动),让支持思考的模型默认开。落盘一次后置 true,
    /// 之后用户显式关掉的 false 原样保留,不再被迁移。
    /// </summary>
    public bool ThinkingAutoMigrated { get; set; }

    /// <summary>
    /// 思考强度默认档迁移标记:旧版默认值是 medium,新默认改为 auto(按问题难度自动选强度)。
    /// 没有该标记的旧配置把 medium 当作旧默认改为 auto,其它显式档位保留;落盘一次后不再迁移。
    /// </summary>
    public bool ThinkingLevelAutoMigrated { get; set; }

    // ---- 出网代理 ----

    /// <summary>
    /// 所有模型请求默认走哪条代理设置(存 ProxyRecord.Id);空 = 直连。
    /// 海外中转站与国内直连可达的厂商可以并存,所以厂商级还能各自覆盖。
    /// </summary>
    public string ProxyId { get; set; } = "";

    /// <summary>厂商级代理的“强制直连”标记:全局配了代理,这一家也不走。</summary>
    public const string DirectProxyId = "direct";

    /// <summary>
    /// 某厂商实际用的代理 id(空串 = 直连)。
    /// 厂商自己选了就用它的;没选就跟着全局;全局也是空就是直连。
    /// </summary>
    public string ResolveProxyId(string providerId, ProviderSettings? settings = null)
    {
        var own = (settings ?? ProviderOf(providerId)).ProxyId;
        if (string.Equals(own, DirectProxyId, StringComparison.Ordinal))
            return "";
        if (!string.IsNullOrWhiteSpace(own))
            return own;
        return string.Equals(ProxyId, DirectProxyId, StringComparison.Ordinal) ? "" : ProxyId;
    }

    // ---- 视觉模型(RDP/VNC 画面操作专用,可选) ----

    public string VisionBaseUrl { get; set; } = "";
    public string VisionModel { get; set; } = "";
    public string VisionFormat { get; set; } = "openai";

    [JsonIgnore]
    public string VisionApiKey { get; set; } = "";

    public string? VisionApiKeyCipher { get; set; }

    // ---- Embedding(知识库语义检索,可选;不配就走本地 BM25) ----

    public string EmbeddingBaseUrl { get; set; } = "";
    public string EmbeddingModel { get; set; } = "";

    [JsonIgnore]
    public string EmbeddingApiKey { get; set; } = "";

    public string? EmbeddingApiKeyCipher { get; set; }

    // 计算属性不落盘:settings.json 里只留用户真配出来的字段,读回来也没人吃它们。
    [JsonIgnore]
    public bool IsConfigured => ActiveEndpoint().IsConfigured;

    /// <summary>视觉模型配齐了没有(独立端点)。</summary>
    [JsonIgnore]
    public bool IsVisionConfigured =>
        !string.IsNullOrWhiteSpace(VisionBaseUrl)
        && !string.IsNullOrWhiteSpace(VisionApiKey)
        && !string.IsNullOrWhiteSpace(VisionModel);

    /// <summary>
    /// 视觉能力可用:独立配了视觉端点,或当前对话模型本身就支持视觉输入。
    /// RDP/VNC 操作工具的注册门控用这个,不再仅看独立端点。
    /// </summary>
    [JsonIgnore]
    public bool IsVisionAvailable => IsVisionConfigured || ActiveModelSupportsVision;

    [JsonIgnore]
    private bool ActiveModelSupportsVision
    {
        get
        {
            var p = ProviderOf(ActiveProviderId);
            return p.Enabled && !string.IsNullOrWhiteSpace(p.Model)
                && ModelCapabilities.SupportsVision(ActiveProviderId, p.Model);
        }
    }

    /// <summary>视觉用的接入点:优先独立配置,回落到当前对话模型(它支持视觉时)。</summary>
    public ModelEndpoint EffectiveVisionEndpoint() =>
        IsVisionConfigured ? VisionEndpoint() : ActiveEndpoint();

    [JsonIgnore]
    public bool IsEmbeddingConfigured =>
        !string.IsNullOrWhiteSpace(EmbeddingBaseUrl)
        && !string.IsNullOrWhiteSpace(EmbeddingApiKey)
        && !string.IsNullOrWhiteSpace(EmbeddingModel);

    /// <summary>
    /// 每个模型自己的容量参数(上下文窗口 / 最大输出),按「厂商::模型名」存。
    /// 厂商 /models 接口只回 id、不带这些字段,所以要么用内置参考值,要么用户在这里改。
    /// </summary>
    public Dictionary<string, ModelParams> ModelParams { get; set; } = new();

    /// <summary>取某厂商的配置;没建过就给一份空的(不写进字典,免得空条目落盘)。</summary>
    public ProviderSettings ProviderOf(string id) =>
        Providers.TryGetValue(id, out var p) ? p : new ProviderSettings();

    /// <summary>
    /// 界面上要列的厂商全景:预制按目录序 + 自定义按序号(字典本身无序,排序稳住显示)。
    /// 自定义只列字典里真建过的 —— 没加过就不占位。
    /// </summary>
    public static List<ProviderView> BuildViews(IReadOnlyDictionary<string, ProviderSettings> providers)
    {
        var views = new List<ProviderView>();

        foreach (var preset in ProviderCatalog.All)
        {
            if (preset.Id == ProviderCatalog.CustomId)
                continue;
            views.Add(new ProviderView(
                preset.Id, preset.Name, preset.BaseUrl, preset.Format, false, preset.Models, preset.Note));
        }

        foreach (var kv in providers.Where(kv => ProviderCatalog.IsCustomId(kv.Key))
                     .OrderBy(kv => CustomSuffix(kv.Key)))
        {
            views.Add(new ProviderView(
                kv.Key, CustomName(kv.Key, kv.Value), kv.Value.BaseUrl, kv.Value.FormatEnum, true,
                Array.Empty<string>(),
                "手填接口地址与模型名,协议格式可选 OpenAI 兼容或 Anthropic。"));
        }

        return views;
    }

    /// <summary>当前配置的厂商视图(设置页用编辑缓冲另建一份,见 SettingsWindow)。</summary>
    public List<ProviderView> ProviderViews() => BuildViews(Providers);

    /// <summary>自定义 id 的序号:custom=1、custom-2=2……排序与兜底名字共用。</summary>
    public static int CustomSuffix(string id) =>
        id == ProviderCatalog.CustomId ? 1
        : int.TryParse(id.AsSpan(ProviderCatalog.CustomId.Length + 1), out var n) ? n : 1;

    /// <summary>自定义厂商的显示名:用户起的名字优先;没起就按序号兜底,多个自定义也分得开。</summary>
    public static string CustomName(string id, ProviderSettings? entry = null)
    {
        var name = entry?.Name.Trim() ?? "";
        if (name.Length > 0)
            return name;
        return id == ProviderCatalog.CustomId ? "自定义" : "自定义 " + CustomSuffix(id);
    }

    /// <summary>下一个可用的自定义 id:custom、custom-2、custom-3… 补缺。</summary>
    public static string NextCustomId(IEnumerable<string> existing)
    {
        var taken = new HashSet<string>(existing);
        var id = ProviderCatalog.CustomId;
        for (var n = 2; taken.Contains(id); n++)
            id = ProviderCatalog.CustomId + "-" + n;
        return id;
    }

    /// <summary>对话框当前用的接入点:选中厂商的那份配置,带上该模型的容量参数。</summary>
    public ModelEndpoint ActiveEndpoint()
    {
        var p = ProviderOf(ActiveProviderId);
        var (ctx, maxOut) = EffectiveModelParams(ActiveProviderId, p.Model);
        return p.ToEndpoint(ActiveProviderId, ctx, maxOut, ResolveProxyId(ActiveProviderId, p));
    }

    /// <summary>模型参数字典的键:厂商与模型名都可能带斜杠,用不会撞的分隔符。</summary>
    public static string ModelKey(string providerId, string model) => providerId + "::" + model;

    /// <summary>
    /// 某模型生效的容量参数:上下文窗口先取用户改过的,没改就回落到内置参考值,
    /// 都认不出就给 200K 默认值;最大输出只认用户设的(没设=交给接口默认)。
    /// </summary>
    public (int? ContextWindow, int? MaxOutputTokens) EffectiveModelParams(string providerId, string model)
    {
        ModelParams.TryGetValue(ModelKey(providerId, model), out var p);
        var ctx = p?.ContextWindow ?? ModelInfo.KnownContextWindow(providerId, model) ?? DefaultContextWindow;
        return (ctx, p?.MaxOutputTokens);
    }

    /// <summary>认不出窗口大小的模型统一给 200K 默认,不再显示「未设置」。</summary>
    public const int DefaultContextWindow = 200_000;

    /// <summary>写回某模型的容量参数;两个都清空就把这条删掉,不落盘占位。</summary>
    public void SetModelParams(string providerId, string model, int? contextWindow, int? maxOutputTokens)
    {
        var key = ModelKey(providerId, model);
        if (contextWindow is null && maxOutputTokens is null)
            ModelParams.Remove(key);
        else
            ModelParams[key] = new ModelParams
            {
                ContextWindow = contextWindow,
                MaxOutputTokens = maxOutputTokens,
            };
    }

    /// <summary>视觉接入点:独立的一套地址/密钥/模型,看图不需要思考。</summary>
    public ModelEndpoint VisionEndpoint() => new(
        ProviderCatalog.CustomId, VisionBaseUrl, VisionApiKey, VisionModel,
        ChatFormats.Parse(VisionFormat), false, "medium",
        ProxyId: ResolveProxyId(ProviderCatalog.CustomId));

    /// <summary>读到了老版本的明文密钥:下次保存时要把它换成密文。</summary>
    private bool _plaintextKeyFound;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        // 密钥没配时 ApiKeyCipher 是 null,别把 "apiKeyCipher": null 写进文件充数。
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk");

    public static string FilePath => Path.Combine(Directory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new Settings();

            var settings = FromJson(File.ReadAllText(FilePath));

            // 估算系数按「厂商::模型」落盘:重启后不必从 1.0 重新猜一遍。
            if (settings.TokenFactors is { } factors)
                TokenCalibration.Seed(factors);

            // 思考字段能力同样落盘:重启后不用重新撞 400 学一遍。
            if (settings.ThinkingCaps is { } caps)
                ThinkingCapabilities.Seed(caps);

            // 老版本的明文密钥:已经用上了,顺手重存一次换成密文,免得明文一直留在盘上。
            if (settings._plaintextKeyFound)
                settings.Save();

            return settings;
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取模型配置失败: {ex.Message}");
            return new Settings();
        }
    }

    public void Save() => Save(FilePath);

    /// <summary>写到指定路径(测试用临时路径);同样的原子替换语义。</summary>
    internal void Save(string path)
    {
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            // 先写临时文件再原子替换:写一半崩溃/断电不会损坏已有配置与密钥密文。
            TokenFactors = TokenCalibration.Snapshot();
            ThinkingCaps = ThinkingCapabilities.Snapshot();
            File.WriteAllText(tmp, ToJson());
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存模型配置失败: {ex.Message}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清不掉就算了 */ }
        }
    }

    /// <summary>把 JSON 读成配置,顺手把密钥解出来(密文解不开就当作没配)。</summary>
    internal static Settings FromJson(string json)
    {
        var settings = JsonSerializer.Deserialize<Settings>(json, JsonOptions) ?? new Settings();

        foreach (var p in settings.Providers.Values)
            p.ApiKey = Open(p.ApiKeyCipher);

        settings.VisionApiKey = Open(settings.VisionApiKeyCipher);
        settings.EmbeddingApiKey = Open(settings.EmbeddingApiKeyCipher);

        // 老版本是「全局一份厂商配置」,读进来归到对应厂商名下,下次保存就成新结构。
        var root = JsonNode.Parse(json) as JsonObject;
        if (settings.Providers.Count == 0 && root is not null)
            settings.MigrateLegacy(root);

        // 三态思考开关迁移:旧版的 false 是默认关,视作自动;新文件带着迁移标记,不会再跑。
        if (!settings.ThinkingAutoMigrated)
        {
            foreach (var p in settings.Providers.Values)
                if (p.ThinkingEnabled == false)
                    p.ThinkingEnabled = null;
            settings.ThinkingAutoMigrated = true;
        }

        // 思考强度默认档迁移:旧版默认 medium,新默认 auto(按问题难度自适配);显式低/高/极致保留。
        if (!settings.ThinkingLevelAutoMigrated)
        {
            foreach (var p in settings.Providers.Values)
            {
                var level = ThinkingWire.NormalizeLevel(p.ThinkingLevel);
                p.ThinkingLevel = level == "medium" ? "auto" : level;
            }
            settings.ThinkingLevelAutoMigrated = true;
        }

        return settings;
    }

    /// <summary>
    /// 把 1.0.53 及以前的顶层厂商字段(baseUrl/model/apiKeyCipher/providerId/format/思考)
    /// 归进 Providers 字典。读到明文 apiKey 时标记重存,换成密文。
    /// </summary>
    private void MigrateLegacy(JsonObject root)
    {
        var id = root["providerId"]?.GetValue<string>();
        var baseUrl = root["baseUrl"]?.GetValue<string>() ?? "";
        var model = root["model"]?.GetValue<string>() ?? "";
        var cipher = root["apiKeyCipher"]?.GetValue<string>();
        var plaintext = root["apiKey"]?.GetValue<string>();

        if (string.IsNullOrWhiteSpace(id))
            id = ProviderCatalog.CustomId;
        if (string.IsNullOrWhiteSpace(baseUrl) && string.IsNullOrWhiteSpace(model)
            && string.IsNullOrWhiteSpace(cipher) && string.IsNullOrWhiteSpace(plaintext))
            return;

        if (!string.IsNullOrEmpty(plaintext))
        {
            Providers[id] = new ProviderSettings
            {
                Enabled = true,
                BaseUrl = baseUrl,
                Model = model,
                Format = ChatFormats.Id(ChatFormats.Parse(root["format"]?.GetValue<string>() ?? "openai")),
                ThinkingEnabled = LegacyThinking(root),
                ThinkingLevel = root["thinkingLevel"]?.GetValue<string>() ?? "auto",
                ApiKey = plaintext,
            };
            _plaintextKeyFound = true;
        }
        else
        {
            Providers[id] = new ProviderSettings
            {
                Enabled = true,
                BaseUrl = baseUrl,
                Model = model,
                Format = ChatFormats.Id(ChatFormats.Parse(root["format"]?.GetValue<string>() ?? "openai")),
                ThinkingEnabled = LegacyThinking(root),
                ThinkingLevel = root["thinkingLevel"]?.GetValue<string>() ?? "auto",
                ApiKey = Open(cipher),
            };
        }

        ActiveProviderId = id;
    }

    /// <summary>老版本顶层的思考开关:只有明确开过才保留 true,其余归自动。</summary>
    private static bool? LegacyThinking(JsonObject root) =>
        root["thinkingEnabled"] is JsonValue value && value.TryGetValue<bool>(out var on) && on ? true : null;

    /// <summary>序列化成落盘用的 JSON:密钥只以密文出现,加密失败就宁可不存。</summary>
    internal string ToJson()
    {
        // 写过盘就记上迁移标记:此后的显式选择不再被当作旧默认。
        ThinkingAutoMigrated = true;
        ThinkingLevelAutoMigrated = true;
        foreach (var p in Providers.Values)
            p.ApiKeyCipher = string.IsNullOrEmpty(p.ApiKey) ? null : SecretProtector.Protect(p.ApiKey);

        VisionApiKeyCipher = string.IsNullOrEmpty(VisionApiKey) ? null : SecretProtector.Protect(VisionApiKey);
        EmbeddingApiKeyCipher = string.IsNullOrEmpty(EmbeddingApiKey) ? null : SecretProtector.Protect(EmbeddingApiKey);
        return JsonSerializer.Serialize(this, JsonOptions);
    }

    private static string Open(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher))
            return "";

        try
        {
            return SecretProtector.Unprotect(cipher);
        }
        catch (Exception ex)
        {
            // 换了用户或换了机器就解不开 —— 这不是失败现场,提示一句让人重新填就行。
            AppLog.Write($"解密模型密钥失败: {ex.Message}");
            return "";
        }
    }
}

/// <summary>
/// 单个厂商的接入配置。密钥与其它厂商完全隔离:
/// 明文只在内存,落盘走自己的 <see cref="ApiKeyCipher"/>。
/// </summary>
public sealed class ProviderSettings
{
    /// <summary>启用后才会出现在对话框的模型选择器里。</summary>
    public bool Enabled { get; set; }

    /// <summary>自定义厂商的显示名(用户起,如「公司网关」);预制厂商不用它。</summary>
    public string Name { get; set; } = "";

    public string BaseUrl { get; set; } = "";

    [JsonIgnore]
    public string ApiKey { get; set; } = "";

    public string? ApiKeyCipher { get; set; }

    public string Model { get; set; } = "";

    /// <summary>接口协议 id:openai / anthropic。预制厂商自动定,自定义时用户选。</summary>
    public string Format { get; set; } = "openai";

    /// <summary>
    /// 对话思考开关:null = 自动(支持思考的模型默认开),true/false = 用户显式开关。
    /// 不支持的模型由 ThinkingWire 自动忽略。
    /// </summary>
    public bool? ThinkingEnabled { get; set; }

    /// <summary>思考强度:auto(自动匹配问题难度) / low / medium / high / extreme。</summary>
    public string ThinkingLevel { get; set; } = "auto";

    /// <summary>
    /// 这一家单独走哪条代理设置。空 = 跟随全局;"direct" = 就算全局配了代理也直连。
    /// 海外中转站常常需要代理、国内厂商不该绕,所以两家放一个对话里也要各走各的。
    /// </summary>
    public string ProxyId { get; set; } = "";

    [JsonIgnore]
    public ChatFormat FormatEnum => ChatFormats.Parse(Format);

    public ModelEndpoint ToEndpoint(string providerId, int? contextWindow = null, int? maxOutputTokens = null,
        string proxyId = "") => new(
        providerId, BaseUrl, ApiKey, Model, FormatEnum,
        ThinkingEnabled ?? ModelCapabilities.SupportsThinking(providerId, FormatEnum, Model),
        ThinkingLevel, contextWindow, maxOutputTokens, proxyId);

    public ProviderSettings Clone() => new()
    {
        Enabled = Enabled,
        Name = Name,
        BaseUrl = BaseUrl,
        ApiKey = ApiKey,
        ApiKeyCipher = ApiKeyCipher,
        Model = Model,
        Format = Format,
        ThinkingEnabled = ThinkingEnabled,
        ThinkingLevel = ThinkingLevel,
        ProxyId = ProxyId,
    };
}

/// <summary>
/// 一次请求要用的接入点快照。客户端与思考装配只认它,
/// 不抱整个 Settings —— 主对话与视觉各拿各的,互不干扰。
/// </summary>
public sealed record ModelEndpoint(
    string ProviderId,
    string BaseUrl,
    string ApiKey,
    string Model,
    ChatFormat Format,
    bool ThinkingEnabled,
    string ThinkingLevel,
    int? ContextWindow = null,
    int? MaxOutputTokens = null,
    string ProxyId = "")
{
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(Model);
}

/// <summary>
/// 单个模型的容量参数。两项都可空:
/// 空上下文窗口=用内置参考值或不裁;空最大输出=交给接口默认。
/// </summary>
public sealed class ModelParams
{
    /// <summary>上下文窗口(tokens):一次请求能吃的总 token 上限,超了就裁掉最早的历史。</summary>
    public int? ContextWindow { get; set; }

    /// <summary>最大输出(tokens):回给模型做 max_tokens,管住单轮回复长度与成本。</summary>
    public int? MaxOutputTokens { get; set; }
}
