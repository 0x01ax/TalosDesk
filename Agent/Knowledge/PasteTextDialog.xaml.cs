using System.Windows;
using TalosDesk.Chrome;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 粘贴文本入库的模态框:一个名称 + 一段多行文本。
/// 不用先存成文件 —— 故障记录、命令输出这类临时资料直接贴。
/// </summary>
public partial class PasteTextDialog : Window
{
    public string DocName => NameBox.Text.Trim();
    public string Body => BodyBox.Text;

    // internal 是给测试留的缝:唯一入口仍是 Ask(),外部代码走不进来;
    // 单测只构造不显示,验证 XAML 初始化期不会因为控件字段尚未就位而炸。
    internal PasteTextDialog()
    {
        InitializeComponent();
        ChromeHost.Apply(this);

        // 名称和正文都得有内容才放行「入库」。
        NameBox.TextChanged += (_, _) => UpdateOk();
        BodyBox.TextChanged += (_, _) => UpdateOk();
        UpdateOk();

        Loaded += (_, _) => NameBox.Focus();
    }

    private void UpdateOk() =>
        OkButton.IsEnabled = DocName.Length > 0 && !string.IsNullOrWhiteSpace(Body);

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;
    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>弹出并返回(名称, 正文);取消时返回 null。</summary>
    public static (string Name, string Text)? Ask(Window? owner)
    {
        var dialog = new PasteTextDialog { Owner = owner };
        return dialog.ShowDialog() == true ? (dialog.DocName, dialog.Body) : null;
    }
}
