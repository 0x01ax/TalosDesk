using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TalosDesk.Agent;
using TalosDesk.Hosts;

namespace TalosDesk;

/// <summary>
/// 设置·模型页:厂商接入、密钥、模型清单、思考、出网代理、审批与视觉/embedding 端点。
///
/// 【编辑缓冲】所有改动先落在 <see cref="_edit"/> 这份按厂商分开的副本里,
/// 点「保存」才写回 <see cref="_settings"/> 并落盘 —— 密钥与地址填到一半不该生效。
/// 切厂商时先把控件写回缓冲再读新厂商,密钥绝不串。
/// 对齐 WPF 壳 Agent/SettingsWindow 的模型页。
/// </summary>
public partial class SettingsWindow
{
    /// <summary>模型页的编辑缓冲:按厂商各一份。</summary>
    private readonly Dictionary<string, ProviderSettings> _edit = new();

    /// <summary>缓冲里当前正在编辑的厂商 id。</summary>
    private string _editingProviderId = ProviderCatalog.CustomId;

    /// <summary>缓冲里的全局默认代理;和其他模型配置一样,点「保存」才落到 _settings。</summary>
    private string _editingGlobalProxyId = "";

    /// <summary>可编辑模型下拉与两个勾选框的事件只挂一次。</summary>
    private bool _pageHandlersHooked;

    /// <summary>程序回写思考勾选框时置位,防止 IsCheckedChanged 把「自动」误写成显式开关。</summary>
    private bool _syncingThinking;

    // ---- 载入 ----

    /// <summary>把已存配置刷到模型页控件上。只在进窗口时调一次。</summary>
    private void LoadModelPage()
    {
        _edit.Clear();
        foreach (var kv in _settings.Providers)
            _edit[kv.Key] = kv.Value.Clone();

        ResetProviderList(_settings.ActiveProviderId);
        LoadProviderFields();

        StepsBox.Text = _settings.MaxSteps.ToString();

        _editingGlobalProxyId = _settings.ProxyId;
        ResetGlobalProxyList();

        SelectByTag(ApprovalBox, ApprovalPolicy.ModeId(ApprovalPolicy.ParseMode(_settings.ApprovalMode)));

        VisionBaseUrlBox.Text = _settings.VisionBaseUrl;
        VisionModelBox.Text = _settings.VisionModel;
        SelectByTag(VisionFormatBox, ChatFormats.Id(ChatFormats.Parse(_settings.VisionFormat)));
        VisionKeyBox.Text = _settings.VisionApiKey;

        EmbeddingBaseUrlBox.Text = _settings.EmbeddingBaseUrl;
        EmbeddingModelBox.Text = _settings.EmbeddingModel;
        EmbedKeyBox.Text = _settings.EmbeddingApiKey;

        // 可编辑下拉敲字时不触发 SelectedItem 变化,思考开关得跟着改。
        // 勾选框在 Avalonia 里只有 IsCheckedChanged,事件在代码里挂。
        if (!_pageHandlersHooked)
        {
            _pageHandlersHooked = true;
            ModelCombo.PropertyChanged += (_, e) =>
            {
                if (e.Property == ComboBox.TextProperty)
                    SyncThinkingToModel();
            };
            EnableCheck.IsCheckedChanged += OnEnableToggled;
            ThinkingCheck.IsCheckedChanged += OnThinkingToggled;
        }
    }

    private void ResetProviderList(string selectId)
    {
        var views = Settings.BuildViews(_edit).Select(v => new ProviderChoice(v)).ToList();
        ProviderBox.ItemsSource = views;
        ProviderBox.SelectedItem = views.FirstOrDefault(v => v.Id == selectId)
            ?? views.FirstOrDefault(v => v.View.Custom) ?? views[0];
        _editingProviderId = SelectedView.Id;
    }

    private ProviderView SelectedView =>
        (ProviderBox.SelectedItem as ProviderChoice)?.View ?? Settings.BuildViews(_edit)[0];

    /// <summary>取(必要时按预制项建)缓冲里某厂商的配置。</summary>
    private ProviderSettings EditEntry(string id)
    {
        if (_edit.TryGetValue(id, out var p))
            return p;

        var preset = ProviderCatalog.ById(id);
        var fresh = new ProviderSettings
        {
            BaseUrl = preset.BaseUrl,
            Format = ChatFormats.Id(preset.Format),
            Model = preset.Models.FirstOrDefault() ?? "",
        };
        _edit[id] = fresh;
        return fresh;
    }

