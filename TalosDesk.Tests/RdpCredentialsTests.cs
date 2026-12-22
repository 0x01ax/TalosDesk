using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>登录用户名拆分:DOMAIN\user 拆域,user@domain 保留 UPN,本地账户域为空。</summary>
public class RdpCredentialsTests
{
    [Fact]
    public void PlainUserHasEmptyDomain()
    {
        var credentials = RdpCredentials.Split("alice");

        Assert.Equal("alice", credentials.User);
        Assert.Equal("", credentials.Domain);
        Assert.Equal("alice", credentials.Display);
    }

    [Fact]
    public void DomainBackslashUserSplitsDomainAndUser()
    {
        var credentials = RdpCredentials.Split("CORP\\alice");

        Assert.Equal("alice", credentials.User);
        Assert.Equal("CORP", credentials.Domain);
        Assert.Equal("CORP\\alice", credentials.Display);
    }

    [Fact]
    public void UpnKeepsWholeNameAsUserAndEmptyDomain()
    {
        var credentials = RdpCredentials.Split("alice@corp.example");

        Assert.Equal("alice@corp.example", credentials.User);
        Assert.Equal("", credentials.Domain);
    }

    [Fact]
    public void WhitespaceAroundDomainAndUserIsTrimmed()
    {
        var credentials = RdpCredentials.Split("  CORP \\ alice  ");

        Assert.Equal("alice", credentials.User);
        Assert.Equal("CORP", credentials.Domain);
    }

    [Fact]
    public void NullOrBlankBecomesEmptyUser()
    {
        Assert.Equal(new RdpCredentials("", ""), RdpCredentials.Split(null));
        Assert.Equal(new RdpCredentials("", ""), RdpCredentials.Split("   "));
    }

    [Fact]
    public void ClientInfoWritesDomainLengthInTsInfoPacket()
    {
        // TS_SECURITY_HEADER(4) + codePage(4) + flags(4) 之后是 cbDomain(2,字节数)。
        var info = RdpClientInfo.Build("CORP", "alice", "pw");
        var domainLength = info[12] | (info[13] << 8);

        Assert.Equal("CORP".Length * 2, domainLength);
    }
}
