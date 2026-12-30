using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace TalosDesk.PlatformSupport;

/// <summary>服务侧本机管道的访问控制：SYSTEM/管理员完全控制，已登录用户可读写（工作进程以会话用户身份连接）。</summary>
internal static class TalosPipeAcl
{
    public static PipeSecurity Create()
    {
        var security = new PipeSecurity();
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        security.AddAccessRule(new PipeAccessRule(system, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(admins, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(users, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }
}
