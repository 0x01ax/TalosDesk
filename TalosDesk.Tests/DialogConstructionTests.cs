using System.Windows;
using TalosDesk.Agent;
using TalosDesk.Agent.Knowledge;
using TalosDesk.Hosts;
using TalosDesk.Remote;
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
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与主题资源。同集合串行。
[Collection("WPF 共享 Application")]
public class DialogConstructionTests
{
    private static readonly Application App = TestApp.Ensure();

    private static void OnUi(Action action) => App.Dispatcher.Invoke(action);

    private static void EnsureTheme()
    {
        if (App.Resources.MergedDictionaries.Any(d =>
                d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true))
            return;

        App.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
        });
    }

    [Fact]
    public void DeviceDialogStartsOnSshWithDefaultPort() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new DeviceDialog(null);

        Assert.Equal("新建设备", dialog.Title);
        Assert.Equal("22", dialog.PortBox.Text);
        Assert.Equal("active", dialog.ProtoSsh.Tag);
        dialog.Close();
    });

    [Fact]
    public void DeviceDialogAsNewKeepsFieldsButRelabelsTitle() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new DeviceDialog(new DeviceRecord { Name = "旧名字", Host = "10.0.0.9" }, asNew: true);

        Assert.Equal("新建设备", dialog.Title);
        Assert.Equal("旧名字", dialog.NameBox.Text);
        Assert.Equal("10.0.0.9", dialog.HostBox.Text);
        dialog.Close();
    });

    [Fact]
    public void ManualConnectDialogShowsPickerAndFormOnOnePage() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new ManualConnectDialog();

        Assert.Equal("快速连接", dialog.Title);
        // 一页两个通道:左边已保存主机、右边现填一台,都亮着;不再有「新地址」这种换页按钮。
        Assert.Equal(Visibility.Visible, dialog.PickPanel.Visibility);
        Assert.Equal(Visibility.Visible, dialog.FormPanel.Visibility);
        Assert.Equal(Visibility.Visible, dialog.ConnectButton.Visibility);
        dialog.Close();
    });

    [Fact]
    public void ModelParamsDialogFillsSavedOverridesOnly() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new ModelParamsDialog("DeepSeek", "deepseek-chat", 200000, null, 128000);

        // 存过的覆盖值进输入框,内置参考值只进提示行。
        Assert.Equal("200000", dialog.ContextBox.Text);
        Assert.Equal("", dialog.MaxOutputBox.Text);
        Assert.Contains("内置参考", dialog.ContextHint.Text);
        dialog.Close();
    });

    [Fact]
    public void PromptDialogEnablesOkOnlyWhenNotEmpty() => OnUi(() =>
    {
        EnsureTheme();
        var empty = new PromptDialog("重命名", "新名字", "", "确定", "");
        Assert.False(empty.OkButton.IsEnabled);
        empty.Close();

        var filled = new PromptDialog("重命名", "新名字", "旧名字.txt", "确定", "");
        Assert.True(filled.OkButton.IsEnabled);
        Assert.Equal("旧名字.txt", filled.Value);
        filled.Close();
    });

    [Fact]
    public void PasteTextDialogRequiresBothNameAndBody() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new PasteTextDialog();

        Assert.False(dialog.OkButton.IsEnabled);
        dialog.NameBox.Text = "交换机日志";
        Assert.False(dialog.OkButton.IsEnabled); // 正文还空着
        dialog.BodyBox.Text = "interface Gi0/1 is down";
        Assert.True(dialog.OkButton.IsEnabled);
        Assert.Equal("交换机日志", dialog.DocName);
        dialog.Close();
    });

    [Fact]
    public void ProxyDialogDefaultsToJumpKind() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new ProxyDialog(null);

        Assert.Equal("新建代理设置", dialog.Title);
        Assert.Equal("active", dialog.JumpButton.Tag);
        Assert.Equal(Visibility.Visible, dialog.JumpPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, dialog.SocketPanel.Visibility);
        dialog.Close();
    });

    [Fact]
    public void ForwardDialogDefaultsToLocalForward() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new ForwardDialog(null);

        Assert.Equal("新建转发规则", dialog.Title);
        Assert.Equal("127.0.0.1", dialog.ListenHostBox.Text);
        // 一台 SSH 设备都没有时要给出去加设备的提示,而不是空白按钮。
        Assert.False(string.IsNullOrWhiteSpace(dialog.DeviceButton.Content?.ToString()));
        dialog.Close();
    });

    [Fact]
    public void KnowledgeWindowLandsOnListInsteadOfBlankShell() => OnUi(() =>
    {
        EnsureTheme();
        var window = new KnowledgeWindow(new Settings());

        // 空库也得有那句「还没有资料」;有资料就得有行。两种都要求列表非空。
        Assert.Contains("份资料", window.StatusText.Text);
        Assert.True(window.DocList.Children.Count > 0);
        window.Close();
    });

    [Fact]
    public void RemoteKeyDialogShowsBuiltinsAndEmptyCustomState() => OnUi(() =>
    {
        EnsureTheme();
        var dialog = new RemoteKeyDialog();

        // 内置几条 + 空状态那一行:打开就有东西看,不是一片空白。
        Assert.Equal(RemoteKeys.Builtins.Count + 1, dialog.RowHost.Children.Count);
        dialog.Close();
    });
}
