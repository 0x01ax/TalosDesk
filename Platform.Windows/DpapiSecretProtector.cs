using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>DPAPI 的薄封装:crypt32 直接调,省掉一个额外依赖。</summary>
internal sealed class DpapiSecretProtector : ISecretProtector
{
    private const int UiForbidden = 0x1;
    private const int LocalMachine = 0x4;
    private readonly int _protectFlags;

    public DpapiSecretProtector() : this(false) { }

    /// <summary>machineScope=true 供系统服务使用:数据位于 ProgramData,同机服务重启后仍可解密;普通用户数据保持用户作用域。</summary>
    public DpapiSecretProtector(bool machineScope)
    {
        _protectFlags = UiForbidden | (machineScope ? LocalMachine : 0);
    }

    public string Protect(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var input = ToBlob(data);
        try
        {
            if (!CryptProtectData(ref input, "TalosDesk", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, _protectFlags, out var output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                return Convert.ToBase64String(FromBlob(output));
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }

    public string Unprotect(string cipher)
    {
        var data = Convert.FromBase64String(cipher);
        var input = ToBlob(data);
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                return Encoding.UTF8.GetString(FromBlob(output));
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }

    private static DataBlob ToBlob(byte[] data)
    {
        var blob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, blob.pbData, data.Length);
        return blob;
    }

    private static byte[] FromBlob(DataBlob blob)
    {
        var result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, blob.cbData);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
