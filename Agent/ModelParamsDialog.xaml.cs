using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using TalosDesk.Chrome;

namespace TalosDesk.Agent;

/// <summary>
/// 单个模型的容量参数编辑框:上下文窗口 + 最大输出。
/// 弹层里点模型行的 ✎ 打开,保存后写回 Settings.ModelParams 并立刻落盘。
///
/// 两格都允许留空:留空=用内置参考值(上下文)/ 交给接口默认(输出)。
/// 填了就必须是正整数,否则不放行、焦点落回那一格。
/// </summary>
public partial class ModelParamsDialog : Window
{
    /// <summary>用户确认后的上下文窗口;留空为 null。</summary>
    public int? ContextWindow { get; private set; }

    /// <summary>用户确认后的最大输出;留空为 null。</summary>
    public int? MaxOutputTokens { get; private set; }

    public ModelParamsDialog(
        string providerName, string model,
        int? savedContext, int? savedMaxOutput, int? knownContext)
    {
        InitializeComponent();
        ChromeHost.Apply(this);

        ModelText.Text = string.IsNullOrWhiteSpace(model) ? "(未命名模型)" : model;
        ProviderText.Text = providerName;

        // 只回填用户存过的覆盖值,内置参考值放在提示行,免得被误当成用户设定。
        if (savedContext is > 0)
            ContextBox.Text = savedContext.Value.ToString(CultureInfo.InvariantCulture);
        if (savedMaxOutput is > 0)
            MaxOutputBox.Text = savedMaxOutput.Value.ToString(CultureInfo.InvariantCulture);

        ContextHint.Text = knownContext is > 0
            ? $"内置参考:{knownContext.Value:N0} tokens(留空即用它)"
            : "内置无参考值,留空=不做上下文裁剪";

        Loaded += (_, _) => ContextBox.Focus();
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (!TryParse(ContextBox, out var ctx))
        {
            ContextBox.Focus();
            return;
        }

        if (!TryParse(MaxOutputBox, out var maxOut))
        {
            MaxOutputBox.Focus();
            return;
        }

        ContextWindow = ctx;
        MaxOutputTokens = maxOut;
        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>空格=null(用默认);否则必须是正整数,不合法回 false。</summary>
    private static bool TryParse(TextBox box, out int? value)
    {
        var text = box.Text.Trim();
        if (text.Length == 0)
        {
            value = null;
            return true;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            value = n;
            return true;
        }

        value = null;
        return false;
    }
}
