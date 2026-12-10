using System.Windows;
using TalosDesk.Chrome;

namespace TalosDesk.Views;

/// <summary>点 × 之后选了哪一条。</summary>
public enum CloseChoice
{
    /// <summary>不关了。</summary>
    Cancel,

    /// <summary>收进状态栏图标,进程和会话都留着。</summary>
    Tray,

    /// <summary>退出:关掉所有会话、隧道。</summary>
    Exit,
}

/// <summary>
/// 点 × 时问一句:退出,还是收进状态栏图标?
///
/// 【为什么把这句话问在关上】
/// 主窗口经常只是「留着后面还要用」,真正在用的是分离出去的会话窗口。
/// 一按 × 就把整棵会话树拆掉太狠;可反过来「× 一律只是收起」又让
/// 想退出的人找不到出口。问一次,两条路都在明面上。
/// </summary>
public partial class ClosePrompt : Window
{
    public CloseChoice Choice { get; private set; }

    // internal 是给测试留的缝:唯一的入口是 Ask()。
    internal ClosePrompt()
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        BodyText.Text =
            $"退出会关掉全部会话、隧道和文件传输;" +
            $"收起到状态栏图标则让它们继续在后台跑,桌面上只留分离出去的会话窗口。";

        // 焦点先落在「收起」上:回车=继续干活,想退出得专门去点。
        Loaded += (_, _) => TrayButton.Focus();
    }

    private void OnExit(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.Exit;
        DialogResult = true;
    }

    private void OnTray(object sender, RoutedEventArgs e)
    {
        Choice = CloseChoice.Tray;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>弹出并返回选择;关掉对话框(或按 Esc)算取消。</summary>
    public static CloseChoice Ask(Window? owner)
    {
        var dialog = new ClosePrompt { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Choice : CloseChoice.Cancel;
    }
}
