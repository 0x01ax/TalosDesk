using System.Runtime.InteropServices;
using System.Text;

namespace RdpCheck;

/// <summary>
/// 从 TalosDesk 设备清单里读出某台设备的账号密码(DPAPI 解密,仅当前用户可用)。
///
/// 存在的意义:探针连真机需要密码,而设备清单里已经存了一份加密的。
/// 用法: rdpcheck --showpass &lt;host&gt;
/// </summary>
internal static class StoredCredential
{
    public static bool TryGet(string host, out string user, out string password)
    {
        user = "";
        password = "";
        try
        {
            var path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "TalosDesk", "devices.json");
            if (!File.Exists(path))
                return false;

            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var deviceHost = element.TryGetProperty("Host", out var h) ? h.GetString() ?? "" : "";
                if (!string.Equals(deviceHost, host, StringComparison.OrdinalIgnoreCase))
                    continue;

                user = element.TryGetProperty("User", out var u) ? u.GetString() ?? "" : "";
                var cipher = element.TryGetProperty("PasswordCipher", out var c) ? c.GetString() : null;
                if (string.IsNullOrEmpty(cipher))
                    return false;

                password = Unprotect(cipher);
                return true;
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"读取设备清单失败: {ex.Message}");
        }

        return false;
    }

    private static string Unprotect(string cipher)
    {
        var data = Convert.FromBase64String(cipher);
        var blob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, blob.pbData, data.Length);
        try
        {
            if (!CryptUnprotectData(ref blob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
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
            Marshal.FreeHGlobal(blob.pbData);
        }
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
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
