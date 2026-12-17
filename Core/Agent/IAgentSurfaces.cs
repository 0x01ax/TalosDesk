namespace TalosDesk.Agent;

/// <summary>
/// 智能体要用的终端能力。两套壳的 TerminalPane 各自实现同一份契约,
/// 工具层于是只写一次、放进 Core 给两个壳共用 —— 不必把工具逻辑复制两份。
/// </summary>
public interface IAgentTerminal
{
    /// <summary>最近一次收到远端输出的时刻(判「沉默」收尾用)。</summary>
    DateTime LastOutputUtc { get; }

    /// <summary>一段终端明文输出。实现方把终端控件的同名事件转发过来即可。</summary>
    event Action<string>? TextWritten;

    /// <summary>写入终端(等同键盘打字,不走本地回显)。</summary>
    void Send(string text);

    /// <summary>读屏幕最后若干行。</summary>
    string ScreenText(int lines);
}

/// <summary>截图结果:Png 字节 + 实际尺寸 + 相对原始画面的缩放比例(1 = 未缩放)。</summary>
public sealed record AgentShot(byte[] Png, int Width, int Height, double Scale);

/// <summary>
/// 智能体要用的远程画面能力(RDP/VNC)。UI 线程调度也由实现方提供,
/// 工具层就不必依赖任何一套 GUI 框架的 Dispatcher。
/// </summary>
public interface IAgentRemote
{
    bool IsAlive { get; }

    (int Width, int Height) ScreenSize { get; }

    /// <summary>在 UI 线程同步执行(截屏/合成输入事件都必须在 UI 线程)。</summary>
    void RunOnUi(Action action);

    /// <summary>同 RunOnUi,带返回值。</summary>
    T RunOnUi<T>(Func<T> func);

    /// <summary>把一批输入事件排到 UI 线程执行,完成即返回。</summary>
    Task RunOnUiAsync(Action action);

    /// <summary>同 RunOnUiAsync,带返回值。</summary>
    Task<T> RunOnUiAsync<T>(Func<T> func);

    /// <summary>
    /// 截一张 PNG;宽超过 maxWidth 时由实现方等比缩小(省视觉模型的 token)。
    /// 画面还没就绪时返回 null。必须在 UI 线程调用(见 RunOnUi)。
    /// </summary>
    AgentShot? CaptureShot(int maxWidth);

    bool AgentPointer(int x, int y, int buttons);

    bool AgentKey(bool down, int keysym);

    bool AgentWheel(int x, int y, int delta);
}
