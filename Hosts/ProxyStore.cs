using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.Hosts;

/// <summary>连路的三种中间站。</summary>
public enum ProxyKind
{
    /// <summary>跳板机:先登到另一台 SSH 设备,再用它的 direct-tcpip 通道往目标拨。</summary>
    Jump,

    /// <summary>SOCKS5(RFC 1928)。只做 CONNECT,不接 UDP。</summary>
    Socks5,

    /// <summary>HTTP CONNECT 隧道。只做 CONNECT,没有普通 HTTP 请求转发。</summary>
    Http,
}

/// <summary>
/// 一份代理档:目标之前要经过什么。
///
/// 跳板机引用主机清单里的一台设备,所以它自己也能挂代理档 —— 链是递归出来的,
/// 不需要单独的「第几跳」字段。成环在录入时挡一次、建连前再按引用关系查一次。
/// </summary>
public sealed class ProxyRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public ProxyKind Kind { get; set; } = ProxyKind.Jump;

    /// <summary>Kind=Jump 时指向的设备 Id。</summary>
    public string DeviceId { get; set; } = "";

    /// <summary>SOCKS5 / HTTP 代理的地址。跳板机不用这个(地址在设备上)。</summary>
    public string Host { get; set; } = "";

    public int Port { get; set; } = 1080;
    public string User { get; set; } = "";

    /// <summary>DPAPI 加密后的口令,只有当前用户能解开。匿名代理留空。</summary>
    public string? PasswordCipher { get; set; }

    public string Note { get; set; } = "";

    [JsonIgnore]
    public string KindName => Kind switch
    {
        ProxyKind.Jump => "跳板机",
        ProxyKind.Socks5 => "SOCKS5",
        _ => "HTTP 代理",
    };

    [JsonIgnore]
    public int DefaultPort => Kind switch
    {
        ProxyKind.Socks5 => 1080,
        ProxyKind.Http => 8080,
        _ => 22,
    };

    /// <summary>卡片标题:优先用名字,没名字就退回类型名 + 地址。</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name)
        ? $"{KindName} {Endpoint}"
        : Name;

    /// <summary>跳板机引用的那台设备叫什么。设备被删了也要说清楚,否则用户只看到一条死链。</summary>
    [JsonIgnore]
    public string JumpDeviceName
    {
        get
        {
            if (Kind != ProxyKind.Jump)
                return "";
            if (string.IsNullOrWhiteSpace(DeviceId))
                return "(还没选跳板设备)";
            return DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == DeviceId)?.Name ?? "(跳板设备已删除)";
        }
    }

    /// <summary>这条路通向哪,卡片和详情页共用。</summary>
    [JsonIgnore]
    public string Endpoint => Kind switch
    {
        ProxyKind.Jump => JumpDeviceName,
        _ => string.IsNullOrWhiteSpace(Host) ? "(还没填地址)" : $"{Host}:{Port}",
    };

    /// <summary>选代理档的下拉里显示的那一行。</summary>
    [JsonIgnore]
    public string MenuLabel => $"{DisplayName} —— {KindName} {Endpoint}";

    public string? ReadPassword() => string.IsNullOrEmpty(PasswordCipher)
        ? null
        : SecretProtector.Unprotect(PasswordCipher);

    public void WritePassword(string password)
    {
        PasswordCipher = string.IsNullOrEmpty(password) ? null : SecretProtector.Protect(password);
    }

    public ProxyRecord Clone() => (ProxyRecord)MemberwiseClone();
}

/// <summary>代理档清单,落在 %APPDATA%\TalosDesk\proxies.json。</summary>
public sealed class ProxyStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<ProxyRecord> _proxies = new();

    public static ProxyStore Instance { get; } = new();

    public IReadOnlyList<ProxyRecord> Proxies => _proxies;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "proxies.json");

    public void Load()
    {
        _proxies.Clear();
        try
        {
            if (!File.Exists(FilePath))
                return;

            var list = JsonSerializer.Deserialize<List<ProxyRecord>>(File.ReadAllText(FilePath), JsonOptions);
            if (list is not null)
                _proxies.AddRange(list);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取代理档失败: {ex.Message}");
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_proxies, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存代理档失败: {ex.Message}");
        }
    }

    public ProxyRecord? Find(string? id) => string.IsNullOrWhiteSpace(id)
        ? null
        : _proxies.FirstOrDefault(p => p.Id == id);

    public void Upsert(ProxyRecord record)
    {
        var index = _proxies.FindIndex(p => p.Id == record.Id);
        if (index >= 0)
            _proxies[index] = record;
        else
            _proxies.Add(record);
        Save();
    }

    public void Remove(ProxyRecord record)
    {
        if (_proxies.RemoveAll(p => p.Id == record.Id) > 0)
            Save();
    }

    /// <summary>删掉一条代理档,同时把引用它的设备解绑,别留下指向空气的 ProxyId。</summary>
    public void RemoveAndDetach(ProxyRecord record)
    {
        _proxies.RemoveAll(p => p.Id == record.Id);

        var dirty = false;
        foreach (var device in DeviceStore.Instance.Devices)
        {
            if (device.ProxyId != record.Id)
                continue;
            device.ProxyId = "";
            dirty = true;
        }

        Save();
        if (dirty)
            DeviceStore.Instance.Save();
    }
}