    /// <summary>把缓冲里当前厂商的配置刷到控件上。</summary>
    private void LoadProviderFields()
    {
        var view = SelectedView;
        var custom = view.Custom;
        var entry = EditEntry(view.Id);

        ProviderNote.Text = Loc.T(view.Note);
        EnableCheck.IsChecked = entry.Enabled;
        RemoveCustomButton.IsVisible = custom;
        NamePanel.IsVisible = custom;
        NameBox.Text = custom ? entry.Name : "";
        FormatPanel.IsVisible = custom;
        BaseUrlBox.IsReadOnly = !custom;
        BaseUrlBox.Text = custom ? entry.BaseUrl : view.BaseUrl;
        ApiKeyBox.Text = entry.ApiKey;

        // 模型候选:优先吃接口拉到的清单,没拉过回落预制清单;已存的一定保留在列。
        var models = ModelOptions(view, entry);
        ModelCombo.ItemsSource = models;
        ModelCombo.SelectedItem = models.FirstOrDefault(m => m.Name == entry.Model) ?? models.FirstOrDefault();
        SelectByTag(FormatBox, custom ? entry.Format : ChatFormats.Id(view.Format));

        // 自动(null)的厂商按模型能力展示默认值:支持思考就勾上,不支持置灰不勾。
        _syncingThinking = true;
        ThinkingCheck.IsChecked = entry.ThinkingEnabled ?? SupportsThinking();
        _syncingThinking = false;
        SelectByTag(ThinkingLevelBox, ThinkingWire.NormalizeLevel(entry.ThinkingLevel));
        UpdateThinkingState();

        LoadProviderProxy(entry);

        UpdateFetchState();
        if (entry.Enabled && !string.IsNullOrWhiteSpace(entry.ApiKey))
            BeginFetchModels(force: false);
    }

    /// <summary>模型候选项:接口拉到的清单优先,预制清单是没网时的回落;已存模型不丢。</summary>
    private static List<ModelChoice> ModelOptions(ProviderView view, ProviderSettings entry)
    {
        var names = ModelCatalog.Cached(view.Id)?.ToList() ?? view.Models.ToList();
        if (!string.IsNullOrEmpty(entry.Model) && !names.Contains(entry.Model))
            names.Insert(0, entry.Model);
        return names.Select(name => new ModelChoice(name, ModelCapabilities.SupportsVision(view.Id, name))).ToList();
    }

    /// <summary>把控件上的值写回缓冲里当前厂商那份。</summary>
    private void FlushProviderFields()
    {
        var preset = ProviderCatalog.ById(_editingProviderId);
        var custom = ProviderCatalog.IsCustomId(_editingProviderId);
        var entry = EditEntry(_editingProviderId);

        entry.Enabled = EnableCheck.IsChecked == true;
        entry.ApiKey = (ApiKeyBox.Text ?? "").Trim();
        entry.Name = custom ? (NameBox.Text ?? "").Trim() : "";
        entry.BaseUrl = custom ? (BaseUrlBox.Text ?? "").Trim() : preset.BaseUrl;
        entry.Model = CurrentModel();
        entry.Format = custom ? CurrentFormat() : ChatFormats.Id(preset.Format);
        entry.ThinkingEnabled = ThinkingCheck.IsEnabled ? ThinkingCheck.IsChecked == true : null;
        entry.ThinkingLevel = ThinkingWire.NormalizeLevel(TagOf(ThinkingLevelBox));
        entry.ProxyId = SelectedId(ProviderProxyBox);
    }

    // ---- 出网代理 ----

