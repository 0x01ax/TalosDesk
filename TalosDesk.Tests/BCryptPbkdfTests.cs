using System.Diagnostics;
using System.IO;
using System.Text;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// bcrypt_pbkdf 与带口令的 OpenSSH 新格式私钥。
///
/// 两层验证:
/// 1. KDF 标准向量 —— 对着 Python bcrypt 库(同一算法的独立实现)逐字节比,
///    覆盖 48/32/47/1/64 字节输出(stride 交错的不同分支)与不同轮数;
/// 2. 端到端 —— 用本机 ssh-keygen 现生成带口令的 ed25519/rsa 密钥,
///    读得出、签得了、错口令报得对。没有 ssh-keygen 时第 2 组空转。
/// </summary>
public class BCryptPbkdfTests
{
    [Theory]
    // password/salt 的已知向量,来自 bcrypt.kdf(..., ignore_few_rounds=True)
    [InlineData("password", "salt", 48, 4,
        "5ba4bfc60c7ac272931458407f4c1c4936ea356c55125c5a279b791d65bf9842d49d7e1b572a9052715ebfa9421e7e94")]
    [InlineData("password", "salt", 32, 16,
        "c3d7ec5f693f16055b6d2f0af904795f79a924bbeb6fbdb805e82409d56d1e63")]
    [InlineData("password", "salt", 47, 8,
        "e1367ec5151a33faac4cc1c144cd23fa15d5548493ecc99b9b5d9c0d3b27bec76227ea66088b849b20ab7aa4780102")]
    [InlineData("password", "salt", 1, 4, "5b")]
    [InlineData("password", "salt", 64, 4,
        "5ba4bfc60c7ac272931458407f4c1c4936ea356c55125c5a279b791d65bf9842d49d7e1b572a9052715ebfa9421e7e949d8f8f19be3284732af1ba28341dd9bf")]
    // 65 字节 = 3 块(stride=3、amt=22、最后一块只取 21 字节),把多块并行的交错放置也钉住
    [InlineData("password", "salt", 65, 4,
        "5ba4e7bfc6120c7a55c2723b9314b85840067f4cb91c499436ea92356c3055121b5c5a17279bfe791dad65bfeb984202d49ddd7e1b98572aef9052f3715e1abfa9")]
    [InlineData("密码", "0123456789abcdef", 48, 16,
        "57580715a6049957f34c0090e8e296a1ebe5c62c01808b195f873b4bf09fb7181b8bf90bd3b5620b52cf022afa718057")]
    public void DeriveMatchesKnownVectors(string password, string salt, int keylen, int rounds, string expectedHex)
    {
        var derived = BCryptPbkdf.Derive(Encoding.UTF8.GetBytes(password), Encoding.UTF8.GetBytes(salt), keylen, rounds);
        Assert.Equal(expectedHex, Convert.ToHexString(derived).ToLowerInvariant());
    }

    [Fact]
    public void DeriveRejectsBadParameters()
    {
        var pass = Encoding.UTF8.GetBytes("x");
        var salt = Encoding.UTF8.GetBytes("y");
        Assert.Throws<ArgumentException>(() => BCryptPbkdf.Derive(pass, salt, 48, 0));
        Assert.Throws<ArgumentException>(() => BCryptPbkdf.Derive(pass, salt, 0, 4));
        Assert.Throws<ArgumentException>(() => BCryptPbkdf.Derive(Array.Empty<byte>(), salt, 48, 4));
        Assert.Throws<ArgumentException>(() => BCryptPbkdf.Derive(pass, Array.Empty<byte>(), 48, 4));
    }

    // ---- RSA 参数补零 ----

    [Fact]
    public void RsaParametersPaddedToCngLengths()
    {
        // 按最小长度输出时,随机大数偶尔会短一个字节(最高字节恰好是 0)。
        // CNG 只认死长度,不补零就是千分之几的私钥随机加载失败。
        var shortD = System.Numerics.BigInteger.One << 2032;    // 255 字节
        var padded = SshPrivateKey.PadRsa(shortD, 256);
        Assert.Equal(256, padded.Length);
        Assert.Equal((byte)0x00, padded[0]);
        Assert.Equal((byte)0x01, padded[1]);                     // 原值右对齐,只补前面

        var full = SshPrivateKey.PadRsa(System.Numerics.BigInteger.One << 2040, 256);
        Assert.Equal(256, full.Length);
        Assert.Equal((byte)0x01, full[0]);                       // 本来就够长的不动
    }

    // ---- 端到端:ssh-keygen 现生成的加密私钥 ----

    private const string Passphrase = "talos-口令-123";

    /// <summary>生成一把带口令的 OpenSSH 新格式私钥,返回路径;没有 ssh-keygen 时返回 null。</summary>
    private static string? GenerateKey(string type)
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-tests", $"key-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "id_" + type);

        try
        {
            var info = new ProcessStartInfo
            {
                FileName = "ssh-keygen",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(type);
            info.ArgumentList.Add("-N");
            info.ArgumentList.Add(Passphrase);
            info.ArgumentList.Add("-C");
            info.ArgumentList.Add("talos-test");
            info.ArgumentList.Add("-f");
            info.ArgumentList.Add(path);
            if (type == "rsa")
            {
                info.ArgumentList.Add("-b");
                info.ArgumentList.Add("2048");
            }

            using var process = Process.Start(info);
            if (process is null)
                return null;
            process.WaitForExit(30000);
            return process.ExitCode == 0 && File.Exists(path) ? path : null;
        }
        catch (Exception)
        {
            return null;   // 机器上没有 ssh-keygen:空转
        }
    }

    [Theory]
    [InlineData("ed25519")]
    [InlineData("rsa")]
    [InlineData("ecdsa")]
    public void EncryptedOpenSshKeyLoadsWithPassphrase(string type)
    {
        var path = GenerateKey(type);
        if (path is null)
            return;

        try
        {
            var key = SshPrivateKey.Load(path, Passphrase);
            Assert.True(key.Algorithm.Length > 0);
            Assert.True(key.PublicBlob.Length > 0);

            // 签一段数据:能签出来才说明私钥材料真的解对了,不只是校验值碰巧相等。
            var signature = key.Sign(Encoding.UTF8.GetBytes("talos-bcrypt-pbkdf-probe"));
            Assert.True(signature.Length > 0);

            // 同一把钥匙的无密码副本(ssh-keygen -p 去掉口令)应当给出同样的公钥 blob。
            var info = new ProcessStartInfo
            {
                FileName = "ssh-keygen",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            info.ArgumentList.Add("-p");
            info.ArgumentList.Add("-P");
            info.ArgumentList.Add(Passphrase);
            info.ArgumentList.Add("-N");
            info.ArgumentList.Add("");
            info.ArgumentList.Add("-f");
            info.ArgumentList.Add(path);
            using (var process = Process.Start(info))
            {
                process!.WaitForExit(30000);
                Assert.Equal(0, process.ExitCode);
            }

            var plain = SshPrivateKey.Load(path, "");
            Assert.Equal(plain.PublicBlob, key.PublicBlob);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (Exception) { }
        }
    }

    [Fact]
    public void WrongPassphraseIsReportedClearly()
    {
        var path = GenerateKey("ed25519");
        if (path is null)
            return;

        try
        {
            var ex = Assert.Throws<SshException>(() => SshPrivateKey.Load(path, "不对的口令"));
            Assert.Contains("密码不对", ex.Message);

            var missing = Assert.Throws<SshException>(() => SshPrivateKey.Load(path, ""));
            Assert.Contains("请填私钥密码", missing.Message);
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (Exception) { }
        }
    }
}