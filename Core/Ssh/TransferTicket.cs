using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Platform;

namespace TalosDesk.Ssh;

/// <summary>
/// 一次可续传传输的强校验 checkpoint。源和半成品都必须通过 SHA256 校验,
/// 且端点、用户、主机指纹和规范路径全部一致才允许继续。
/// </summary>
public sealed record TransferTicket(
    string Id,
    string Direction,
    EndpointIdentity Endpoint,
    string RemotePath,
    string LocalPath,
    string PartialPath,
    long SourceLength,
    string? SourceSha256,
    long Offset,
    string PartialSha256,
    DateTime UpdatedUtc)
{
    public const string Download = "download";
    public const string Upload = "upload";

    public string CacheKey =>
        $"{Direction.Length}:{Direction}|{Endpoint.CacheKey}|{RemotePath.Length}:{RemotePath}|{LocalPath.Length}:{LocalPath}";

    public bool Matches(string direction, EndpointIdentity endpoint, string remotePath, string localPath) =>
        string.Equals(Direction, direction, StringComparison.Ordinal) &&
        Endpoint == endpoint &&
        string.Equals(RemotePath, remotePath, StringComparison.Ordinal) &&
        string.Equals(LocalPath, localPath, StringComparison.Ordinal);
}

/// <summary>
/// ticket 存储。生产环境使用用户目录下的原子 JSON;测试可创建内存实例。
/// 存取失败只影响续传能力,不能把已经开始的正常传输变成失败。
/// </summary>
public sealed class TransferTicketStore
{
    private const int MaxTickets = 256;
    private readonly object _sync = new();
    private readonly string? _path;
    private Dictionary<string, TransferTicket> _tickets = new(StringComparer.Ordinal);
    private bool _loaded;

    public static TransferTicketStore Shared { get; } =
        new(Path.Combine(AppPaths.DataDirectory, "transfer-tickets.json"));

    private TransferTicketStore(string? path) => _path = path;

    internal static TransferTicketStore CreateInMemory() => new(null);

    public IReadOnlyCollection<TransferTicket> Tickets
    {
        get
        {
            lock (_sync)
            {
                Load();
                return _tickets.Values.ToArray();
            }
        }
    }

    public TransferTicket? Find(string direction, EndpointIdentity endpoint, string remotePath, string localPath)
    {
        var key = new TransferTicket(
            Guid.NewGuid().ToString("N"), direction, endpoint, remotePath, localPath, "",
            0, null, 0, "", DateTime.UtcNow).CacheKey;
        lock (_sync)
        {
            Load();
            return _tickets.TryGetValue(key, out var ticket) ? ticket : null;
        }
    }

    public void Put(TransferTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (!IsValid(ticket))
            return;

        lock (_sync)
        {
            Load();
            _tickets[ticket.CacheKey] = ticket;
            Trim();
            Save();
        }
    }

    public void Remove(TransferTicket ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        lock (_sync)
        {
            Load();
            if (_tickets.Remove(ticket.CacheKey))
                Save();
        }
    }

    private void Load()
    {
        if (_loaded)
            return;
        _loaded = true;
        if (_path is null || !File.Exists(_path))
            return;

        try
        {
            var loaded = JsonSerializer.Deserialize<List<TransferTicket>>(
                File.ReadAllText(_path), JsonOptions) ?? new List<TransferTicket>();
            foreach (var ticket in loaded)
            {
                if (IsValid(ticket))
                    _tickets[ticket.CacheKey] = ticket;
            }
            Trim();
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取 SFTP 续传 ticket 失败: {ex.Message}");
            _tickets = new Dictionary<string, TransferTicket>(StringComparer.Ordinal);
        }
    }

    private void Trim()
    {
        if (_tickets.Count <= MaxTickets)
            return;
        foreach (var key in _tickets.OrderBy(entry => entry.Value.UpdatedUtc).Take(_tickets.Count - MaxTickets)
                     .Select(entry => entry.Key).ToArray())
            _tickets.Remove(key);
    }

    private void Save()
    {
        if (_path is null)
            return;
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.WriteAllText(temp, JsonSerializer.Serialize(_tickets.Values.ToArray(), JsonOptions));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存 SFTP 续传 ticket 失败: {ex.Message}");
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception)
            {
            }
        }
    }

    private static bool IsValid(TransferTicket? ticket)
    {
        if (ticket is null || !Guid.TryParseExact(ticket.Id, "N", out _) ||
            ticket.Direction is not (TransferTicket.Download or TransferTicket.Upload) ||
            ticket.Endpoint is null || string.IsNullOrWhiteSpace(ticket.Endpoint.Host) ||
            ticket.Endpoint.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(ticket.Endpoint.User) ||
            string.IsNullOrWhiteSpace(ticket.Endpoint.HostKeyFingerprint) ||
            ticket.SourceLength < 0 || ticket.Offset is < 0 || ticket.Offset > ticket.SourceLength ||
            !IsSha256(ticket.PartialSha256) || (ticket.SourceSha256 is not null && !IsSha256(ticket.SourceSha256)))
            return false;

        try
        {
            if (string.IsNullOrWhiteSpace(ticket.RemotePath) || string.IsNullOrWhiteSpace(ticket.LocalPath) ||
                !string.Equals(SafePath.CanonicalRemotePath(ticket.RemotePath), ticket.RemotePath,
                    StringComparison.Ordinal) ||
                !Path.IsPathRooted(ticket.LocalPath) ||
                !string.Equals(Path.GetFullPath(ticket.LocalPath), ticket.LocalPath, StringComparison.Ordinal))
                return false;

            if (ticket.Direction == TransferTicket.Download)
                return string.Equals(ticket.PartialPath, ticket.LocalPath + ".talos-part", StringComparison.Ordinal);
            return string.Equals(ticket.PartialPath,
                SafePath.CombineRemote(RemoteParent(ticket.RemotePath), $".talos-resume-{ticket.Id}.part"),
                StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }

    private static string RemoteParent(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    private static bool IsSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };
}
