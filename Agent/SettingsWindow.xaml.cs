using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TalosDesk.Chrome;
using TalosDesk.Hosts;
using TalosDesk.Terminal;
using TalosDesk.Theming;

namespace TalosDesk.Agent;

/// <summary>
/// 设置窗口:外观 / 快捷键 / 模型 三页。
///
/// 【★ 外观与快捷键是「即时生效」的】
/// 改主题、字号、键位,点下去主窗口立刻变 —— 用户不该为了看一眼效果去点保存。
/// 点「取消」会退回进来时的样子;点「保存」把这套偏好写盘。
///
/// 模型那一页是反过来的:密钥和接口地址在保存之前不生效,
/// 免得填到一半就去试助手,拿半截配置去请求接口。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly Settings _settings;
    private readonly AppPreferences _prefs;

    /// <summary>进来时的偏好快照。取消就退回到这份。</summary>
    private readonly AppPreferences _snapshot;

    /// <summary>外观改动要通知谁去重画终端。</summary>
    public Action? AppearanceChanged;

    /// <summary>快捷键改动要通知谁重新绑定。</summary>
    public Action? ShortcutsChanged;

    /// <summary>设置页里可改的动作。键是动作 id。</summary>
    public Dictionary<string, string> TerminalShortcuts { get; } = new();

    private bool _loading = true;
    private bool _syncingColors;
    private string _recordingActionId = "";

    /// <summary>终端配色卡片。改主题时要重刷「跟随主题」那一项的色样。</summary>
    private List<SchemeItem> _schemeItems = new();

    /// <summary>标题栏上的三个页签。建在代码里(见 <see cref="BuildTabStrip"/>)。</summary>
    private Button _tabAppearanceButton = null!;
    private Button _tabShortcutsButton = null!;
    private Button _tabModelButton = null!;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    public SettingsWindow(Settings settings) : this(settings, AppPreferences.Instance)
    {
    }

    public SettingsWindow(Settings settings, AppPreferences prefs) : this(settings, prefs, 0)
    {
    }

    /// <param name="startTab">起始页:0 外观 / 1 快捷键 / 2 模型。助手面板的「模型」入口传 2 直落模型页。</param>
    public SettingsWindow(Settings settings, AppPreferences prefs, int startTab)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己的那层顶上。
        ChromeHost.Apply(this);

        _settings = settings;
        _prefs = prefs;
        _snapshot = Clone(prefs);

        // 窗口自己的资源也得挂上主题 —— 它是独立窗口,不在主窗口的资源树里。
        ThemeController.Attach(this);

        LoadModelPage();

        BuildThemeList();
        BuildSchemeList();
        BuildFontList();
        BuildShortcutList();
        BuildTabStrip();
        ShowTab(startTab);

        _loading = false;
        SyncAppearanceControls();

        Loaded += (_, _) =>
        {
            // 焦点跟着起始页走:模型页落密钥框(掩码态),别的页别把看不见的控件拽出焦点。
            if (startTab == 2)
                ApiKeySecret.Focus();
        };
    }
    
    // ---- 密钥掩码输入 ----
    
    /// <summary>掩码态与明文态互写时的重入闸:两边事件会互相触发,不闸就是死循环。</summary>
    private bool _syncingKey;
    
    /// <summary>密钥值永远读明文态那份(两个控件双向同步,值一致)。</summary>
    private string KeyValue(string prefix) => ((TextBox)FindName(prefix + "KeyPlain")).Text;
    
    private void SetKeyValue(string prefix, string value)
    {
        _syncingKey = true;
        ((PasswordBox)FindName(prefix + "KeySecret")).Password = value;
        ((TextBox)FindName(prefix + "KeyPlain")).Text = value;
        _syncingKey = false;
    }
    
    private void OnKeySecretChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingKey)
            return;
        var secret = (PasswordBox)sender;
        _syncingKey = true;
        ((TextBox)FindName((string)secret.Tag + "KeyPlain")).Text = secret.Password;
        _syncingKey = false;
    }
    
    private void OnKeyPlainChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingKey)
            return;
        var plain = (TextBox)sender;
        _syncingKey = true;
        ((PasswordBox)FindName((string)plain.Tag + "KeySecret")).Password = plain.Text;
        _syncingKey = false;
    }
    
    /// <summary>「显示/隐藏」切换:明文态只是临时看一眼,切回掩码值不丢。</summary>
    private void OnToggleKeyReveal(object sender, RoutedEventArgs e)
    {
        var reveal = (Button)sender;
        var prefix = (string)reveal.Tag;
        var secret = (PasswordBox)FindName(prefix + "KeySecret");
        var plain = (TextBox)FindName(prefix + "KeyPlain");
    
        var show = plain.Visibility != Visibility.Visible;
        plain.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        secret.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        reveal.Content = show ? "隐藏" : "显示";
        if (show)
            plain.Focus();
    }

    // ---- 模型页 ----

    /// <summary>模型页的编辑缓冲:按厂商各一份,切厂商时先把控件写回缓冲再读新厂商,密钥绝不串。</summary>
    private readonly Dictionary<string, ProviderSettings> _edit = new();

    /// <summary>缓冲里当前正在编辑的厂商 id。</summary>
    private string _editingProviderId = ProviderCatalog.CustomId;

    /// <summary>缓冲里的全局默认代理;和其他模型配置一样,点「保存」才落到 _settings。</summary>
    private string _editingGlobalProxyId = "";

    /// <summary>把已存配置刷到模型页控件上。只在进窗口时调一次。</summary>
    private void LoadModelPage()
    {
        _edit.Clear();
        foreach (var kv in _settings.Providers)
            _edit[kv.Key] = kv.Value.Clone();

        var views = Settings.BuildViews(_edit);
        ProviderBox.ItemsSource = views;
        ProviderBox.SelectedItem = views.FirstOrDefault(v => v.Id == _settings.ActiveProviderId)
            ?? views.FirstOrDefault(v => v.Custom) ?? views[0];
        _editingProviderId = SelectedView.Id;
        LoadProviderFields();

        StepsBox.Text = _settings.MaxSteps.ToString();

        _editingGlobalProxyId = _settings.ProxyId;
        var globalChoices = ProxyChoices(includeFollowGlobal: false, currentId: _settings.ProxyId);
        GlobalProxyBox.ItemsSource = globalChoices;
        GlobalProxyBox.SelectedItem = globalChoices.FirstOrDefault(c => c.Id == _settings.ProxyId) ?? globalChoices[0];

        SelectByTag(ApprovalBox, ApprovalPolicy.ModeId(ApprovalPolicy.ParseMode(_settings.ApprovalMode)));

        VisionBaseUrlBox.Text = _settings.VisionBaseUrl;
        VisionModelBox.Text = _settings.VisionModel;
        SelectByTag(VisionFormatBox, ChatFormats.Id(ChatFormats.Parse(_settings.VisionFormat)));
        SetKeyValue("Vision", _settings.VisionApiKey);

        EmbeddingBaseUrlBox.Text = _settings.EmbeddingBaseUrl;
        EmbeddingModelBox.Text = _settings.EmbeddingModel;
        SetKeyValue("Embed", _settings.EmbeddingApiKey);
    }

    private ProviderView SelectedView =>
        ProviderBox.SelectedItem as ProviderView ?? Settings.BuildViews(_edit)[0];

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

        ProviderNote.Text = view.Note;
        EnableCheck.IsChecked = entry.Enabled;
        RemoveCustomButton.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        NamePanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        NameBox.Text = custom ? entry.Name : "";
        FormatPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        BaseUrlBox.IsReadOnly = !custom;
        BaseUrlBox.Text = custom ? entry.BaseUrl : view.BaseUrl;
        SetKeyValue("Api", entry.ApiKey);

        // 模型候选:优先吃接口拉到的清单,没拉过回落预制清单;已存的一定保留在列。
        var models = ModelOptions(view, entry);
        ModelCombo.ItemsSource = models;
        ModelCombo.SelectedItem = models.FirstOrDefault(m => m.Name == entry.Model) ?? models.FirstOrDefault();
        SelectByTag(FormatBox, custom ? entry.Format : ChatFormats.Id(view.Format));

        ThinkingCheck.IsChecked = entry.ThinkingEnabled;
        SelectByTag(ThinkingLevelBox, ThinkingWire.NormalizeLevel(entry.ThinkingLevel));
        UpdateThinkingState();

        LoadProviderProxy(entry);

        UpdateFetchState();
        if (entry.Enabled && !string.IsNullOrWhiteSpace(entry.ApiKey))
            BeginFetchModels(force: false);
    }

    /// <summary>模型候选项:接口拉到的清单优先,预制清单是没网时的回落;已存模型不丢;每项带上真实视觉能力。</summary>
    private static List<ModelOption> ModelOptions(ProviderView view, ProviderSettings entry)
    {
        var names = ModelCatalog.Cached(view.Id)?.ToList() ?? view.Models.ToList();
        if (!string.IsNullOrEmpty(entry.Model) && !names.Contains(entry.Model))
            names.Insert(0, entry.Model);
        return names.Select(name => new ModelOption(name, ModelCapabilities.SupportsVision(view.Id, name))).ToList();
    }

    /// <summary>把控件上的值写回缓冲里当前厂商那份。</summary>
    private void FlushProviderFields()
    {
        var preset = ProviderCatalog.ById(_editingProviderId);
        var custom = ProviderCatalog.IsCustomId(_editingProviderId);
        var entry = EditEntry(_editingProviderId);

        entry.Enabled = EnableCheck.IsChecked == true;
        entry.ApiKey = KeyValue("Api").Trim();
        entry.Name = custom ? NameBox.Text.Trim() : "";
        entry.BaseUrl = custom ? BaseUrlBox.Text.Trim() : preset.BaseUrl;
        entry.Model = CurrentModel();
        entry.Format = custom ? CurrentFormat() : ChatFormats.Id(preset.Format);
        entry.ThinkingEnabled = ThinkingCheck.IsEnabled && ThinkingCheck.IsChecked == true;
        entry.ThinkingLevel = ThinkingWire.NormalizeLevel(TagOf(ThinkingLevelBox));
        entry.ProxyId = SelectedId(ProviderProxyBox);
    }

    // ---- 出网代理 ----

    /// <summary>下拉项:Id 是存进配置的值,Label 是给人看的。</summary>
    private sealed record ProxyChoice(string Id, string Label)
    {
        public override string ToString() => Label;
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
            new("", includeFollowGlobal ? "跟随全局设置" : "直连(不用代理)"),
        };

        if (includeFollowGlobal)
            choices.Add(new(Settings.DirectProxyId, "不用代理(强制直连)"));

        foreach (var proxy in ProxyStore.Instance.Proxies
                     .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            choices.Add(new(proxy.Id, proxy.MenuLabel));

        if (currentId.Length > 0 && currentId != Settings.DirectProxyId
            && choices.All(c => c.Id != currentId))
            choices.Add(new(currentId, "(这条代理设置已被删除)"));

        return choices;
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

    private void OnProviderProxyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        EditEntry(_editingProviderId).ProxyId = SelectedId(ProviderProxyBox);
    }

    private void OnGlobalProxyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        _editingGlobalProxyId = SelectedId(GlobalProxyBox);
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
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
    private void OnAddCustom(object sender, RoutedEventArgs e)
    {
        FlushProviderFields();

        var id = Settings.NextCustomId(_edit.Keys);
        _edit[id] = new ProviderSettings { Enabled = true };

        var views = Settings.BuildViews(_edit);
        ProviderBox.ItemsSource = views;
        ProviderBox.SelectedItem = views.First(v => v.Id == id);
        _editingProviderId = id;
        LoadProviderFields();
    }

    /// <summary>
    /// 删除当前自定义厂商:密钥跟着没,删前问一句。
    /// 活动厂商是它时先落回第一个预制,保存时再按选中的厂商修正。
    /// </summary>
    private void OnRemoveCustom(object sender, RoutedEventArgs e)
    {
        var view = SelectedView;
        if (!view.Custom)
            return;

        if (MessageBox.Show(this, $"删除自定义厂商「{view.Name}」?它的密钥与模型配置会一起移除。",
                "删除厂商", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        _edit.Remove(view.Id);
        if (_settings.ActiveProviderId == view.Id)
            _settings.ActiveProviderId = ProviderCatalog.All[0].Id;

        var views = Settings.BuildViews(_edit);
        ProviderBox.ItemsSource = views;
        ProviderBox.SelectedItem = views.FirstOrDefault(v => v.Custom) ?? views[0];
        _editingProviderId = SelectedView.Id;
        LoadProviderFields();
    }

    private void OnEnableToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        EditEntry(_editingProviderId).Enabled = EnableCheck.IsChecked == true;

        // 刚启用就顺手拉一次模型清单:启用就是为了选模型,别让用户再点一次。
        if (EnableCheck.IsChecked == true)
            BeginFetchModels(force: false);
    }

    private void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;
        UpdateThinkingState();
    }

    private void OnModelChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;
        UpdateThinkingState();
    }

    private void OnModelTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading)
            return;
        UpdateThinkingState();
    }

    private void OnThinkingToggled(object sender, RoutedEventArgs e)
    {
        if (_loading)
            return;
        UpdateThinkingState();
    }

    private string CurrentFormat() => TagOf(FormatBox) is ChatFormats.AnthropicId
        ? ChatFormats.AnthropicId
        : ChatFormats.OpenAiId;

    private string CurrentModel() =>
        ModelCombo.SelectedItem is ModelOption option ? option.Name : ModelCombo.Text.Trim();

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
        var baseUrl = view.Custom ? BaseUrlBox.Text.Trim() : view.BaseUrl;
        var apiKey = KeyValue("Api").Trim();
        var format = ChatFormats.Parse(CurrentFormat());
        var target = view.Id;

        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
        {
            FetchStateText.Text = "先填接口地址与 API Key,再拉模型清单。";
            return;
        }

        FetchModelsButton.IsEnabled = false;
        FetchStateText.Text = "正在拉模型清单…";

        // 代理 id 在 UI 线程上先算好:后台任务里不应该再去读正在被编辑的字典。
        var proxyId = ResolveEditingProxy(target);

        _ = Task.Run(async () =>
        {
            // 拉清单跟对话请求走同一条连路:海外中转站不走代理的话,这里也拉不到。
            var result = await ModelCatalog.RefreshAsync(target, baseUrl, apiKey, format, force,
                proxyId: proxyId);
            if (Dispatcher.HasShutdownStarted)
                return;

            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                FetchModelsButton.IsEnabled = true;
                if (_editingProviderId != target)
                    return;

                FetchStateText.Text = result.Ok
                    ? $"已从接口拉到 {result.Models.Count} 个模型。"
                    : result.Error;
                if (result.Ok)
                    RepopulateModels();
            }));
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
            models.Insert(0, new ModelOption(current, ModelCapabilities.SupportsVision(view.Id, current)));

        ModelCombo.ItemsSource = models;
        ModelCombo.SelectedItem = models.FirstOrDefault(m => m.Name == current) ?? models.FirstOrDefault();
        UpdateFetchState();
    }

    private void OnFetchModels(object sender, RoutedEventArgs e) => BeginFetchModels(force: true);

    /// <summary>状态行:有缓存报数量,没缓存说清单从哪来。</summary>
    private void UpdateFetchState()
    {
        var cached = ModelCatalog.Cached(_editingProviderId);
        FetchStateText.Text = cached is null
            ? "模型清单从厂商接口 GET /models 实时拉取;预制清单只是没网时的回落。"
            : $"接口清单 {cached.Count} 个模型;下拉里也能直接选。";
    }

    private void UpdateThinkingState()
    {
        var supported = SupportsThinking();
        ThinkingCheck.IsEnabled = supported;
        ThinkingLevelBox.IsEnabled = supported && ThinkingCheck.IsChecked == true;
    }

    private void OnApprovalModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;
    }

    private void OnToggleVision(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var open = VisionPanel.Visibility != Visibility.Visible;
        VisionPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        VisionHeader.Text = open ? "视觉模型 ▴" : "视觉模型 ▾";
    }

    private void OnToggleEmbed(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        var open = EmbedPanel.Visibility != Visibility.Visible;
        EmbedPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        EmbedHeader.Text = open ? "知识库 Embedding ▴" : "知识库 Embedding ▾";
    }

    private static void SelectByTag(ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (item.Tag as string == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    private static string TagOf(ComboBox combo) =>
        (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

    // ---- 外观页 ----

    private void BuildThemeList()
    {
        var items = ThemePalette.All.Select(p => new ThemeItem(p)).ToList();
        ThemeList.ItemsSource = items;

        // 卡片是 Border 不是 Button,没有 Click 事件 —— 用鼠标按下事件,
        // 再往上找 DataContext 找到对应的那一项。
        ThemeList.PreviewMouseLeftButtonDown += OnThemeClicked;
    }

    private void OnThemeClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_loading)
            return;

        // 点在卡片里任意位置都要能选中 —— 找到那一行对应的 ThemeItem。
        var item = FindAncestorData<ThemeItem>(e.OriginalSource as DependencyObject);
        if (item is null)
            return;

        ApplyTheme(item.Palette);
    }

    // ---- 终端配色 ----

    /// <summary>建配色列表。色样是快照,主题改了会重刷「跟随主题」那一项。</summary>
    private void BuildSchemeList()
    {
        _schemeItems = TerminalColorScheme.All.Select(s => new SchemeItem(s)).ToList();
        // 预设在前当快捷设置,最后一张是用户自定义前景/背景色。
        _schemeItems.Add(new SchemeItem(_prefs));
        SchemeList.ItemsSource = _schemeItems;
        SchemeList.PreviewMouseLeftButtonDown += OnSchemeClicked;
    }

    private void OnSchemeClicked(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_loading)
            return;

        var item = FindAncestorData<SchemeItem>(e.OriginalSource as DependencyObject);
        if (item is null)
            return;

        // 偏好改了就通知主窗口重画终端 —— 已开的会话不重建,颜色当场变。
        _prefs.TerminalScheme = item.IsCustom ? TerminalColorScheme.CustomId : item.Scheme!.Id;
        RefreshSchemeItems();
        SyncColorControls();
        UpdateFontPreview();
        AppearanceChanged?.Invoke();
    }

    private void RefreshSchemeItems()
    {
        foreach (var item in _schemeItems)
            item.Refresh();
    }

    private void BuildFontList()
    {
        FontFamilyBox.ItemsSource = TerminalAppearance.FontFamilies.Select(f => new FontItem(f)).ToList();
    }

    /// <summary>把偏好里的值刷到控件上(进窗口时、以及恢复默认后)。</summary>
    private void SyncAppearanceControls()
    {
        var theme = ThemePalette.ById(_prefs.Theme);
        foreach (var item in ThemeList.Items.OfType<ThemeItem>())
            item.Selected = item.Palette.Id == theme.Id;

        var font = TerminalAppearance.FontFamilies
            .FirstOrDefault(f => f == _prefs.TerminalFontFamily, TerminalAppearance.FontFamilies[0]);
        FontFamilyBox.SelectedItem = FontFamilyBox.Items
            .OfType<FontItem>()
            .FirstOrDefault(f => f.Family == font);

        FontSizeSlider.Value = Math.Clamp(_prefs.TerminalFontSize, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
        FontSizeValue.Text = $"{FontSizeSlider.Value:0}";
        UiFontSizeSlider.Value = Math.Clamp(_prefs.UiFontSize, UiFontSizeSlider.Minimum, UiFontSizeSlider.Maximum);
        UiFontSizeValue.Text = $"{UiFontSizeSlider.Value:0.#}";
        SyncColorControls();
        UpdateFontPreview();
    }

    private void ApplyTheme(ThemePalette palette)
    {
        _prefs.Theme = palette.Id;

        // 主题字典挂在窗口级(不是应用级),换的时候每个窗口都要换一遍。
        ThemeController.Apply(palette);

        // 终端的 ANSI 调色板也跟着换 —— 否则浅色主题下 ANSI 白字还是白的,看不见。
        foreach (var item in ThemeList.Items.OfType<ThemeItem>())
            item.Selected = item.Palette.Id == palette.Id;

        // 「跟随主题」那项的色样是照当前主题算的,得重算一遍。
        RefreshSchemeItems();

        AppearanceChanged?.Invoke();
        UpdateFontPreview();
    }

    private void OnFontFamilyChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
            return;

        if (FontFamilyBox.SelectedItem is FontItem item)
        {
            _prefs.TerminalFontFamily = item.Family;
            AppearanceChanged?.Invoke();
            UpdateFontPreview();
        }
    }

    private void OnFontSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading)
            return;

        FontSizeValue.Text = $"{e.NewValue:0}";
        _prefs.TerminalFontSize = e.NewValue;
        AppearanceChanged?.Invoke();
        UpdateFontPreview();
    }

    private void OnUiFontSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading)
            return;

        UiFontSizeValue.Text = $"{e.NewValue:0.#}";
        _prefs.UiFontSize = e.NewValue;
        WpfFontScale.Apply(e.NewValue);
    }

    /// <summary>在色值框里改了合法颜色就切到自定义方案;正在编辑的框不回写,免得光标跳。</summary>
    private void OnTerminalColorChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _syncingColors)
            return;

        var box = (TextBox)sender;
        if (!TerminalColorScheme.TryParseHex(box.Text, out var rgb))
            return;

        var isForeground = string.Equals(box.Tag as string, "fg", StringComparison.Ordinal);
        var (currentFg, currentBg) = EffectiveSchemeColors();

        // 从预设/跟随主题切到自定义时,没改的那一端沿用当前方案的有效色。
        if (!TerminalColorScheme.IsCustom(_prefs.TerminalScheme))
        {
            _prefs.TerminalForeground = TerminalColorScheme.ToHex(currentFg);
            _prefs.TerminalBackground = TerminalColorScheme.ToHex(currentBg);
        }

        var hex = TerminalColorScheme.ToHex(rgb);
        if (isForeground)
            _prefs.TerminalForeground = hex;
        else
            _prefs.TerminalBackground = hex;
        _prefs.TerminalScheme = TerminalColorScheme.CustomId;

        _syncingColors = true;
        try
        {
            var otherBox = isForeground ? TermBgBox : TermFgBox;
            otherBox.Text = TerminalColorScheme.ToHex(isForeground ? currentBg : currentFg);
        }
        finally
        {
            _syncingColors = false;
        }

        UpdateColorSwatches();
        RefreshSchemeItems();
        UpdateFontPreview();
        AppearanceChanged?.Invoke();
    }

    /// <summary>把当前方案的有效前景/背景色刷到两个色块和色值框上。</summary>
    private void SyncColorControls()
    {
        _syncingColors = true;
        try
        {
            var (fg, bg) = EffectiveSchemeColors();
            TermFgBox.Text = TerminalColorScheme.ToHex(fg);
            TermBgBox.Text = TerminalColorScheme.ToHex(bg);
            UpdateColorSwatches();
        }
        finally
        {
            _syncingColors = false;
        }
    }

    private void UpdateColorSwatches()
    {
        var (fg, bg) = EffectiveSchemeColors();
        TermFgSwatch.Background = FrozenBrush(fg);
        TermBgSwatch.Background = FrozenBrush(bg);
    }

    /// <summary>当前生效的终端前景/背景色:自定义取偏好,预设取方案,跟随主题取主题的终端色。</summary>
    private (uint Fg, uint Bg) EffectiveSchemeColors() => EffectiveSchemeColors(_prefs);

    private static (uint Fg, uint Bg) EffectiveSchemeColors(AppPreferences prefs)
    {
        if (TerminalColorScheme.IsCustom(prefs.TerminalScheme))
        {
            var fg = TerminalColorScheme.TryParseHex(prefs.TerminalForeground, out var f) ? f : 0xD3D3D3;
            var bg = TerminalColorScheme.TryParseHex(prefs.TerminalBackground, out var b) ? b : 0x000000;
            return (fg, bg);
        }

        var scheme = TerminalColorScheme.ById(prefs.TerminalScheme);
        if (!scheme.FollowsTheme)
            return (scheme.Foreground, scheme.Background);

        var theme = ThemeController.Current;
        var text = theme.ColorOf("TextBrush") ?? Colors.White;
        var termBg = theme.ColorOf("TermBgBrush") ?? Colors.Black;
        return (RgbOf(text), RgbOf(termBg));
    }

    private static uint RgbOf(Color color) => ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

    private static bool IsLightColor(uint rgb)
    {
        var r = (rgb >> 16) & 0xFF;
        var g = (rgb >> 8) & 0xFF;
        var b = rgb & 0xFF;
        return 0.299 * r + 0.587 * g + 0.114 * b > 140;
    }

    private static Brush FrozenBrush(uint rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    /// <summary>预览框按当前字体/字号/配色显示,改一个字母就能看出效果。</summary>
    private void UpdateFontPreview()
    {
        var family = FontFamilyBox.SelectedItem is FontItem item
            ? item.Family
            : TerminalAppearance.FontFamilies[0];
        var (fg, bg) = EffectiveSchemeColors();

        FontPreview.FontFamily = new FontFamily(family);
        FontPreview.FontSize = Math.Clamp(FontSizeSlider.Value, 9, 28);
        FontPreview.Foreground = FrozenBrush(fg);
        FontPreviewBox.Background = FrozenBrush(bg);
    }

    // ---- 快捷键页 ----

    private void BuildShortcutList()
    {
        // 动作清单来自全局登记处。设置页只负责编辑,不认识具体做什么。
        var items = WpfShortcutCatalog.All.Select(a => new ShortcutItem(a)).ToList();
        ShortcutList.ItemsSource = items;

        foreach (var item in items)
        {
            item.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(ShortcutItem.Gesture))
                    return;

                // 录制中的占位文字不是真键位,别写进偏好 ——
                // 否则用户点开又按 Esc 取消,那个动作的键位就变成「按下组合键…」了。
                if (item.Recording)
                    return;

                _prefs.Shortcuts[item.Action.Id] = item.Gesture;
                ShortcutsChanged?.Invoke();
            };
        }

        // 点那一格就开始录制:按下想要的组合键,松开就定下来。
        //
        // 【★ 为什么监听 PreviewMouseLeftButtonDown 而不是 ButtonBase.Click】
        // 模板里键位胶囊是 <c>Border</c>(不是 Button),Border **永远不会**触发
        // ButtonBase.Click 事件 —— 挂 Click 的话点多少次都没反应。
        // 鼠标按下用的是隧道(preview)事件,从 Border 一路冒到 ItemsControl,
        // 和上面主题卡片那套是一个路子。
        ShortcutList.PreviewMouseLeftButtonDown += OnGestureClicked;
    }

    private void OnGestureClicked(object sender, RoutedEventArgs e)
    {
        // 找到被点的那一格(点在 Border 上,祖先里能找到 GestureBox)。
        var item = FindAncestorData<ShortcutItem>(e.OriginalSource as DependencyObject);
        if (item is null)
            return;

        _recordingActionId = item.Action.Id;
        item.Recording = true;
        item.Gesture = "按下组合键…";

        // 录制期间要能收到按键,所以窗口要能捕获焦点。
        Focus();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (_recordingActionId.Length == 0)
            return;


        // Esc 是「不绑定」,而不是「绑定 Esc」—— 取消录制不该顺手把 Esc 占了。
        if (e.Key == Key.Escape)
        {
            _recordingActionId = "";
            RefreshShortcutItems();
            e.Handled = true;
            return;
        }

        // 单独的修饰键不算组合键(用户只是按着 Ctrl 想按字母)。
        if (e.Key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            e.Handled = true;
            return;
        }

        var gesture = GestureMatcher.Describe(e.Key, Keyboard.Modifiers);
        var item = ShortcutList.Items.OfType<ShortcutItem>()
            .FirstOrDefault(i => i.Action.Id == _recordingActionId);

        _recordingActionId = "";
        if (item is not null)
        {
            item.Recording = false;
            item.Gesture = gesture;
        }

        e.Handled = true;
    }

    private void RefreshShortcutItems()
    {
        foreach (var item in ShortcutList.Items.OfType<ShortcutItem>())
        {
            item.Recording = false;
            item.Gesture = _prefs.GetShortcut(item.Action.Id, item.Action.DefaultGesture);
        }
    }

    private static T? FindAncestorData<T>(DependencyObject? source) where T : class
    {
        while (source is not null)
        {
            if (source is FrameworkElement element && element.DataContext is T typed)
                return typed;

            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }

        return null;
    }

    // ---- 页面切换 ----

    private void OnTabAppearance(object sender, RoutedEventArgs e) => ShowTab(0);

    private void OnTabShortcuts(object sender, RoutedEventArgs e) => ShowTab(1);

    private void OnTabModel(object sender, RoutedEventArgs e) => ShowTab(2);

    /// <summary>
    /// 在标题栏里搭三个页签。
    ///
    /// 为什么在代码里建而不是写在 XAML:页签要挂在 <c>ChromeBar.Extra</c> 里,
    /// 而 UserControl 内容属性里的 <c>x:Name</c> 进不了外层窗口的名字作用域 ——
    /// 写在 XAML 里编译期直接报 MC3093(名字冲突),而且切页时也没法拿到按钮改 Tag。
    /// </summary>
    private void BuildTabStrip()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };

        _tabAppearanceButton = BuildTabButton("外观", OnTabAppearance);
        _tabShortcutsButton = BuildTabButton("快捷键", OnTabShortcuts);
        _tabModelButton = BuildTabButton("模型", OnTabModel);

        panel.Children.Add(_tabAppearanceButton);
        panel.Children.Add(_tabShortcutsButton);
        panel.Children.Add(_tabModelButton);

        Chrome.Extra = panel;
    }

    private Button BuildTabButton(string text, RoutedEventHandler onClick)
    {
        var button = new Button
        {
            Style = (Style)FindResource("ViewTab"),
            Content = new TextBlock { Text = text },
        };
        button.Click += onClick;
        return button;
    }

    private void ShowTab(int index)
    {
        var appearance = AppearanceScroll;
        var shortcuts = ShortcutPanelHost;
        var model = ModelScroll;

        appearance.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        shortcuts.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        model.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;

        _tabAppearanceButton.Tag = index == 0 ? "active" : null;
        _tabShortcutsButton.Tag = index == 1 ? "active" : null;
        _tabModelButton.Tag = index == 2 ? "active" : null;
    }

    // ---- 底部按钮 ----

    private void OnResetDefaults(object sender, RoutedEventArgs e)
    {
        _prefs.TerminalFontFamily = "";
        _prefs.TerminalFontSize = 13;
        _prefs.UiFontSize = WpfFontScale.DefaultFontSize;
        _prefs.TerminalScheme = TerminalColorScheme.FollowThemeId;
        _prefs.TerminalForeground = "#D3D3D3";
        _prefs.TerminalBackground = "#000000";
        _prefs.Theme = "dark";
        _prefs.Shortcuts.Clear();

        WpfFontScale.Apply(_prefs.UiFontSize);
        ApplyTheme(ThemePalette.ById("dark"));
        SyncAppearanceControls();
        RefreshShortcutItems();

        AppearanceChanged?.Invoke();
        ShortcutsChanged?.Invoke();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        FlushProviderFields();
        _settings.Providers = _edit.ToDictionary(kv => kv.Key, kv => kv.Value.Clone());

        // 保存即生效:选中的厂商启用了就把对话切过去(用户在这页选了谁就用谁),
        // 选中的没启用则不动,免得把正在用的对话切停。
        var view = SelectedView;
        if (_settings.ProviderOf(view.Id).Enabled)
            _settings.ActiveProviderId = view.Id;

        _settings.ApprovalMode = ApprovalPolicy.ModeId(ApprovalPolicy.ParseMode(TagOf(ApprovalBox)));
        if (int.TryParse(StepsBox.Text.Trim(), out var steps))
            _settings.MaxSteps = Math.Clamp(steps, 1, 64);

        _settings.ProxyId = _editingGlobalProxyId;

        _settings.VisionBaseUrl = VisionBaseUrlBox.Text.Trim();
        _settings.VisionModel = VisionModelBox.Text.Trim();
        _settings.VisionFormat = TagOf(VisionFormatBox) is ChatFormats.AnthropicId
            ? ChatFormats.AnthropicId
            : ChatFormats.OpenAiId;
        _settings.VisionApiKey = KeyValue("Vision").Trim();

        _settings.EmbeddingBaseUrl = EmbeddingBaseUrlBox.Text.Trim();
        _settings.EmbeddingModel = EmbeddingModelBox.Text.Trim();
        _settings.EmbeddingApiKey = KeyValue("Embed").Trim();

        _settings.Save();
        _prefs.Save();

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        // 外观是即时生效的,取消得把界面退回去,不然关了窗口还留着改动。
        RestoreSnapshot();

        DialogResult = false;
    }

    /// <summary>把偏好退回到进窗口时的样子,并让界面跟着回去。</summary>
    private void RestoreSnapshot()
    {
        _prefs.TerminalFontFamily = _snapshot.TerminalFontFamily;
        _prefs.TerminalFontSize = _snapshot.TerminalFontSize;
        _prefs.UiFontSize = _snapshot.UiFontSize;
        _prefs.TerminalScheme = _snapshot.TerminalScheme;
        _prefs.TerminalForeground = _snapshot.TerminalForeground;
        _prefs.TerminalBackground = _snapshot.TerminalBackground;
        _prefs.Theme = _snapshot.Theme;

        _prefs.Shortcuts.Clear();
        foreach (var (key, value) in _snapshot.Shortcuts)
            _prefs.Shortcuts[key] = value;

        ApplyTheme(ThemePalette.ById(_snapshot.Theme));
        WpfFontScale.Apply(_prefs.UiFontSize);
        SyncAppearanceControls();
        RefreshShortcutItems();

        AppearanceChanged?.Invoke();
        ShortcutsChanged?.Invoke();
    }

    private static AppPreferences Clone(AppPreferences source) => new()
    {
        TerminalFontFamily = source.TerminalFontFamily,
        TerminalFontSize = source.TerminalFontSize,
        UiFontSize = source.UiFontSize,
        TerminalScheme = source.TerminalScheme,
        TerminalForeground = source.TerminalForeground,
        TerminalBackground = source.TerminalBackground,
        Theme = source.Theme,
        Shortcuts = new Dictionary<string, string>(source.Shortcuts),
    };

    // ---- 列表项 ----

    /// <summary>主题列表里的一项。</summary>
    private sealed class ThemeItem
    {
        public ThemePalette Palette { get; }
        public string Name => Palette.Name;
        public string Description { get; }
        public ThemePreview Preview { get; }
        public bool Selected { get; set; }

        public ThemeItem(ThemePalette palette)
        {
            Palette = palette;
            Description = palette.Id switch
            {
                "dark" => "默认配色。深色底,长时间盯着不累。",
                "light" => "浅色底。亮环境或白天用更舒服。",
                _ => "纯黑底 + 高饱和前景色。对比最强。",
            };

            Preview = new ThemePreview
            {
                Bg = BrushOf(palette, "BgBrush"),
                Accent = BrushOf(palette, "AccentBrush"),
                Text = BrushOf(palette, "TextBrush"),
            };
        }

        private static Brush BrushOf(ThemePalette palette, string key)
        {
            var color = palette.ColorOf(key) ?? Colors.Black;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>主题预览用的三块颜色。</summary>
    private sealed class ThemePreview
    {
        public Brush Bg { get; init; } = Brushes.Black;
        public Brush Accent { get; init; } = Brushes.Blue;
        public Brush Text { get; init; } = Brushes.White;
    }

    /// <summary>
    /// 终端配色卡片。
    ///
    /// 色样是算好的画刷快照(不是绑到主题资源上的),因为卡片要展示的是
    /// 「这套配色长什么样」,与当前窗口主题无关 —— 只有「跟随主题」那项会重算。
    /// </summary>
    private sealed class SchemeItem : System.ComponentModel.INotifyPropertyChanged
    {
        public TerminalColorScheme? Scheme { get; }
        public bool IsCustom { get; }
        private readonly AppPreferences? _prefs;
        public string Name => IsCustom ? "自定义" : Scheme!.Name;

        private Brush _bg = Brushes.Black;
        private List<Brush> _swatches = new();

        public Brush Bg
        {
            get => _bg;
            private set
            {
                _bg = value;
                PropertyChanged?.Invoke(this, new(nameof(Bg)));
            }
        }

        public List<Brush> Swatches
        {
            get => _swatches;
            private set
            {
                _swatches = value;
                PropertyChanged?.Invoke(this, new(nameof(Swatches)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public SchemeItem(TerminalColorScheme scheme)
        {
            Scheme = scheme;
            Refresh();
        }

        /// <summary>自定义配色卡片:色样取偏好里的前景/背景色,改色时重算。</summary>
        public SchemeItem(AppPreferences prefs)
        {
            _prefs = prefs;
            IsCustom = true;
        }

        /// <summary>重算色样。固定方案只算一次,「跟随主题」要跟着主题变。</summary>
        public void Refresh()
        {
            if (IsCustom)
            {
                var (_, bg) = EffectiveSchemeColors(_prefs!);
                Bg = Frozen(bg);
                var palette = IsLightColor(bg)
                    ? TerminalControl.BuildLightAnsiPalette()
                    : TerminalControl.BuildDefaultAnsiPalette();
                Swatches = palette.Select(Frozen).ToList();
                return;
            }

            var scheme = Scheme!;
            if (scheme.FollowsTheme)
            {
                var theme = ThemeController.Current;
                Bg = Frozen(theme.ColorOf("TermBgBrush") ?? Colors.Black);
                Swatches = TerminalAppearance.AnsiPaletteFor(theme).Select(Frozen).ToList();
                return;
            }

            Bg = Frozen(scheme.Background);
            Swatches = scheme.Ansi.ToArray().Select(Frozen).ToList();
        }

        private static Brush Frozen(uint rgb) =>
            Frozen(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }
    }

    /// <summary>字体下拉里的一项。</summary>
    private sealed class FontItem
    {
        public string Family { get; }

        public FontItem(string family) => Family = family;

        public override string ToString()
        {
            // 下拉里显示字体自己的名字,后面跟上等宽标记。
            var name = Family.Split(',')[0].Trim();
            return $"{name}  (等宽)";
        }
    }

    /// <summary>快捷键列表里的一项。</summary>
    private sealed class ShortcutItem : System.ComponentModel.INotifyPropertyChanged
    {
        private string _gesture;
        private bool _recording;

        public ShortcutAction Action { get; }

        public string Name => Action.Name;
        public string Category => Action.Category;

        public string Gesture
        {
            get => _gesture;
            set
            {
                if (_gesture == value)
                    return;
                _gesture = value;
                PropertyChanged?.Invoke(this, new(nameof(Gesture)));
            }
        }

        public bool Recording
        {
            get => _recording;
            set
            {
                if (_recording == value)
                    return;
                _recording = value;
                PropertyChanged?.Invoke(this, new(nameof(Recording)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public ShortcutItem(ShortcutAction action)
        {
            Action = action;
            _gesture = AppPreferences.Instance.GetShortcut(action.Id, action.DefaultGesture);
        }
    }
}
