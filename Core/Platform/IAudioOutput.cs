namespace TalosDesk.Platform;

/// <summary>
/// 一块 PCM 播放流。实现方负责把数据按到达顺序播出去,并尽量快地返回:
/// 调用点在 RDP 读线程上,阻塞写会连带卡住画面与输入。
/// </summary>
public interface IAudioStream : IDisposable
{
    /// <summary>已写入但还没播完的字节数(估算值即可,用于流控/诊断)。</summary>
    int QueuedBytes { get; }

    /// <summary>
    /// 写入一段 PCM 数据。返回预估的播放延迟(毫秒,含设备缓冲与底层输出延迟);
    /// 数据被丢弃或设备不可用时返回 -1。
    /// </summary>
    int Write(byte[] buffer, int offset, int count);

    /// <summary>丢掉尚未播完的数据(格式切换或通道重置时调)。</summary>
    void Reset();
}

/// <summary>平台音频输出后端。rdpsnd 声音重定向经它把服务端送来的 PCM 播到本机。</summary>
public interface IAudioBackend
{
    /// <summary>本机是否有可用的音频输出。为 false 时协议层不启用 rdpsnd 通道。</summary>
    bool IsAvailable { get; }

    /// <summary>按指定 PCM 格式打开一条播放流;打不开返回 null(不影响会话其余部分)。</summary>
    IAudioStream? Open(int sampleRate, int channels, int bitsPerSample);
}
