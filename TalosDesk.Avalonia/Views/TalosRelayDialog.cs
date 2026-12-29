using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.TalosLink;
using TalosDesk.Theming;

namespace TalosDesk.Views;

internal sealed class TalosRelayDialog : Window
{
    internal TalosRelaySettings? Settings { get; private set; }

    internal TalosRelayDialog(TalosRelaySettings? current)
    {
        Title = Loc.T("自建中继");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeLookup.Brush("BgBrush");
        var body = new StackPanel { Margin = new Thickness(20), Spacing = 10 };
        Content = body;
        body.Children.Add(new TextBlock
        {
            Text = Loc.T("双方填写同一台中继。共享方还需打开允许外网连接。IP 直连不会使用中继。"),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(new TextBlock { Text = Loc.T("中继地址和端口") });
        var endpoint = new TextBox { Text = current?.Endpoint, PlaceholderText = "relay.example.com:443", Classes = { "field" } };
        body.Children.Add(endpoint);
        body.Children.Add(new TextBlock { Text = Loc.T("中继访问令牌") });
        var secret = new TextBox { Text = current?.AccessToken, PasswordChar = '●', MaxLength = 256, Classes = { "field" } };
        body.Children.Add(secret);
        var error = new TextBlock { Foreground = ThemeLookup.Brush("DangerBrush"), IsVisible = false, TextWrapping = TextWrapping.Wrap };
        body.Children.Add(error);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var clear = new Button { Content = Loc.T("停用中继"), IsVisible = current is not null, Classes = { "outline" } };
        var cancel = new Button { Content = Loc.T("取消"), Classes = { "outline" } };
        var save = new Button { Content = Loc.T("保存"), Classes = { "primary" } };
        clear.Click += (_, _) => Close(true);
        cancel.Click += (_, _) => Close(false);
        save.Click += (_, _) =>
        {
            var settings = new TalosRelaySettings(endpoint.Text?.Trim() ?? "", secret.Text?.Trim() ?? "");
            if (!settings.Valid)
            {
                error.Text = Loc.T("请填写有效地址和 24 至 256 位中继令牌");
                error.IsVisible = true;
                return;
            }
            Settings = settings;
            Close(true);
        };
        actions.Children.Add(clear);
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        body.Children.Add(actions);
    }
}
