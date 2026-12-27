using TalosDesk;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>工具页注册表:双向映射往返、Sftp 与未知项的兜底语义。</summary>
public class ToolCatalogTests
{
    [Fact]
    public void EverySectionRoundTripsThroughKind()
    {
        foreach (var entry in ToolCatalog.All.Where(e => e.Section is not null))
        {
            Assert.Equal(entry.Kind, ToolCatalog.ToToolKind(entry.Section!.Value));
            Assert.Equal(entry.Section!.Value, ToolCatalog.ToVaultSection(entry.Kind));
        }
    }

    [Fact]
    public void SftpHasNoSectionAndFallsBackToLogs()
    {
        // Sftp 走独立视图,没有工作区分区 → 映射回 Logs,与旧 switch 行为一致。
        Assert.Null(ToolCatalog.All.Single(e => e.Kind == ToolKind.Sftp).Section);
        Assert.Equal(VaultSection.Logs, ToolCatalog.ToVaultSection(ToolKind.Sftp));
    }

    [Fact]
    public void LabelsComeFromTheSingleTable()
    {
        Assert.Equal("密钥", ToolCatalog.PageName(ToolKind.Keys));
        Assert.Equal("网络诊断", ToolCatalog.PageName(ToolKind.NetworkDiagnostics));
        Assert.Equal("文件传输", ToolCatalog.PageName(ToolKind.Sftp));
        Assert.Equal("运行日志", ToolCatalog.SectionTitle(VaultSection.Logs));
        Assert.Equal("网络诊断", ToolCatalog.SectionTitle(VaultSection.NetworkDiagnostics));
    }

    [Fact]
    public void TalosLinkIsNotAToolOrVaultSection()
    {
        Assert.DoesNotContain("TalosLink", Enum.GetNames<ToolKind>());
        Assert.DoesNotContain("TalosLink", Enum.GetNames<VaultSection>());
        Assert.DoesNotContain(ToolCatalog.All, e => e.Label.Contains("远控", StringComparison.Ordinal));
    }

    [Fact]
    public void LabelsAndIconsAreUniquePerKind()
    {
        // 每个工具种类只注册一次;图标键不重复(重复说明复制错了行)。
        Assert.Equal(ToolCatalog.All.Count, ToolCatalog.All.Select(e => e.Kind).Distinct().Count());
        Assert.Equal(ToolCatalog.All.Count, ToolCatalog.All.Select(e => e.IconKey).Distinct().Count());
    }
}
