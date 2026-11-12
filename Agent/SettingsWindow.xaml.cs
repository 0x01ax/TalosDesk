using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TalosDesk.Chrome;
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
    private string _recordingActionId = "";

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

    public SettingsWindow(Settings settings, AppPreferences prefs)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己的那层顶上。
        ChromeHost.Apply(this);

        _settings = settings;
        _prefs = prefs;
        _snapshot = Clone(prefs);

        // 窗口自己的资源也得挂上主题 —— 它是独立窗口,不在主窗口的资源树里。
        ThemeController.Attach(this);

        BaseUrlBox.Text = settings.BaseUrl;
        ApiKeyBox.Text = settings.ApiKey;
        ModelBox.Text = settings.Model;
        StepsBox.Text = settings.MaxSteps.ToString();

        BuildThemeList();
        BuildFontList();
        BuildShortcutList();
        BuildTabStrip();

        _loading = false;
        SyncAppearanceControls();

        Loaded += (_, _) =>
        {
            ApiKeyBox.Focus();
            ApiKeyBox.CaretIndex = ApiKeyBox.Text.Length;
        };
    }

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

    /// <summary>预览框按当前字体/字号显示,改一个字母就能看出效果。</summary>
    private void UpdateFontPreview()
    {
        var family = FontFamilyBox.SelectedItem is FontItem item
            ? item.Family
            : TerminalAppearance.FontFamilies[0];

        FontPreview.FontFamily = new FontFamily(family);
        FontPreview.FontSize = Math.Clamp(FontSizeSlider.Value, 9, 28);
        FontPreview.Foreground = (Brush)FindResource("TextBrush");
    }

    // ---- 快捷键页 ----

    private void BuildShortcutList()
    {
        // 动作清单来自全局登记处。设置页只负责编辑,不认识具体做什么。
        var items = ShortcutCatalog.All.Select(a => new ShortcutItem(a)).ToList();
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

        HintText.Text = index == 2
            ? "模型配置在保存后生效。"
            : "外观与快捷键即时生效,取消可退回。";
    }

    // ---- 底部按钮 ----

    private void OnResetDefaults(object sender, RoutedEventArgs e)
    {
        _prefs.TerminalFontFamily = "";
        _prefs.TerminalFontSize = 13;
        _prefs.Theme = "dark";
        _prefs.Shortcuts.Clear();

        ApplyTheme(ThemePalette.ById("dark"));
        SyncAppearanceControls();
        RefreshShortcutItems();

        AppearanceChanged?.Invoke();
        ShortcutsChanged?.Invoke();
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _settings.BaseUrl = BaseUrlBox.Text.Trim();
        _settings.ApiKey = ApiKeyBox.Text.Trim();
        _settings.Model = ModelBox.Text.Trim();
        if (int.TryParse(StepsBox.Text.Trim(), out var steps))
            _settings.MaxSteps = Math.Clamp(steps, 1, 20);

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
        _prefs.Theme = _snapshot.Theme;

        _prefs.Shortcuts.Clear();
        foreach (var (key, value) in _snapshot.Shortcuts)
            _prefs.Shortcuts[key] = value;

        ApplyTheme(ThemePalette.ById(_snapshot.Theme));
        SyncAppearanceControls();
        RefreshShortcutItems();

        AppearanceChanged?.Invoke();
        ShortcutsChanged?.Invoke();
    }

    private static AppPreferences Clone(AppPreferences source) => new()
    {
        TerminalFontFamily = source.TerminalFontFamily,
        TerminalFontSize = source.TerminalFontSize,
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
