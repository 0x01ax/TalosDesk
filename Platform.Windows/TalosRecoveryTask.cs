using System.Text;
using System.Xml.Linq;

namespace TalosDesk.PlatformSupport;

/// <summary>任务只运行系统目录的 PowerShell，恢复代码存于受保护的任务定义中，不加载便携版程序。</summary>
internal static class TalosRecoveryTask
{
    internal static string Command => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
        "WindowsPowerShell", "v1.0", "powershell.exe");

    internal static string Arguments(string sid)
    {
        _ = new System.Security.Principal.SecurityIdentifier(sid);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Add-Type -TypeDefinition @'
            using System;
            using System.Collections.Generic;
            using System.Runtime.InteropServices;
            using System.Security.Principal;
            public static class TalosRecovery {
                [StructLayout(LayoutKind.Sequential)]
                struct Session { public int Id; public IntPtr Name; public int State; }
                [DllImport("wtsapi32.dll", EntryPoint="WTSEnumerateSessionsW")]
                static extern bool Enumerate(IntPtr server, int reserved, int version, out IntPtr list, out int count);
                [DllImport("wtsapi32.dll", EntryPoint="WTSQuerySessionInformationW")]
                static extern bool Query(IntPtr server, int id, int kind, out IntPtr value, out int bytes);
                [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr value);
                static string Text(int id, int kind) {
                    IntPtr p; int bytes;
                    if (!Query(IntPtr.Zero, id, kind, out p, out bytes) || p == IntPtr.Zero) return "";
                    try { return Marshal.PtrToStringUni(p) ?? ""; }
                    finally { WTSFreeMemory(p); }
                }
                public static int[] Targets(string sid) {
                    var result = new List<int>(); IntPtr list; int count;
                    if (!Enumerate(IntPtr.Zero, 0, 1, out list, out count)) return result.ToArray();
                    try {
                        int size = Marshal.SizeOf(typeof(Session));
                        for (int i=0; i<count; i++) {
                            var session = (Session)Marshal.PtrToStructure(IntPtr.Add(list, i*size), typeof(Session));
                            if (session.Id <= 0 || session.State != 4) continue;
                            string user = Text(session.Id, 5), domain = Text(session.Id, 7);
                            if (user.Length == 0) continue;
                            try {
                                var account = new NTAccount(domain, user);
                                if (((SecurityIdentifier)account.Translate(typeof(SecurityIdentifier))).Value == sid)
                                    result.Add(session.Id);
                            } catch (IdentityNotMappedException) { }
                        }
                    } finally { WTSFreeMemory(list); }
                    return result.ToArray();
                }
            }
            '@
            $failed = $false
            $tscon = [IO.Path]::Combine([Environment]::GetFolderPath('System'), 'tscon.exe')
            foreach ($session in [TalosRecovery]::Targets('{{sid}}')) {
                & $tscon $session /dest:console
                if ($LASTEXITCODE -ne 0) { $failed = $true }
            }
            if ($failed) { exit 1 }
            """;
        return "-NoLogo -NoProfile -NonInteractive -EncodedCommand " +
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    internal static bool Matches(string xml, string sid)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var principal = doc.Root?.Element(ns + "Principals")?.Element(ns + "Principal");
            var actions = doc.Root?.Element(ns + "Actions")?.Elements().ToArray();
            var settings = doc.Root?.Element(ns + "Settings");
            return principal?.Element(ns + "UserId")?.Value == sid
                && principal.Element(ns + "LogonType")?.Value == "S4U"
                && principal.Element(ns + "RunLevel")?.Value == "HighestAvailable"
                && actions is { Length: 1 } && actions[0].Name == ns + "Exec"
                && doc.Root?.Element(ns + "Triggers") is { HasElements: false }
                && settings?.Element(ns + "Enabled")?.Value == "true"
                && settings.Element(ns + "AllowStartOnDemand")?.Value == "true"
                && string.Equals(actions[0].Element(ns + "Command")?.Value, Command, StringComparison.OrdinalIgnoreCase)
                && string.Equals(actions[0].Element(ns + "WorkingDirectory")?.Value,
                    Environment.GetFolderPath(Environment.SpecialFolder.System), StringComparison.OrdinalIgnoreCase)
                && actions[0].Element(ns + "Arguments")?.Value == Arguments(sid);
        }
        catch (System.Xml.XmlException) { return false; }
    }
}
