namespace TalosDesk.TalosLink;

/// <summary>
/// 界面共用的 TalosLink 共享宿主：本地进程内 TalosServer 与系统服务代理（TalosServiceShare）都实现本接口。
/// 界面只负责展示与转发操作，不持有设备身份、监听端口、捕获或编码资源。
/// </summary>
public interface ITalosShareHost : IAsyncDisposable
{
    TalosQuality Quality { get; }
    string AssistCode { get; }
    string VerifyCode { get; }
    bool RotateVerifyOnUse { get; set; }
    int Port { get; }
    string Fingerprint { get; }
    bool Connected { get; }
    bool HasPeer { get; }
    bool AllowPublic { get; set; }
    TalosMode Mode { get; }
    bool IsClipboardEnabled { get; }
    bool RelayReady { get; }
    TalosDesktopStatus DesktopStatus { get; }
    TalosPerformance Performance { get; }
    string CodecFallbackReason { get; }
    TalosCodec ActiveCodec { get; }
    string EncoderBackend { get; }
    int TargetBitrate { get; }
    Action<string, int>? SetClipboardText { get; set; }
    Func<string?>? GetClipboardText { get; set; }
    event Action<string>? Status;
    event Action<TalosMode>? ModeChanged;
    event Action<string>? VerifyCodeChanged;
    event Action<bool>? RelayAvailabilityChanged;
    event Action<TalosPerformance>? PerformanceUpdated;
    event Action<TalosDesktopStatus>? DesktopStatusChanged;
    void SetVerifyCode(string code);
    void Downgrade();
    void Disconnect();
    void SetClipboardEnabled(bool enabled);
    bool IsClipboardAuthorized(int epoch);
}
