using System.Reflection;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Agent;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Remote;
using TalosDesk.Theming;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 所有弹窗的「构造不崩」回归。
///
/// 起因:1.1.3 装出来点「添加订阅」直接崩进程 —— XAML 里写了 IsChecked="True",
/// 解析到那一行立刻触发 Checked,而它依赖的 ImportButton 还没被赋值。这类缺陷
/// 不构造窗口就永远发现不了,可每加一个弹窗都手工点一遍也不现实。
///
/// 【只构造不 Show】ShowDialog 会阻塞测试线程;构造已经覆盖了 XAML 初始化期,
/// 那正是上面那种崩溃发生的地方。
/// </summary>
public class DialogConstructionTests
{
    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static void PumpLayout(Window window)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs(null);
            window.UpdateLayout();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MultilineEditorFillsAvailableHeightAndStartsAtFirstLine(bool readOnly) => AvaloniaUi.Run(() =>
    {
        var initial = "第一行\n第二行\n第三行\n";
        var dialog = (MultilineEditorDialog)Activator.CreateInstance(typeof(MultilineEditorDialog),
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            ["edit.txt", initial, readOnly, ""], null)!;
        try
        {
            dialog.Show();
            PumpLayout(dialog);
            var editor = Field<TextBox>(dialog, "_editor");
            Assert.True(editor.Bounds.Height > 300, $"编辑区高度只有 {editor.Bounds.Height}");
            Assert.Equal(initial, editor.Text);
            Assert.Equal(0, editor.CaretIndex);
            Assert.Equal(Avalonia.Layout.VerticalAlignment.Top, editor.VerticalContentAlignment);
            Assert.Equal(readOnly, editor.IsReadOnly);
            dialog.Width = 460;
            dialog.Height = 320;
            PumpLayout(dialog);
            Assert.True(editor.Bounds.Height > 150, $"缩小后编辑区高度只有 {editor.Bounds.Height}");
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void DeviceDialogStartsOnSshWithDefaultPort() => AvaloniaUi.Run(() =>
    {
        var dialog = new DeviceDialog(null);
        try
        {
            Assert.Equal("新建设备", dialog.Title);
            Assert.Equal("22", dialog.PortBox.Text);
            Assert.Equal("active", dialog.ProtoSsh.Tag);
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void TalosLinkIsInlineInDeviceDialog() => AvaloniaUi.Run(() =>
    {
        var create = new DeviceDialog(null);
        var edit = new DeviceDialog(new DeviceRecord { Name = "test", Host = "10.0.0.1" });
        var copy = new DeviceDialog(new DeviceRecord { Name = "test", Host = "10.0.0.1" }, asNew: true);
        try
        {
            Assert.Same(create.ProtoSsh.Parent, create.ProtoTalosLink.Parent);
            Assert.True(create.ProtoTalosLink.IsVisible);
            Assert.True(edit.ProtoTalosLink.IsVisible);
            Assert.True(copy.ProtoTalosLink.IsVisible);
            create.ProtoTalosLink.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("active", create.ProtoTalosLink.Tag);
            Assert.True(create.TalosLinkPanel.IsVisible);
            Assert.False(create.HostGrid.IsVisible);
            Assert.False(create.UserPanel.IsVisible);
            Assert.False(create.SecretPanel.IsVisible);
            Assert.Equal("", create.Record.Host);
        }
        finally { create.Close(); edit.Close(); copy.Close(); }
    });

    [Fact]
    public void DeviceDialogAsNewKeepsFieldsButRelabelsTitle() => AvaloniaUi.Run(() =>
    {
        var dialog = new DeviceDialog(new DeviceRecord { Name = "旧名字", Host = "10.0.0.9" }, asNew: true);
        try
        {
            Assert.Equal("新建设备", dialog.Title);
            Assert.Equal("旧名字", dialog.NameBox.Text);
            Assert.Equal("10.0.0.9", dialog.HostBox.Text);
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void ManualConnectDialogShowsPickerAndFormOnOnePage() => AvaloniaUi.Run(() =>
    {
        var dialog = new ManualConnectDialog();
        try
        {
            Assert.Equal("快速连接", dialog.Title);
            // 一页两个通道:左边已保存主机、右边现填一台,都亮着;不再有「新地址」这种换页按钮。
            Assert.True(dialog.PickPanel.IsVisible);
            Assert.True(dialog.FormPanel.IsVisible);
            Assert.True(dialog.ConnectButton.IsVisible);
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void PromptDialogEnablesOkOnlyWhenNotEmpty() => AvaloniaUi.Run(() =>
    {
        var empty = new PromptDialog();
        try
        {
            // 初始禁用;赋一次非空再清空,以走 TextChanged 把确定键禁回去。
            Assert.False(empty.OkButton.IsEnabled);
            empty.Input.Text = "旧名字";
            Dispatcher.UIThread.RunJobs(null);
            Assert.True(empty.OkButton.IsEnabled);
            empty.Input.Text = "";
            Dispatcher.UIThread.RunJobs(null);
            Assert.False(empty.OkButton.IsEnabled);
        }
        finally
        {
            empty.Close();
        }

        var filled = new PromptDialog();
        try
        {
            filled.Input.Text = "旧名字.txt";
            Dispatcher.UIThread.RunJobs(null);
            Assert.True(filled.OkButton.IsEnabled);
            Assert.Equal("旧名字.txt", filled.Value);
        }
        finally
        {
            filled.Close();
        }
    });

    [Fact]
    public void PasteTextDialogRequiresBothNameAndBody() => AvaloniaUi.Run(() =>
    {
        var dialog = (PasteTextDialog)typeof(PasteTextDialog)
            .GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance, Type.EmptyTypes)!
            .Invoke(null);
        try
        {
            var nameBox = Field<TextBox>(dialog, "_nameBox");
            var bodyBox = Field<TextBox>(dialog, "_bodyBox");
            var okButton = Field<Button>(dialog, "_okButton");

            Assert.False(okButton.IsEnabled);
            nameBox.Text = "交换机日志";
            Dispatcher.UIThread.RunJobs(null);
            Assert.False(okButton.IsEnabled); // 正文还空着
            bodyBox.Text = "interface Gi0/1 is down";
            Dispatcher.UIThread.RunJobs(null);
            Assert.True(okButton.IsEnabled);
            Assert.Equal("交换机日志", dialog.DocName);
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void ProxyDialogDefaultsToJumpKind() => AvaloniaUi.Run(() =>
    {
        var dialog = new ProxyDialog(null);
        try
        {
            Assert.Equal("新建代理设置", dialog.Title);
            Assert.Equal("active", dialog.JumpButton.Tag);
            Assert.True(dialog.JumpPanel.IsVisible);
            Assert.False(dialog.SocketPanel.IsVisible);
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void ForwardDialogDefaultsToLocalForward() => AvaloniaUi.Run(() =>
    {
        var dialog = new ForwardDialog(null);
        try
        {
            Assert.Equal("新建转发规则", dialog.Title);
            Assert.Equal("127.0.0.1", dialog.ListenHostBox.Text);
            // 一台 SSH 设备都没有时要给出去加设备的提示,而不是空白按钮。
            Assert.False(string.IsNullOrWhiteSpace(dialog.DeviceButton.Content?.ToString()));
        }
        finally
        {
            dialog.Close();
        }
    });

    [Fact]
    public void KnowledgeWindowLandsOnListInsteadOfBlankShell() => AvaloniaUi.Run(() =>
    {
        var window = new KnowledgeWindow(new TalosDesk.Agent.Settings());
        try
        {
            var statusText = Field<TextBox>(window, "_statusText");
            var docList = Field<StackPanel>(window, "_docList");

            // 空库也得有那句「还没有资料」;有资料就得有行。两种都要求列表非空。
            Assert.Contains("份资料", statusText.Text ?? "");
            Assert.True(docList.Children.Count > 0);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void RemoteKeyDialogShowsBuiltinsAndEmptyCustomState() => AvaloniaUi.Run(() =>
    {
        var (window, rowHost) = RemoteKeyDialog.CreateForTest();
        try
        {
            // 内置几条 + 空状态那一行(有自定义时是分隔线 + 每个自定义一行):
            // 打开就有东西看,不是一片空白。
            var expected = RemoteKeys.Builtins.Count +
                           (RemoteKeys.Custom.Count > 0 ? 1 + RemoteKeys.Custom.Count : 1);
            Assert.Equal(expected, rowHost.Children.Count);
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public void UiFontScaleScalesDeclaredFontSizeButNotInheritedOrIgnored() => AvaloniaUi.Run(() =>
    {
        UiFontScale.Install();
        UiFontScale.Apply(UiFontScale.BaseFontSize);

        var declared = new TextBlock { Text = "声明", FontSize = 10 };
        var inherited = new TextBlock { Text = "继承" };
        var skipped = new TextBlock { Text = "预览", FontSize = 13 };
        skipped.Classes.Add(UiFontScale.IgnoreClass);
        var panel = new StackPanel();
        panel.Children.Add(declared);
        panel.Children.Add(inherited);
        panel.Children.Add(skipped);

        var window = new Window
        {
            Content = panel,
            FontSize = 12,
            Width = 160,
            Height = 120,
            ShowInTaskbar = false,
        };
        try
        {
            window.Show();
            PumpLayout(window);

            // 基准字号下缩放比为 1,控件字号不变。
            Assert.Equal(10, declared.FontSize, 3);
            Assert.Equal(12, inherited.FontSize, 3);
            Assert.Equal(13, skipped.FontSize, 3);

            UiFontScale.Apply(11.5);
            var scale = 11.5 / 11;
            // 自己声明过的按比例放大;继承的跟着窗口走;打了 noUiScale 的不动。
            Assert.Equal(10 * scale, declared.FontSize, 3);
            Assert.Equal(12 * scale, inherited.FontSize, 3);
            Assert.Equal(13, skipped.FontSize, 3);

            // 改字号之后才进树的新控件也按当前字号缩放。
            var late = new TextBlock { Text = "后加", FontSize = 10 };
            panel.Children.Add(late);
            PumpLayout(window);
            Assert.Equal(10 * scale, late.FontSize, 3);
        }
        finally
        {
            UiFontScale.Apply(UiFontScale.DefaultFontSize);
            window.Close();
        }
    });

    [Fact]
    public void SettingsWindowExposesUiFontAndCustomColorControls() => AvaloniaUi.Run(() =>
    {
        var window = new SettingsWindow(new TalosDesk.Agent.Settings(), new AppPreferences(), 0);
        try
        {
            Assert.IsAssignableFrom<ISolidColorBrush>(window.TermFgWell.Background);
            Assert.IsAssignableFrom<ISolidColorBrush>(window.TermBgWell.Background);
            Assert.Equal(UiFontScale.DefaultFontSize, window.UiFontSizeSlider.Value, 3);
            Assert.Contains(UiFontScale.IgnoreClass, window.FontPreview.Classes);
        }
        finally
        {
            window.Close();
        }
    });
}
