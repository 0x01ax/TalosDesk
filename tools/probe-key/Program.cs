using System.Diagnostics;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using TalosDesk.Ssh;

// 用 ssh-keygen 现生成多种私钥,再用我们自己的解析 + 签名,回验一遍公钥。
// 顺便确认 PublicBlob 与 ssh-keygen 写出来的 .pub 完全一致 —— 不一致的话服务端不认。
var dir = Path.Combine(Path.GetTempPath(), "talos-keyprobe-" + Guid.NewGuid().ToString("N")[..6]);
Directory.CreateDirectory(dir);

// name / ssh-keygen 参数 / 可选密码
var cases = new[]
{
    ("rsa2048", "-t rsa -b 2048", ""),
    ("ecdsa256", "-t ecdsa -b 256", ""),
    ("ed25519", "-t ed25519", ""),
    ("rsa-pem", "-t rsa -b 2048 -m PEM", ""),
    ("rsa-pem-enc", "-t rsa -b 2048 -m PEM", "secret"),
    ("rsa-pkcs8-enc", "-t rsa -b 2048 -m PKCS8", "secret"),
    ("ecdsa-pem", "-t ecdsa -b 256 -m PEM", ""),
    ("ed25519-pkcs8", "-t ed25519 -m PKCS8", ""),
};

var failures = 0;

foreach (var (name, keygenArgs, pass) in cases)
{
    var keyPath = Path.Combine(dir, name);
    var start = Process.Start(new ProcessStartInfo("ssh-keygen", $"{keygenArgs} -f \"{keyPath}\" -N \"{pass}\" -C probe -q")
    {
        RedirectStandardError = true,
        UseShellExecute = false,
    });
    start!.WaitForExit();
    if (!File.Exists(keyPath))
    {
        Console.WriteLine($"{name}: ssh-keygen 没产出 !!");
        failures++;
        continue;
    }

    var pubPath = keyPath + ".pub";
    var pubLine = File.ReadAllText(pubPath).Split(' ', StringSplitOptions.RemoveEmptyEntries);
    var expectedBlob = Convert.FromBase64String(pubLine[1]);
    var expectedAlg = pubLine[0];

    try
    {
        var key = SshPrivateKey.Load(keyPath, pass);
        var message = Encoding.UTF8.GetBytes("talos-key-test:" + name);

        var signatureBlob = key.Sign(message);
        var reader = new SshReader(signatureBlob);
        var algorithm = reader.Text();
        var inner = reader.String();

        var verified = algorithm == "ssh-ed25519"
            ? VerifyEd25519(expectedBlob, signatureBlob, message)
            : SshHostKey.Parse(expectedBlob).Verify(algorithm, inner, message);

        // ssh-rsa 的 .pub 里算法名是 ssh-rsa,但签名可以(也应该)用 rsa-sha2-256,只比公钥体。
        var blobOk = key.PublicBlob.SequenceEqual(expectedBlob);
        if (!verified || !blobOk)
            failures++;

        Console.WriteLine($"{name,-14} pub={expectedAlg,-22} alg={algorithm,-22} blob={blobOk} sign={verified}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.WriteLine($"{name,-14} 抛错 {ex.GetType().Name}: {ex.Message}");
    }
}

// 带密码的 OpenSSH 新格式现在走 bcrypt_pbkdf + aes256-ctr:带对口令要能读能签,
// 缺口令/错口令要报人话。
var encKey = Path.Combine(dir, "openssh-enc");
var encStart = Process.Start(new ProcessStartInfo("ssh-keygen", $"-t ed25519 -f \"{encKey}\" -N secret -C probe -q")
{
    RedirectStandardError = true,
    UseShellExecute = false,
});
encStart!.WaitForExit();

try
{
    var enc = SshPrivateKey.Load(encKey, "secret");
    var encPub = File.ReadAllText(encKey + ".pub").Split(' ', StringSplitOptions.RemoveEmptyEntries);
    var blobOk = enc.PublicBlob.SequenceEqual(Convert.FromBase64String(encPub[1]));
    var sigOk = enc.Sign(Encoding.UTF8.GetBytes("talos-key-test:openssh-enc")).Length > 0;
    if (!blobOk || !sigOk) failures++;
    Console.WriteLine($"{"openssh-enc+pass",-20} blob={blobOk} sign={sigOk}");
}
catch (Exception ex)
{
    failures++;
    Console.WriteLine($"{"openssh-enc+pass",-20} 抛错 {ex.GetType().Name}: {ex.Message}");
}

failures += ExpectFailure("openssh-enc+nopass", () => SshPrivateKey.Load(encKey, ""), "请填私钥密码");
failures += ExpectFailure("openssh-enc+wrongpass", () => SshPrivateKey.Load(encKey, "wrong"), "密码不对");

Directory.Delete(dir, recursive: true);
Console.WriteLine(failures == 0 ? "全部通过" : $"失败 {failures} 项");
return failures;

static int ExpectFailure(string name, Action action, string expectedFragment)
{
    try
    {
        action();
        Console.WriteLine($"{name,-20} 应该报错却成功了");
        return 1;
    }
    catch (SshException ex)
    {
        var ok = ex.Message.Contains(expectedFragment, StringComparison.Ordinal);
        Console.WriteLine($"{name,-20} 报错符合预期={ok} : {ex.Message}");
        return ok ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{name,-20} 报的不是 SshException: {ex.GetType().Name}");
        return 1;
    }
}

// ed25519 的公钥/签名要自己解:公钥 blob = string "ssh-ed25519" + string 32 字节。
static bool VerifyEd25519(byte[] pubBlob, byte[] signatureBlob, byte[] message)
{
    var pubReader = new SshReader(pubBlob);
    pubReader.Text();
    var pub = pubReader.String();

    var sigReader = new SshReader(signatureBlob);
    sigReader.Text();
    var signature = sigReader.String();

    var verifier = new Ed25519Signer();
    verifier.Init(false, new Ed25519PublicKeyParameters(pub, 0));
    verifier.BlockUpdate(message, 0, message.Length);
    return verifier.VerifySignature(signature);
}
