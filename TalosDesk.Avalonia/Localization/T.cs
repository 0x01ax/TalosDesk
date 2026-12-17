using Avalonia.Markup.Xaml;

namespace TalosDesk.Localization;

/// <summary>
/// XAML 里的翻译标记扩展:<c>Text="{loc:T '设置'}"</c>。
/// 中文模式原样返回,英文模式查表;类名就是 <c>T</c>,XAML 里直接写 <c>loc:T</c>。
/// </summary>
public sealed class T : MarkupExtension
{
    public T()
    {
    }

    public T(string key)
    {
        Key = key;
    }

    public string Key { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => Loc.T(Key);
}
