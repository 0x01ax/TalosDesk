using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Agent;
using TalosDesk.Hosts;
using TalosDesk.Theming;
using TalosDesk.Terminal;

namespace TalosDesk;

/// <summary>
/// 设置窗口:外观 / 快捷键 / 模型三页。
///
/// 【★ 外观与快捷键是「即时生效」的】改主题、字号、键位,点下去主窗口立刻变。
/// 点「取消」会退回进来时的样子;点「保存」把这套偏好写盘。
/// 模型页是另一份账:改动先落在编辑缓冲里,点「保存」才写回配置并落盘。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly AppPreferences _prefs;

    /// <summary>模型配置。与助手面板共用同一份 —— 两处各读一份就成了两份账。</summary>
    private readonly Settings _settings;

    /// <summary>进来时的偏好快照。取消就退回到这份。</summary>
    private readonly AppPreferences _snapshot;

    /// <summary>外观改动要通知谁去重画终端。</summary>
    public Action? AppearanceChanged;

    /// <summary>快捷键改动要通知谁重新绑定。</summary>
    public Action? ShortcutsChanged;

    private bool _loading = true;

    /// <summary>把偏好里的值刷到控件上时的重入闸:别把程序写值当成用户操作。</summary>
    private bool _syncing;

    private string _recordingActionId = "";

    private List<FontItem> _fontItems = new();
    private readonly List<ShortcutItem> _shortcutItems = new();
    private int _currentTab;

    /// <summary>标题栏上的三个页签。建在代码里(见 <see cref="BuildTabStrip"/>)。</summary>
    private Button _tabAppearanceButton = null!;
    private Button _tabShortcutsButton = null!;
    private Button _tabModelButton = null!;

    public SettingsWindow() : this(Settings.Load(), AppPreferences.Instance)
    {
    }

    public SettingsWindow(AppPreferences prefs) : this(Settings.Load(), prefs)
    {
    }

    /// <summary>只给模型配置、外观用当前偏好(知识库等入口只关心模型页)。</summary>
    public SettingsWindow(Settings settings) : this(settings, AppPreferences.Instance)
    {
    }

    public SettingsWindow(Settings settings, AppPreferences prefs) : this(settings, prefs, 0)
    {
    }

    /// <param name="startTab">落在第几页:0 外观、1 快捷键、2 模型。</param>
    public SettingsWindow(Settings settings, AppPreferences prefs, int startTab)
    {
        _settings = settings;
        _prefs = prefs;
        _snapshot = Clone(prefs);

        InitializeComponent();
        ThemeController.Decorate(this);

        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);

        // 模型页在建完控件后载入:_loading 还是 true,写控件不会被当成用户操作。
        BuildLanguageList();
        BuildFontList();
        BuildThemeList();
        BuildSchemeList();
        BuildShortcutList();
        LoadModelPage();
        BuildTabStrip();
        ShowTab(startTab);

        _loading = false;
        SyncAppearanceControls();
    }

    // ---- 外观页 ----

    /// <summary>建主题列表卡片。色样是色值表的快照,换主题后整批重建。</summary>
    private void BuildThemeList()
    {
        ThemeList.Children.Clear();

        foreach (var palette in ThemePalette.All)
            ThemeList.Children.Add(MakeThemeCard(palette));
    }

    private Border MakeThemeCard(ThemePalette palette)
    {
        var selected = palette.Id == _prefs.Theme;

        // 左:27x27 双色色样(主色底 44% + 强调色 56%),外描边。
        var swatchGrid = new Grid();
        swatchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.44, GridUnitType.Star) });
        swatchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.56, GridUnitType.Star) });
        var bgPart = new Border { Background = PaletteBrush(palette, "BgBrush") };
        var accentPart = new Border { Background = PaletteBrush(palette, "AccentBrush") };
        Grid.SetColumn(bgPart, 0);
        Grid.SetColumn(accentPart, 1);
        swatchGrid.Children.Add(bgPart);
        swatchGrid.Children.Add(accentPart);

        var swatch = new Border
        {
            Width = 27,
            Height = 27,
            CornerRadius = new CornerRadius(7),
            BorderBrush = BrushOf("LineBrush"),
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = swatchGrid,
        };

        var texts = new StackPanel
        {
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        texts.Children.Add(new TextBlock
        {
            Text = Loc.T(palette.Name),
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = BrushOf("TextBrush"),
        });
        texts.Children.Add(new TextBlock
        {
            Text = Loc.T(palette.Description),
            FontSize = 9.5,
            Foreground = BrushOf("TextFaintBrush"),
            Margin = new Thickness(0, 1, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(swatch, 0);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(swatch);
        grid.Children.Add(texts);

        var card = new Border
        {
            Cursor = new Cursor(StandardCursorType.Hand),
            Margin = new Thickness(0, 0, 7, 7),
            MinHeight = 42,
            Background = BrushOf(selected ? "CardActiveBrush" : "CardBrush"),
            BorderBrush = BrushOf(selected ? "AccentBrush" : "CardLineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(7, 8),
            Child = grid,
        };
        if (selected)
        {
            card.BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 0,
                Blur = 0,
                Spread = 1,
                Color = palette.ColorOf("AccentBrush") ?? Colors.Transparent,
            });
        }
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed || _loading)
                return;

            ApplyTheme(palette);
        };
        return card;
    }

    /// <summary>建终端配色列表卡片。色样是快照,主题改了要重算「跟随主题」那一项。</summary>
    private void BuildSchemeList()
    {
        SchemeList.Children.Clear();

        foreach (var scheme in TerminalColorScheme.All)
            SchemeList.Children.Add(MakeSchemeCard(scheme));

        // 预设在前当快捷设置,最后一张是用户自定义前景/背景色。
        SchemeList.Children.Add(MakeCustomSchemeCard());
    }

    private Border MakeSchemeCard(TerminalColorScheme scheme)
    {
        var selected = _prefs.TerminalScheme == scheme.Id;

        // 16 色条:横排等宽小色块,外描 1px 圆角条。
        var strip = new Border
        {
            Width = 118,
            Height = 17,
            CornerRadius = new CornerRadius(4),
            BorderBrush = BrushOf("LineBrush"),
            BorderThickness = new Thickness(1),
            Background = SchemeBackground(scheme),
            VerticalAlignment = VerticalAlignment.Center,
            Child = MakeSchemeSwatches(scheme),
        };

        var name = new TextBlock
        {
            Text = Loc.T(scheme.Name),
            FontSize = 10.5,
            FontWeight = FontWeight.Medium,
            Foreground = BrushOf("TextBrush"),
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(strip, 0);
        Grid.SetColumn(name, 1);
        grid.Children.Add(strip);
        grid.Children.Add(name);

        var card = new Border
        {
            Cursor = new Cursor(StandardCursorType.Hand),
            Margin = new Thickness(0, 0, 5, 5),
            MinHeight = 31,
            Background = BrushOf(selected ? "CardActiveBrush" : "CardBrush"),
            BorderBrush = BrushOf(selected ? "AccentBrush" : "CardLineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(5, 9),
            Child = grid,
        };
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed || _loading)
                return;

            // 偏好改了就通知主窗口重画终端 —— 已开的会话不重建,颜色当场变。
            _prefs.TerminalScheme = scheme.Id;
            BuildSchemeList();
            SyncColorControls();
            UpdateFontPreview();
            AppearanceChanged?.Invoke();
        };
        return card;
    }

    /// <summary>「自定义」配色卡片:色样直接拿偏好里的前景/背景色画,左边 Aa 示意前景色。</summary>
    private Border MakeCustomSchemeCard()
    {
        var selected = TerminalColorScheme.IsCustom(_prefs.TerminalScheme);
        var (fg, bg) = EffectiveSchemeColors();
        var palette = IsLightColor(bg)
            ? TerminalView.BuildLightAnsiPalette()
            : TerminalView.BuildDefaultAnsiPalette();

        var stripGrid = new Grid();
        stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24, GridUnitType.Pixel) });
        stripGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var sample = new TextBlock
        {
            Text = "Aa",
            FontSize = 9,
            Foreground = new SolidColorBrush(FromRgb(fg)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var swatches = MakeSwatches(palette.Select(FromRgb));
        Grid.SetColumn(sample, 0);
        Grid.SetColumn(swatches, 1);
        stripGrid.Children.Add(sample);
        stripGrid.Children.Add(swatches);

        var strip = new Border
        {
            Width = 118,
            Height = 17,
            CornerRadius = new CornerRadius(4),
            BorderBrush = BrushOf("LineBrush"),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(FromRgb(bg)),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Child = stripGrid,
        };

        var name = new TextBlock
        {
            Text = Loc.T("自定义"),
            FontSize = 10.5,
            FontWeight = FontWeight.Medium,
            Foreground = BrushOf("TextBrush"),
            Margin = new Thickness(9, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(strip, 0);
        Grid.SetColumn(name, 1);
        grid.Children.Add(strip);
        grid.Children.Add(name);

        var card = new Border
        {
            Cursor = new Cursor(StandardCursorType.Hand),
            Margin = new Thickness(0, 0, 5, 5),
            MinHeight = 31,
            Background = BrushOf(selected ? "CardActiveBrush" : "CardBrush"),
            BorderBrush = BrushOf(selected ? "AccentBrush" : "CardLineBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Padding = new Thickness(5, 9),
            Child = grid,
        };
        card.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed || _loading)
                return;

            _prefs.TerminalScheme = TerminalColorScheme.CustomId;
            BuildSchemeList();
            SyncColorControls();
            UpdateFontPreview();
            AppearanceChanged?.Invoke();
        };
        return card;
    }

    private static UniformGrid MakeSchemeSwatches(TerminalColorScheme scheme) =>
        MakeSwatches(SchemeSwatches(scheme));

    private static UniformGrid MakeSwatches(IEnumerable<Color> colors)
    {
        var grid = new UniformGrid { Columns = 16, Rows = 1 };

        foreach (var color in colors)
        {
            grid.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0.5, 0),
                Background = new SolidColorBrush(color),
            });
        }

        return grid;
    }

    private static IBrush SchemeBackground(TerminalColorScheme scheme)
    {
        if (!scheme.FollowsTheme)
            return new SolidColorBrush(FromRgb(scheme.Background));

        var theme = ThemeController.Current ?? ThemePalette.ById(ThemeCatalog.Default);
        return new SolidColorBrush(theme.ColorOf("TermBgBrush") ?? Colors.Black);
    }

    private static IReadOnlyList<Color> SchemeSwatches(TerminalColorScheme scheme)
    {
        if (!scheme.FollowsTheme)
            return scheme.Ansi.ToArray().Select(FromRgb).ToList();

        var theme = ThemeController.Current ?? ThemePalette.ById(ThemeCatalog.Default);
        return TerminalAppearance.AnsiPaletteFor(theme).Select(FromRgb).ToList();
    }

    private void BuildLanguageList()
    {
        _syncing = true;
        try
        {
            var items = new[]
            {
                new LanguageItem(Loc.Chinese, Loc.T("简体中文")),
                new LanguageItem(Loc.English, "English"),
            };
            LanguageBox.ItemsSource = items;
            LanguageBox.SelectedItem = items.FirstOrDefault(i => i.Id == Loc.Normalize(_prefs.Language)) ?? items[0];
        }
        finally
        {
            _syncing = false;
        }
    }

    private void BuildFontList()
    {
        _fontItems = TerminalAppearance.FontFamilies.Select(f => new FontItem(f)).ToList();
        FontFamilyBox.ItemsSource = _fontItems;
    }

    /// <summary>把偏好里的值刷到控件上(进窗口时、以及恢复默认后)。</summary>
    private void SyncAppearanceControls()
    {
        _syncing = true;
        try
        {
            var font = TerminalAppearance.FontFamilies
                .FirstOrDefault(f => f == _prefs.TerminalFontFamily, TerminalAppearance.FontFamilies[0]);
            FontFamilyBox.SelectedItem = _fontItems.FirstOrDefault(f => f.Family == font);
            FontSizeSlider.Value = Math.Clamp(_prefs.TerminalFontSize, FontSizeSlider.Minimum, FontSizeSlider.Maximum);
            FontSizeValue.Text = $"{FontSizeSlider.Value:0}";
            UiFontSizeSlider.Value = Math.Clamp(_prefs.UiFontSize, UiFontSizeSlider.Minimum, UiFontSizeSlider.Maximum);
            UiFontSizeValue.Text = $"{UiFontSizeSlider.Value:0.#}";
            ForwardAttemptsBox.Text = _prefs.ForwardRetryAttempts.ToString();
            ForwardCeilingBox.Text = _prefs.ForwardRetryCeilingSeconds.ToString();
            SshKeepAliveBox.Text = _prefs.SshKeepAliveSeconds.ToString();
            if (LanguageBox.ItemsSource is IEnumerable<LanguageItem> languages)
                LanguageBox.SelectedItem = languages.FirstOrDefault(i => i.Id == Loc.Normalize(_prefs.Language)) ?? languages.FirstOrDefault();
            SyncColorControlsCore();
        }
        finally
        {
            _syncing = false;
        }

        UpdateFontPreview();
    }

    private void ApplyTheme(ThemePalette palette)
    {
        _prefs.Theme = palette.Id;
        ClosePalettePopup();

        // 主题写进应用级资源,所有窗口即时更新。
        ThemeController.Apply(palette);
        ThemeController.Decorate(this);

        // 卡片上的画刷是当时的快照,换主题后整批按新配色重建。
        _recordingActionId = "";
        BuildThemeList();
        BuildSchemeList();
        BuildShortcutList();
        SyncAppearanceControls();

        AppearanceChanged?.Invoke();
    }

    private void OnLanguageChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncing)
            return;
        if (LanguageBox.SelectedItem is not LanguageItem item)
            return;
        if (Loc.Normalize(_prefs.Language) == item.Id)
            return;

        _prefs.Language = item.Id;
        Loc.SetLanguage(item.Id);
        RefreshLocalizedContent();
    }

    /// <summary>语言切换后重建代码里动态生成的文案(主题卡、配色名、快捷键、页签、模型页下拉)。</summary>
    private void RefreshLocalizedContent()
    {
        BuildFontList();
        BuildThemeList();
        BuildSchemeList();
        BuildShortcutList();
        BuildTabStrip();
        ShowTab(_currentTab);

        FlushProviderFields();
        var providerId = _editingProviderId;
        var wasLoading = _loading;
        _loading = true;
        try
        {
            ResetProviderList(providerId);
            ResetGlobalProxyList();
            LoadProviderFields();
        }
        finally
        {
            _loading = wasLoading;
        }

        SyncAppearanceControls();
    }

    private void OnFontFamilyChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading || _syncing)
            return;

        if (FontFamilyBox.SelectedItem is FontItem item)
        {
            _prefs.TerminalFontFamily = item.Family;
            AppearanceChanged?.Invoke();
            UpdateFontPreview();
        }
    }

    private void OnFontSizeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading || _syncing)
            return;

        var value = FontSizeSlider.Value;
        FontSizeValue.Text = $"{value:0}";
        _prefs.TerminalFontSize = value;
        AppearanceChanged?.Invoke();
        UpdateFontPreview();
    }

    private void OnUiFontSizeChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loading || _syncing)
            return;

        var value = UiFontSizeSlider.Value;
        UiFontSizeValue.Text = $"{value:0.#}";
        _prefs.UiFontSize = value;
        UiFontScale.Apply(value);
    }

    /// <summary>把当前方案的有效前景/背景色刷到两个色块上。</summary>
    private void SyncColorControls()
    {
        _syncing = true;
        try
        {
            SyncColorControlsCore();
        }
        finally
        {
            _syncing = false;
        }
    }

    private void SyncColorControlsCore()
    {
        var (fg, bg) = EffectiveSchemeColors();
        UpdateColorWells(fg, bg);
    }

    private void UpdateColorWells()
    {
        var (fg, bg) = EffectiveSchemeColors();
        UpdateColorWells(fg, bg);
    }

    private void UpdateColorWells(uint fg, uint bg)
    {
        TermFgWell.Background = new SolidColorBrush(FromRgb(fg));
        TermBgWell.Background = new SolidColorBrush(FromRgb(bg));
        // 色块上的小箭头按底色明暗取对比色,深浅底都看得清。
        TermFgWell.Foreground = new SolidColorBrush(ContrastOn(fg));
        TermBgWell.Foreground = new SolidColorBrush(ContrastOn(bg));
    }

    private static Color ContrastOn(uint rgb) => IsLightColor(rgb)
        ? Color.FromArgb(0x99, 0x00, 0x00, 0x00)
        : Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF);

    /// <summary>当前生效的终端前景/背景色:自定义取偏好,预设取方案,跟随主题取主题的终端色。</summary>
    private (uint Fg, uint Bg) EffectiveSchemeColors()
    {
        if (TerminalColorScheme.IsCustom(_prefs.TerminalScheme))
        {
            var fg = TerminalColorScheme.TryParseHex(_prefs.TerminalForeground, out var f) ? f : 0xD3D3D3;
            var bg = TerminalColorScheme.TryParseHex(_prefs.TerminalBackground, out var b) ? b : 0x000000;
            return (fg, bg);
        }

        var scheme = TerminalColorScheme.ById(_prefs.TerminalScheme);
        if (!scheme.FollowsTheme)
            return (scheme.Foreground, scheme.Background);

        var theme = ThemeController.Current ?? ThemePalette.ById(ThemeCatalog.Default);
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

    /// <summary>预览框按当前字体/字号/配色显示,改一个字母就能看出效果。</summary>
    private void UpdateFontPreview()
    {
        var family = FontFamilyBox.SelectedItem is FontItem item
            ? item.Family
            : TerminalAppearance.FontFamilies[0];
        var (fg, bg) = EffectiveSchemeColors();

        FontPreview.FontFamily = new FontFamily(family);
        FontPreview.FontSize = Math.Clamp(FontSizeSlider.Value, 9, 28);
        FontPreview.Foreground = new SolidColorBrush(FromRgb(fg));
        FontPreviewBox.Background = new SolidColorBrush(FromRgb(bg));
    }

    // ---- 快捷键页 ----

    private void BuildShortcutList()
    {
        ShortcutList.Children.Clear();
        _shortcutItems.Clear();

        // 动作清单来自共享登记处。设置页只负责编辑,不认识具体做什么。
        foreach (var action in ShortcutCatalog.All)
        {
            var gestureText = new TextBlock
            {
                FontSize = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = BrushOf("TextBrush"),
            };

            var item = new ShortcutItem(action, _prefs.GetShortcut(action.Id, action.DefaultGesture), gestureText);
            _shortcutItems.Add(item);

            var row = new Grid { Margin = new Thickness(0, 0, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            names.Children.Add(new TextBox
            {
                Classes = { "selectable" },
                FontSize = 10.5,
                FontWeight = FontWeight.Medium,
                Text = Loc.T(action.Name),
                TextWrapping = TextWrapping.NoWrap,
                Foreground = BrushOf("TextBrush"),
            });
            names.Children.Add(new TextBox
            {
                Classes = { "selectable" },
                FontSize = 9,
                Text = Loc.T(action.Category),
                TextWrapping = TextWrapping.NoWrap,
                Foreground = BrushOf("TextFaintBrush"),
                Margin = new Thickness(0, 2, 0, 0),
            });
            Grid.SetColumn(names, 0);
            row.Children.Add(names);

            var box = new Border
            {
                Cursor = new Cursor(StandardCursorType.Hand),
                VerticalAlignment = VerticalAlignment.Center,
                Background = BrushOf("BgInsetBrush"),
                BorderBrush = BrushOf("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 3),
                MinWidth = 110,
                Child = gestureText,
            };
            box.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(box).Properties.IsLeftButtonPressed)
                    return;

                BeginRecord(item);
            };
            Grid.SetColumn(box, 1);
            row.Children.Add(box);

            ShortcutList.Children.Add(row);
        }
    }

    /// <summary>点那一格就开始录制:按下想要的组合键,松开就定下来。</summary>
    private void BeginRecord(ShortcutItem item)
    {
        RefreshShortcutItems();
        _recordingActionId = item.Action.Id;
        item.Recording = true;
        item.Gesture = Loc.T("按下组合键…");

        // 录制期间要能收到按键,窗口自己拿焦点。
        Focus();
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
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

        var gesture = Describe(e.Key, e.KeyModifiers);
        var item = _shortcutItems.FirstOrDefault(i => i.Action.Id == _recordingActionId);
        _recordingActionId = "";

        if (item is not null)
        {
            item.Recording = false;
            item.Gesture = gesture;
            _prefs.Shortcuts[item.Action.Id] = gesture;
            ShortcutsChanged?.Invoke();
        }

        e.Handled = true;
    }

    private void RefreshShortcutItems()
    {
        foreach (var item in _shortcutItems)
        {
            item.Recording = false;
            item.Gesture = _prefs.GetShortcut(item.Action.Id, item.Action.DefaultGesture);
        }
    }

    /// <summary>把一次按键翻成键位文本(与 WPF 壳的 GestureMatcher.Describe 同形)。</summary>
    private static string Describe(Key key, KeyModifiers modifiers)
    {
        var parts = new List<string>(5);

        if ((modifiers & KeyModifiers.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & KeyModifiers.Shift) != 0) parts.Add("Shift");
        if ((modifiers & KeyModifiers.Alt) != 0) parts.Add("Alt");
        if ((modifiers & KeyModifiers.Meta) != 0) parts.Add("Win");

        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    // ---- 页面切换 ----

    /// <summary>
    /// 在标题栏里搭三个页签。页签挂在 ChromeBar.Extra 里,
    /// 写在 XAML 里拿不到按钮改 Tag,所以建在代码里。
    /// </summary>
    private void BuildTabStrip()
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };

        _tabAppearanceButton = BuildTabButton(Loc.T("外观"), () => ShowTab(0));
        _tabShortcutsButton = BuildTabButton(Loc.T("快捷键"), () => ShowTab(1));
        _tabModelButton = BuildTabButton(Loc.T("模型"), () => ShowTab(2));

        panel.Children.Add(_tabAppearanceButton);
        panel.Children.Add(_tabShortcutsButton);
        panel.Children.Add(_tabModelButton);

        Chrome.Extra = panel;
    }

    private static Button BuildTabButton(string text, Action onClick)
    {
        var button = new Button
        {
            Classes = { "viewTab" },
            Content = new TextBlock { Text = text },
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private void ShowTab(int index)
    {
        _currentTab = index;
        AppearanceScroll.IsVisible = index == 0;
        ShortcutPanelHost.IsVisible = index == 1;
        ModelScroll.IsVisible = index == 2;

        _tabAppearanceButton.Tag = index == 0 ? "active" : null;
        _tabShortcutsButton.Tag = index == 1 ? "active" : null;
        _tabModelButton.Tag = index == 2 ? "active" : null;
    }

    // ---- 底部按钮 ----

    private void OnResetDefaults(object? sender, RoutedEventArgs e)
    {
        _prefs.TerminalFontFamily = "";
        _prefs.TerminalFontSize = 13;
        _prefs.UiFontSize = UiFontScale.DefaultFontSize;
        _prefs.TerminalScheme = TerminalColorScheme.FollowThemeId;
        _prefs.TerminalForeground = "#D3D3D3";
        _prefs.TerminalBackground = "#000000";
        _prefs.Theme = ThemeCatalog.Default;
        _prefs.Language = Loc.Chinese;
        _prefs.ForwardRetryAttempts = ForwardBackoff.MaxAttempts;
        _prefs.ForwardRetryCeilingSeconds = ForwardBackoff.DefaultCeilingSeconds;
        _prefs.SshKeepAliveSeconds = 30;
        _prefs.Shortcuts.Clear();

        Loc.SetLanguage(Loc.Chinese);
        RefreshLocalizedContent();
        UiFontScale.Apply(_prefs.UiFontSize);
        ApplyTheme(ThemePalette.ById(ThemeCatalog.Default));
        RefreshShortcutItems();

        ShortcutsChanged?.Invoke();
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        // 模型配置走「保存才生效」;外观与快捷键本来就是即时的,这里只是补一次落盘。
        FlushPendingPaletteApply();
        SaveModelPage();
        ApplyConnectionPreferences();
        _settings.Save();
        _prefs.Save();
        Close();
    }

    private void ApplyConnectionPreferences()
    {
        _prefs.ForwardRetryAttempts = ParseBounded(ForwardAttemptsBox.Text,
            ForwardBackoff.MinAttempts, ForwardBackoff.MaxAttemptsLimit, ForwardBackoff.MaxAttempts);
        _prefs.ForwardRetryCeilingSeconds = ParseBounded(ForwardCeilingBox.Text,
            ForwardBackoff.MinCeilingSeconds, ForwardBackoff.MaxCeilingSeconds, ForwardBackoff.DefaultCeilingSeconds);
        _prefs.SshKeepAliveSeconds = ParseBounded(SshKeepAliveBox.Text, 0, 600, 30);
    }

    private static int ParseBounded(string? text, int min, int max, int fallback) =>
        int.TryParse(text?.Trim(), out var value) && value >= min && value <= max ? value : fallback;

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        // 外观是即时生效的,取消得把界面退回去,不然关了窗口还留着改动。
        RestoreSnapshot();
        Close();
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
        _prefs.Language = _snapshot.Language;
        _prefs.ForwardRetryAttempts = _snapshot.ForwardRetryAttempts;
        _prefs.ForwardRetryCeilingSeconds = _snapshot.ForwardRetryCeilingSeconds;
        _prefs.SshKeepAliveSeconds = _snapshot.SshKeepAliveSeconds;

        _prefs.Shortcuts.Clear();
        foreach (var (key, value) in _snapshot.Shortcuts)
            _prefs.Shortcuts[key] = value;

        Loc.SetLanguage(_snapshot.Language);
        UiFontScale.Apply(_prefs.UiFontSize);
        ApplyTheme(ThemePalette.ById(_snapshot.Theme));
        RefreshShortcutItems();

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
        Language = source.Language,
        ForwardRetryAttempts = source.ForwardRetryAttempts,
        ForwardRetryCeilingSeconds = source.ForwardRetryCeilingSeconds,
        SshKeepAliveSeconds = source.SshKeepAliveSeconds,
        Shortcuts = new Dictionary<string, string>(source.Shortcuts),
    };

    // ---- 画刷与颜色 ----

    private IBrush BrushOf(string key)
    {
        if (ThemeController.Current?.ColorOf(key) is { } color)
            return new SolidColorBrush(color);

        return (IBrush)(this.FindResource(key) ?? Brushes.Transparent);
    }

    private static IBrush PaletteBrush(ThemePalette palette, string key) =>
        new SolidColorBrush(palette.ColorOf(key) ?? Colors.Black);

    private static Color FromRgb(uint rgb) =>
        Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    // ---- 列表项 ----

    /// <summary>字体下拉里的一项。</summary>
    private sealed class FontItem
    {
        public string Family { get; }

        public FontItem(string family) => Family = family;

        public override string ToString()
        {
            // 下拉里显示字体自己的名字,后面跟上等宽标记。
            var name = Family.Split(',')[0].Trim();
            return Loc.T($"{name}  (等宽)");
        }
    }

    /// <summary>界面语言下拉项:Id 存偏好,Name 原样显示,不进翻译表。</summary>
    private sealed record LanguageItem(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    /// <summary>快捷键列表里的一项。</summary>
    private sealed class ShortcutItem
    {
        private string _gesture;

        public ShortcutDefinition Action { get; }
        public TextBlock GestureText { get; }
        public bool Recording { get; set; }

        public string Gesture
        {
            get => _gesture;
            set
            {
                _gesture = value;
                GestureText.Text = value;
            }
        }

        public ShortcutItem(ShortcutDefinition action, string gesture, TextBlock gestureText)
        {
            Action = action;
            _gesture = gesture;
            GestureText = gestureText;
            GestureText.Text = gesture;
        }
    }
}
