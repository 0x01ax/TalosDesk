using System.Security.Cryptography;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>验证码模式的长期设置:长期验证码与模式选择由平台凭据保护器加密落盘,短期验证码永不落盘。</summary>
public static class TalosVerifyStore
{
    private static readonly object Gate = new();
    public const string FileName = "taloslink-verify.dat";

    public static (bool LongTerm, string Code) Load()
    {
        try
        {
            if (PlatformServices.Secrets is not { } secrets || PlatformServices.Paths?.DataDirectory is not { } root) return (false, "");
            var path = Path.Combine(root, FileName);
            if (!File.Exists(path)) return (false, "");
            var text = secrets.Unprotect(File.ReadAllText(path));
            var parts = text.Split('\n', 2);
            if (parts.Length != 2) return (false, "");
            var code = TalosVerifyCode.Normalize(parts[1].Trim());
            if (!TalosVerifyCode.IsValid(code)) return (false, "");
            return (parts[0].Trim() == "L", code);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or InvalidOperationException or FormatException)
        {
            AppLog.Write("读取 TalosLink 验证码设置失败: " + ex.Message);
            return (false, "");
        }
    }

    public static void Save(bool longTerm, string code)
    {
        var normalized = TalosVerifyCode.Normalize(code);
        if (!TalosVerifyCode.IsValid(normalized)) return;
        lock (Gate)
        {
            var secrets = PlatformServices.Secrets ?? throw new InvalidOperationException("设备凭据保护器未注册");
            var root = PlatformServices.Paths?.DataDirectory ?? throw new InvalidOperationException("应用数据目录未注册");
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, FileName);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, secrets.Protect((longTerm ? "L" : "S") + "\n" + normalized));
            File.Move(temp, path, overwrite: true);
        }
    }
}
