using TalosDesk.Platform;
using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>
/// 「怎么连这台机器」的完整描述。
///
/// 【为什么要有这个类型】
/// 终端会话和 SFTP 文件面板是**两条独立的连接**,但它们必须用**同一套凭据**:
/// 同一台机器、同一个用户、同一个密码/私钥、同一个代理设置。
///
/// 以前这些参数散在各个方法签名里,终端那边一份、SFTP 那边又一份 ——
/// 迟早有一处漏掉某个参数(最典型的就是私钥密码),结果就是
/// 「终端连上了,文件面板说认证失败」,而用户完全不知道为什么。
///
/// 所以把「连什么、怎么认证、走哪条路」收成一处,两边都用它。
/// </summary>
public sealed record SshOptions
{
    /// <summary>主机地址或名字。</summary>
    public required string Host { get; init; }

    /// <summary>端口。默认 22。</summary>
    public int Port { get; init; } = 22;

    /// <summary>登录用户名。</summary>
    public required string User { get; init; }

    /// <summary>账户密码,只用于账户认证。</summary>
    public string Password { get; init; } = "";

    /// <summary>私钥文件路径。解析或口令失败不会回退账户密码。</summary>
    public string? KeyPath { get; init; }

    /// <summary>私钥口令。与账户密码分离,默认不持久化。</summary>
    public string? KeyPassphrase { get; init; }

    /// <summary>兼容旧配置;主机密钥策略由 AutoAcceptHostKey 控制。</summary>
    public bool VerifyHostKey { get; init; } = true;

    /// <summary>默认自动接受首次密钥并自动替换变化密钥;关闭后走严格确认。</summary>
    public bool AutoAcceptHostKey { get; init; } = true;

    /// <summary>严格模式下 UI 连接提供指纹确认;Agent 等无 UI 路径保持 null。</summary>
    public Func<HostKeyVerification, bool>? HostKeyAcceptor { get; init; }

    /// <summary>连路要经过的代理设置。空就是直连。</summary>
    public ProxyRecord? Proxy { get; init; }

    /// <summary>
    /// 显式预期指纹。真机测试和非交互调用方可提前固定身份;为空时现查 KnownHosts。
    /// </summary>
    public string? KnownFingerprint { get; init; }

    /// <summary>
    /// 拿一份主机清单里的记录,凑成连接参数。
    ///
    /// 【密码从哪来】
    /// 密码不存明文在清单里 —— 清单里只有 KeyPath,密码是 DPAPI 加密后存在
    /// 密码库里的。所以这里要调用方把密码传进来(可能是当场问的,可能是解密出来的)。
    /// </summary>
    public static SshOptions FromDevice(DeviceRecord device, string password, string? keyPassphrase = null) => new()
    {
        Host = device.Host,
        Port = device.Port,
        User = device.User,
        Password = password,
        KeyPath = string.IsNullOrWhiteSpace(device.KeyPath) ? null : device.KeyPath,
        KeyPassphrase = keyPassphrase ?? DeviceStore.ReadKeyPassphrase(device),
        VerifyHostKey = device.VerifyHostKey,
        HostKeyAcceptor = PlatformServices.HostKeyAcceptor,
        Proxy = ProxyStore.Instance.Find(device.ProxyId),
    };

    /// <summary>
    /// 裸连接参数:不经过主机清单的调用方(真机测试等)用这个。
    /// 界面上的「快速连接」已经改成先落盘、再按 <see cref="FromDevice"/> 去连。
    /// </summary>
    public static SshOptions FromQuick(string host, int port, string user, string password) => new()
    {
        Host = host,
        Port = port,
        User = user,
        Password = password,
        HostKeyAcceptor = PlatformServices.HostKeyAcceptor,
    };

    /// <summary>
    /// 转成底层连接层认的那份。
    ///
    /// 【为什么要多这一层】
    /// <see cref="SshConnectOptions"/> 是协议层的参数(cols/rows/超时也在里面),
    /// 它跟界面无关。<see cref="SshOptions"/> 是「连哪台」的语义层。
    /// 两边分开,协议层改动就不会波及界面层,反之亦然。
    /// </summary>
    public SshConnectOptions ToConnectOptions(int cols = 80, int rows = 24, bool interactive = true) => new()
    {
        Host = Host,
        Port = Port,
        User = User,
        Password = Password,
        KeyPath = KeyPath,
        KeyPassphrase = KeyPassphrase,
        VerifyHostKey = VerifyHostKey,
        AutoAcceptHostKey = AutoAcceptHostKey,
        KnownFingerprint = KnownFingerprint ?? KnownHosts.Get(Host, Port),
        HostKeyAcceptor = interactive ? HostKeyAcceptor : null,
        Proxy = Proxy,
        Cols = cols,
        Rows = rows,
        KeepAlive = TimeSpan.FromSeconds(Math.Clamp(AppPreferences.Instance.SshKeepAliveSeconds, 0, 600)),
    };
}
