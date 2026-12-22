using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;

namespace TalosDesk.Tests;

/// <summary>测试进程用的 Application:只装主题资源/样式,不建主窗口。</summary>
public partial class HeadlessApp : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);
}

/// <summary>
/// HeadlessUnitTestSession 的入口类型:文档约定会话从该类型的
/// <see cref="BuildAvaloniaApp"/> 拿 AppBuilder。
/// </summary>
public static class HeadlessEntry
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessApp>()
            .UseHeadless(new Avalonia.Headless.AvaloniaHeadlessPlatformOptions
            {
                // 关闭 headless 的空绘制实现,改用 Skia:渲染测试能拿到真实像素。
                UseHeadlessDrawing = false,
            })
            .UseSkia()
            .WithInterFont();
}