    /// <summary>下拉项:Id 是存进配置的值,Label 是给人看的。</summary>
    private sealed record ProxyChoice(string Id, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>厂商下拉项:展示用 Show,配置按 View.Id 走。</summary>
    private sealed record ProviderChoice(ProviderView View)
    {
        public string Id => View.Id;

        public override string ToString() => Loc.T(View.Name);
    }

    /// <summary>模型下拉项:小眼睛改成文字尾巴,免得依赖图标字体。</summary>
    private sealed record ModelChoice(string Name, bool Vision)
    {
        public override string ToString() => Vision ? Name + Loc.T("   · 可看图") : Name;
    }

    /// <summary>
    /// 代理候选。厂商级多两项语义:「跟随全局」与「强制直连」——
    /// 全局配了代理但某家不该绕的时候,得能单独说不要。
    /// 已经删掉的代理设置也留一个占位项,否则一开设置页就把用户的选择静默改成直连。
    /// </summary>
    private static List<ProxyChoice> ProxyChoices(bool includeFollowGlobal, string currentId = "")
    {
        var choices = new List<ProxyChoice>
        {
            new("", includeFollowGlobal ? Loc.T("跟随全局设置") : Loc.T("直连(不用代理)")),
        };

        if (includeFollowGlobal)
            choices.Add(new(Settings.DirectProxyId, Loc.T("不用代理(强制直连)")));

        foreach (var proxy in ProxyStore.Instance.Proxies
                     .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            choices.Add(new(proxy.Id, proxy.MenuLabel));

        if (currentId.Length > 0 && currentId != Settings.DirectProxyId
            && choices.All(c => c.Id != currentId))
            choices.Add(new(currentId, Loc.T("(这条代理设置已被删除)")));

        return choices;
    }

    private void ResetGlobalProxyList()
    {
        var choices = ProxyChoices(includeFollowGlobal: false, currentId: _settings.ProxyId);
        GlobalProxyBox.ItemsSource = choices;
        GlobalProxyBox.SelectedItem = choices.FirstOrDefault(c => c.Id == _editingGlobalProxyId) ?? choices[0];
    }

    private void LoadProviderProxy(ProviderSettings entry)
    {
        var choices = ProxyChoices(includeFollowGlobal: true, currentId: entry.ProxyId);
        ProviderProxyBox.ItemsSource = choices;
        ProviderProxyBox.SelectedItem = choices.FirstOrDefault(c => c.Id == entry.ProxyId) ?? choices[0];
    }

    /// <summary>读下拉当前项的 Id(字符串或 Tag 都认)。</summary>
    private static string SelectedId(ComboBox box) => box.SelectedItem switch
    {
        ProxyChoice choice => choice.Id,
        ComboBoxItem item => item.Tag?.ToString() ?? "",
        _ => "",
    };

    /// <summary>
    /// 拉模型清单时的代理:按正在编辑的那份配置算(而不是已保存那份),
    /// 否则用户在设置页刚选完代理、还没保存就点「从接口获取」,走的是旧连路。
    /// </summary>
    private string ResolveEditingProxy(string providerId)
    {
        var own = _edit.TryGetValue(providerId, out var entry) ? entry.ProxyId : "";
        if (string.Equals(own, Settings.DirectProxyId, StringComparison.Ordinal))
            return "";
        if (!string.IsNullOrWhiteSpace(own))
            return own;
        return string.Equals(_editingGlobalProxyId, Settings.DirectProxyId, StringComparison.Ordinal)
            ? ""
            : _editingGlobalProxyId;
    }

    private void OnProviderProxyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        EditEntry(_editingProviderId).ProxyId = SelectedId(ProviderProxyBox);
    }

    private void OnGlobalProxyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        _editingGlobalProxyId = SelectedId(GlobalProxyBox);
    }

    // ---- 厂商切换与增删 ----

