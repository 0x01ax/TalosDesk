using System.Windows;
using TalosDesk.Theming;

namespace TalosDesk.Agent;

public partial class SettingsWindow : Window
{
    private readonly Settings _settings;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    public SettingsWindow(Settings settings)
    {
        InitializeComponent();

        _settings = settings;
        BaseUrlBox.Text = settings.BaseUrl;
        ApiKeyBox.Text = settings.ApiKey;
        ModelBox.Text = settings.Model;
        StepsBox.Text = settings.MaxSteps.ToString();

        Loaded += (_, _) =>
        {
            ApiKeyBox.Focus();
            ApiKeyBox.CaretIndex = ApiKeyBox.Text.Length;
        };
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        _settings.BaseUrl = BaseUrlBox.Text.Trim();
        _settings.ApiKey = ApiKeyBox.Text.Trim();
        _settings.Model = ModelBox.Text.Trim();
        if (int.TryParse(StepsBox.Text.Trim(), out var steps))
            _settings.MaxSteps = Math.Clamp(steps, 1, 20);

        _settings.Save();
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
