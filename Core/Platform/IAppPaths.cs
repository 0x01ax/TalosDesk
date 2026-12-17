namespace TalosDesk.Platform;

/// <summary>应用数据目录(配置、主机清单、续传票据等落盘位置)。</summary>
public interface IAppPaths
{
    /// <summary>可写的数据目录,不存在时由使用方按需创建。</summary>
    string DataDirectory { get; }
}