    private void OnProviderChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        // 先把上一个厂商的编辑写回它自己的缓冲,再读新厂商 —— 密钥/地址/模型都不跨界。
        FlushProviderFields();
        _editingProviderId = SelectedView.Id;
        LoadProviderFields();
    }

    /// <summary>
    /// 加一个自定义厂商:进缓冲、进下拉、当场选中。
    /// 保存前就反映到下拉 —— 加完立刻能填地址密钥,不用先存一遍。
    /// </summary>
    private void OnAddCustom(object? sender, RoutedEventArgs e)
    {
        FlushProviderFields();

        var id = Settings.NextCustomId(_edit.Keys);
        _edit[id] = new ProviderSettings { Enabled = true };

        ResetProviderList(id);
        LoadProviderFields();
    }

    /// <summary>
    /// 删除当前自定义厂商:密钥跟着没,删前问一句。
    /// 活动厂商是它时先落回第一个预制,保存时再按选中的厂商修正。
    /// </summary>
    private async void OnRemoveCustom(object? sender, RoutedEventArgs e)
    {
        var view = SelectedView;
        if (!view.Custom)
            return;

        var ok = await Controls.ConfirmDialog.AskAsync(this, Loc.T("删除厂商"),
            Loc.T($"删除自定义厂商「{view.Name}」?它的密钥与模型配置会一起移除。"));
        if (!ok)
            return;

        _edit.Remove(view.Id);
        if (_settings.ActiveProviderId == view.Id)
            _settings.ActiveProviderId = ProviderCatalog.All[0].Id;

        var next = Settings.BuildViews(_edit).FirstOrDefault(v => v.Custom)?.Id
            ?? ProviderCatalog.All[0].Id;
        ResetProviderList(next);
        LoadProviderFields();
    }

    private void OnEnableToggled(object? sender, RoutedEventArgs e)
    {
        if (_loading)
            return;

        EditEntry(_editingProviderId).Enabled = EnableCheck.IsChecked == true;

        // 刚启用就顺手拉一次模型清单:启用就是为了选模型,别让用户再点一次。
        if (EnableCheck.IsChecked == true)
            BeginFetchModels(force: false);
    }

    private void OnFormatChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncingThinking)
            return;

        SyncThinkingToModel();
    }

    private void OnModelChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncingThinking)
            return;

        SyncThinkingToModel();
    }

    private void OnThinkingToggled(object? sender, RoutedEventArgs e)
    {
        if (_loading || _syncingThinking)
            return;

        EditEntry(_editingProviderId).ThinkingEnabled = ThinkingCheck.IsChecked == true;
        UpdateThinkingState();
    }

    private string CurrentFormat() => TagOf(FormatBox) == ChatFormats.AnthropicId
        ? ChatFormats.AnthropicId
        : ChatFormats.OpenAiId;

    private string CurrentModel() =>
        ModelCombo.SelectedItem is ModelChoice option ? option.Name : (ModelCombo.Text ?? "").Trim();

    /// <summary>当前 厂商×协议×模型 收不收思考参数。不收的置灰开关并提示。</summary>
    private bool SupportsThinking() =>
        ModelCapabilities.SupportsThinking(SelectedView.Id, ChatFormats.Parse(CurrentFormat()), CurrentModel());

    // ---- 模型清单拉取 ----

    /// <summary>
    /// 后台拉当前厂商的模型清单。成功回填下拉,失败保留旧清单并在状态行说原因。
    ///
    /// 【为什么后台】拉取要走网络,堵在 UI 线程上窗口会假死;
    /// 回来时窗口可能已经切了厂商/关了,所以只认 _editingProviderId 还是目标厂商的那次。
    /// </summary>
    private void BeginFetchModels(bool force)
    {
        var view = SelectedView;
        var baseUrl = view.Custom ? (BaseUrlBox.Text ?? "").Trim() : view.BaseUrl;
        var apiKey = (ApiKeyBox.Text ?? "").Trim();
        var format = ChatFormats.Parse(CurrentFormat());
        var target = view.Id;

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
        {
            FetchStateText.Text = Loc.T("先填接口地址与 API Key,再拉模型清单。");
            return;
        }

        FetchModelsButton.IsEnabled = false;
        FetchStateText.Text = Loc.T("正在拉模型清单…");

        // 代理 id 在 UI 线程上先算好:后台任务里不应该再去读正在被编辑的字典。
        var proxyId = ResolveEditingProxy(target);

        _ = Task.Run(async () =>
        {
            // 拉清单跟对话请求走同一条连路:海外中转站不走代理的话,这里也拉不到。
            var result = await ModelCatalog.RefreshAsync(target, baseUrl, apiKey, format, force,
                proxyId: proxyId);

            Dispatcher.UIThread.Post(() =>
            {
                FetchModelsButton.IsEnabled = true;
                if (_editingProviderId != target)
                    return;

                FetchStateText.Text = result.Ok
                    ? Loc.T($"已从接口拉到 {result.Models.Count} 个模型。")
                    : result.Error ?? Loc.T("拉取失败。");
                if (result.Ok)
                    RepopulateModels();
            });
        });
    }

    /// <summary>拉成功后回填下拉;当前选中的模型不动(不在新清单里就留在列首)。</summary>
    private void RepopulateModels()
    {
        var view = SelectedView;
        var entry = EditEntry(view.Id);
        var current = CurrentModel();
        var models = ModelOptions(view, entry);
        if (!string.IsNullOrEmpty(current) && models.All(m => m.Name != current))
            models.Insert(0, new ModelChoice(current, ModelCapabilities.SupportsVision(view.Id, current)));

        // 回填清单时选项对象换了但当前模型没变:不能当成「换了模型」把思考开关重置。
        _syncingThinking = true;
        try
        {
            ModelCombo.ItemsSource = models;
            ModelCombo.SelectedItem = models.FirstOrDefault(m => m.Name == current) ?? models.FirstOrDefault();
        }
        finally
        {
            _syncingThinking = false;
        }
        UpdateFetchState();
    }

    private void OnFetchModels(object? sender, RoutedEventArgs e) => BeginFetchModels(force: true);

    /// <summary>状态行:有缓存报数量,没缓存说清单从哪来。</summary>
    private void UpdateFetchState()
    {
        var cached = ModelCatalog.Cached(_editingProviderId);
        FetchStateText.Text = cached is null
            ? Loc.T("模型清单从厂商接口 GET /models 实时拉取;预制清单只是没网时的回落。")
            : Loc.T($"接口清单 {cached.Count} 个模型;下拉里也能直接选。");
    }

    private void UpdateThinkingState()
    {
        var supported = SupportsThinking();
        ThinkingCheck.IsEnabled = supported;
        ThinkingLevelBox.IsEnabled = supported && ThinkingCheck.IsChecked == true;
    }

    /// <summary>
    /// 换了模型或协议:思考开关回到新模型的默认档(支持就勾上、不支持就置灰不勾)。
    /// 自动策略下「支持思考的模型默认开启」,这里展示的就是实际的默认。
    /// </summary>
    private void SyncThinkingToModel()
    {
        var supported = SupportsThinking();
        _syncingThinking = true;
        ThinkingCheck.IsChecked = supported;
        _syncingThinking = false;
        UpdateThinkingState();
    }

    private void OnApprovalModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        // 审批模式只在保存时落到配置,这里不用做什么;留着是为了 XAML 里能挂事件。
    }

    // ---- 密钥掩码 ----

    /// <summary>「显示/隐藏」切换:明文只是临时看一眼,值一直在同一个框里。</summary>
    private void OnToggleKeyReveal(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string prefix } reveal)
            return;

        var box = prefix switch
        {
            "Api" => ApiKeyBox,
            "Vision" => VisionKeyBox,
            _ => EmbedKeyBox,
        };

        var show = box.PasswordChar != '\0';
        box.PasswordChar = show ? '\0' : '●';
        reveal.Content = show ? Loc.T("隐藏") : Loc.T("显示");
        if (show)
            box.Focus();
    }

    // ---- 折叠区 ----

    private void OnToggleVision(object? sender, PointerPressedEventArgs e)
    {
        var open = !VisionPanel.IsVisible;
        VisionPanel.IsVisible = open;
        VisionHeader.Text = open ? Loc.T("视觉模型 ▴") : Loc.T("视觉模型 ▾");
    }

    private void OnToggleEmbed(object? sender, PointerPressedEventArgs e)
    {
        var open = !EmbedPanel.IsVisible;
        EmbedPanel.IsVisible = open;
        EmbedHeader.Text = open ? Loc.T("知识库 Embedding ▴") : Loc.T("知识库 Embedding ▾");
    }

    // ---- 保存 ----

    /// <summary>把模型页的全部改动写回配置对象(落盘交给调用方)。</summary>
    private void SaveModelPage()
    {
        FlushProviderFields();
        _settings.Providers = _edit.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());

        // 保存即生效:选中的厂商启用了就把对话切过去(用户在这页选了谁就用谁),
        // 选中的没启用则不动,免得把正在用的对话切停。
        var view = SelectedView;
        if (_settings.ProviderOf(view.Id).Enabled)
            _settings.ActiveProviderId = view.Id;

        _settings.ApprovalMode = ApprovalPolicy.ModeId(ApprovalPolicy.ParseMode(TagOf(ApprovalBox)));
        if (int.TryParse((StepsBox.Text ?? "").Trim(), out var steps))
            _settings.MaxSteps = Math.Clamp(steps, 1, 64);

        _settings.ProxyId = _editingGlobalProxyId;

        _settings.VisionBaseUrl = (VisionBaseUrlBox.Text ?? "").Trim();
        _settings.VisionModel = (VisionModelBox.Text ?? "").Trim();
        _settings.VisionFormat = TagOf(VisionFormatBox) == ChatFormats.AnthropicId
            ? ChatFormats.AnthropicId
            : ChatFormats.OpenAiId;
        _settings.VisionApiKey = (VisionKeyBox.Text ?? "").Trim();

        _settings.EmbeddingBaseUrl = (EmbeddingBaseUrlBox.Text ?? "").Trim();
        _settings.EmbeddingModel = (EmbeddingModelBox.Text ?? "").Trim();
        _settings.EmbeddingApiKey = (EmbedKeyBox.Text ?? "").Trim();
    }

    // ---- 下拉小件 ----

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem { Tag: string value } && value == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static string TagOf(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
}
