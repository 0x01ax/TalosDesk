namespace TalosDesk.Sessions;

/// <summary>
/// 终端会话。本机 ConPTY 和 SSH 都实现这一层,窗格只认接口,
/// 上层(标签、智能体工具)就不用关心字节是从管道来的还是从网络来的。
/// </summary>
public interface ITerminalSession : IDisposable
{
    /// <summary>会话输出,原始字节。可能在任意线程触发。</summary>
    event Action<byte[]>? Output;

    /// <summary>会话结束,参数为退出码。</summary>
    event Action<int>? Exited;

    /// <summary>本机进程号;远程会话为 0。</summary>
    int ProcessId { get; }

    bool IsAlive { get; }

    void Write(string text);

    void Write(byte[] data);

    void Resize(int cols, int rows);
}
