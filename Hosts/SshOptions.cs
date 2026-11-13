using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>
/// 「怎么连这台机器」的完整描述。
///
/// 【为什么要有这个类型】
/// 终端会话和 SFTP 文件面板是**两条独立的连接**,但它们必须用**同一套凭据**:
/// 同一台机器、同一个用户、同一个口令/私钥、同一个代理档。
///
/// 以前这些参数散在各个方法签名里,终端那边一份、SFTP 那边又一份 ——
/// 迟早有一处漏掉某个参数(最典型的就是私钥口令),结果就是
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

    /// <summary>账户口令。私有密钥没口令时它也是私钥口令。</summary>
    public string Password { get; init; } = "";

    /// <summary>私钥文件路径。给了就先试公钥认证,失败再退回口令。</summary>
    public string? KeyPath { get; init; }

    /// <summary>为 false 时只记录指纹,不跟上次比对(设备重装后免得连不上)。</summary>
    public bool VerifyHostKey { get; init; } = true;

    /// <summary>连路要经过的代理档。空就是直连。</summary>
    public ProxyRecord? Proxy { get; init; }

    /// <summary>
    /// 这个目标上次记下的指纹。首次连接为空。
    ///
    /// 【为什么每次现查而不是存在 SshOptions 里】
    /// 指纹是「上次连上时」记的,可能比这份 options 新。
    /// 现查 KnownHosts 才能拿到最新的那份。
    /// </summary>
    public string? KnownFingerprint => KnownHosts.Get(Host, Port);

    /// <summary>
    /// 拿一份主机清单里的记录,凑成连接参数。
    ///
    /// 【口令从哪来】
    /// 口令不存明文在清单里 —— 清单里只有 KeyPath,口令是 DPAPI 加密后存在
    /// 密码库里的。所以这里要调用方把口令传进来(可能是当场问的,可能是解密出来的)。
    /// </summary>
    public static SshOptions FromDevice(DeviceRecord device, string password) => new()
    {
        Host = device.Host,
        Port = device.Port,
        User = device.User,
        Password = password,
        KeyPath = string.IsNullOrWhiteSpace(device.KeyPath) ? null : device.KeyPath,
        VerifyHostKey = device.VerifyHostKey,
        Proxy = ProxyStore.Instance.Find(device.ProxyId),
    };

    /// <summary>
    /// 临时主机(不在清单里)的连接参数。手动连接对话框用这个。
    /// </summary>
    public static SshOptions FromQuick(string host, int port, string user, string password) => new()
    {
        Host = host,
        Port = port,
        User = user,
        Password = password,
    };

    /// <summary>
    /// 转成底层连接层认的那份。
    ///
    /// 【为什么要多这一层】
    /// <see cref="SshConnectOptions"/> 是协议层的参数(cols/rows/超时也在里面),
    /// 它跟界面无关。<see cref="SshOptions"/> 是「连哪台」的语义层。
    /// 两边分开,协议层改动就不会波及界面层,反之亦然。
    /// </summary>
    public SshConnectOptions ToConnectOptions(int cols = 80, int rows = 24) => new()
    {
        Host = Host,
        Port = Port,
        User = User,
        Password = Password,
        KeyPath = KeyPath,
        // 同一个口令槽:私钥没口令时它是账户口令,有口令时它也是私钥口令。
        KeyPassphrase = Password,
        VerifyHostKey = VerifyHostKey,
        KnownFingerprint = KnownFingerprint,
        Proxy = Proxy,
        Cols = cols,
        Rows = rows,
    };
}
