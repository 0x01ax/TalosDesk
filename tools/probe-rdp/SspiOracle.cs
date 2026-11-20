using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.Rdp;

namespace RdpProbe;

/// <summary>
/// 本地 NTLM 对照台:用系统 SSPI 起一个真正的 NTLM 服务端(AcceptSecurityContext),
/// 让它收我们的 Type3,再让它解我们封的字节。
///
/// CredSSP 卡在公钥绑定上有三种完全不同的原因,在这里能一次分开:
/// ① Type3 写法不对(服务端连收都不收,远程表现为直接给 accept_completed 或断连);
/// ② 方向密钥选错(签名钥/密封钥、client-to-server/server-to-client 共四种组合);
/// ③ 密封的字节排法不对。
/// 全部实验都在本机内存里跑,一组一换上下文,互不污染,一轮一秒内出结论。
/// </summary>
internal static class SspiOracle
{
    private const int SecBufferToken = 2;
    private const int SecBufferData = 1;
    // ASC_REQ_* 的位值:机密性 0x10、完整性 0x00010000(0x1/0x2 是 DELEGATE/MUTUAL_AUTH,别拿错)。
    private const int ReqIntegrity = 0x00010000;
    private const int ReqConfidentiality = 0x00000010;
    // SEC_WINNT_AUTH_IDENTITY 的 Flags:ANSI=0x1、UNICODE=0x2(填成 1 会把 WCHAR* 当 ANSI 读)。
    private const int AuthIdentityUnicode = 0x00000002;
    private const int ContinueNeeded = 0x00090312;

    private static readonly IntPtr Null = IntPtr.Zero;

    /// <summary>一轮 Type3 写法实验的全部开关。</summary>
    private sealed record Config(
        string Label,
        bool MicFlag,
        bool Spn,
        bool MicFinalKey,
        NtlmKeyLayout Keys = NtlmKeyLayout.Derived);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecBuffer
    {
        public int cbBuffer;
        public int BufferType;
        public IntPtr pvBuffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecBufferDesc
    {
        public int ulVersion;
        public int cBuffers;
        public IntPtr pBuffers;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecHandle
    {
        public IntPtr Lower;
        public IntPtr Higher;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SecWinntAuthIdentityW
    {
        public IntPtr UserName;
        public int UserLength;
        public IntPtr Domain;
        public int DomainLength;
        public IntPtr Password;
        public int PasswordLength;
        public int Flags;
    }

    private static class Native
    {
        /// <summary>占位用:所有传 NULL 的指针参数。</summary>
        public struct NullPtr
        {
            public IntPtr Value;

            public static implicit operator NullPtr(IntPtr value) => new() { Value = value };
        }

        [DllImport("secur32.dll", CharSet = CharSet.Unicode, EntryPoint = "AcquireCredentialsHandleW", SetLastError = true)]
        public static extern int AcquireCredentialsHandleW(
            string? principal, string package, int credentialUse, NullPtr logonId,
            ref SecWinntAuthIdentityW authData, NullPtr getKeyFn, NullPtr getKeyArg,
            out SecHandle credential, out long expiry);

        [DllImport("secur32.dll", EntryPoint = "AcceptSecurityContext", SetLastError = true)]
        public static extern int AcceptNew(
            ref SecHandle credential, NullPtr context, ref SecBufferDesc input, int flags,
            int targetDataRep, out SecHandle newContext, ref SecBufferDesc output,
            out int attributes, out long expiry);

        [DllImport("secur32.dll", EntryPoint = "AcceptSecurityContext", SetLastError = true)]
        public static extern int AcceptContinue(
            ref SecHandle credential, ref SecHandle context, ref SecBufferDesc input, int flags,
            int targetDataRep, NullPtr newContext, ref SecBufferDesc output,
            out int attributes, out long expiry);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int DecryptMessage(ref SecHandle context, ref SecBufferDesc message,
            int sequenceNumber, out int qualityOfProtection);

        [DllImport("secur32.dll", EntryPoint = "DeleteSecurityContext", SetLastError = true)]
        public static extern int FreeSecurityContext(ref SecHandle context);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int FreeCredentialsHandle(ref SecHandle credential);
    }

    public static int Run(string user, string password, string domain = "")
    {
        var identity = new SecWinntAuthIdentityW
        {
            UserName = Marshal.StringToHGlobalUni(user),
            UserLength = user.Length * 2,
            Domain = Marshal.StringToHGlobalUni(domain),
            DomainLength = domain.Length * 2,
            Password = Marshal.StringToHGlobalUni(password),
            PasswordLength = password.Length * 2,
            Flags = AuthIdentityUnicode,
        };

        var serverCred = default(SecHandle);
        var status = Native.AcquireCredentialsHandleW(null, "NTLM", 0x00000001, Null,
            ref identity, Null, Null, out serverCred, out _);
        Console.WriteLine($"入站凭据 0x{status:X8}");
        if (status != 0)
            return 1;

        try
        {
            PhaseA(user, domain, password, serverCred);
            PhaseB(user, domain, password, serverCred);
            return 0;
        }
        finally
        {
            Native.FreeCredentialsHandle(ref serverCred);
            Marshal.FreeHGlobal(identity.UserName);
            Marshal.FreeHGlobal(identity.Domain);
            Marshal.FreeHGlobal(identity.Password);
        }
    }

    /// <summary>阶段一:哪种 Type3 写法能被系统服务端收下(只验 AcceptSecurityContext)。</summary>
    private static void PhaseA(string user, string domain, string password, SecHandle serverCred)
    {
        Console.WriteLine("\n########## 阶段一:Type3 写法 ##########");

        Config[] matrix =
        [
            new("不追加 AV 对", false, false, false),
            new("SPN + Flags,MIC 用会话基钥", true, true, false),
            new("SPN + Flags,MIC 用最终密钥", true, true, true),
            new("只 Flags,MIC 用最终密钥", true, false, true),
            new("只 SPN,MIC 用最终密钥", false, true, true),
        ];

        foreach (var config in matrix)
        {
            var code = Handshake(user, domain, password, serverCred, config, out var ours, out var ctx);
            if (code == 0)
            {
                Console.WriteLine($"{config.Label} → 0x{code:X8}(收下)最终密钥 {Convert.ToHexString(ours.SessionKey)}");
                Native.FreeSecurityContext(ref ctx);
            }
            else
            {
                Console.WriteLine($"{config.Label} → 0x{code:X8}{Describe(code)}");
            }
        }
    }

    /// <summary>
    /// 阶段二:生产路径自检。让 RdpNtlm 按自己的默认派生封一段字节,直接交给系统服务端去解 ——
    /// 不自封自解、也不用探针覆盖密钥,过了才说明我们的密封 Windows 真的认。
    /// 顺带把「照文档字面读 HMAC」放在同一张桌子上跑一遍,两种取法的结果一次看清。
    ///
    /// 上一轮在这里做的一百组钥匙穷举已经作废:每组都 ProbeSetSendKeys 覆盖发送密钥,
    /// 等于把生产派生本身遮住了,失败码全是同一个也就不足为奇。
    /// </summary>
    private static void PhaseB(string user, string domain, string password, SecHandle serverCred)
    {
        Console.WriteLine("\n########## 阶段二:生产密封自检 ##########");

        NtlmKeyLayout[] layouts = [NtlmKeyLayout.Derived, NtlmKeyLayout.HmacMagics];
        var plaintext = Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef");

        foreach (var layout in layouts)
        {
            var config = new Config("SPN + Flags", true, true, true, layout);
            var code = Handshake(user, domain, password, serverCred, config, out var ours, out var ctx);
            if (code != 0)
            {
                Console.WriteLine($"{layout}:Type3 就被拒 0x{code:X8}{Describe(code)}");
                continue;
            }

            var sealedByUs = ours.Seal(plaintext);
            // Build 把明文复制进非托管缓冲区,DecryptMessage 解在那份副本上,
            // 所以要比的是解密后重新取回来的那一块,不是 sealedByUs 里的原样。
            var message = Build([(SecBufferToken, sealedByUs[..16]), (SecBufferData, sealedByUs[16..])]);
            var decrypt = Native.DecryptMessage(ref ctx, ref message, 0, out _);
            var back = Take(message, 1);
            var ok = decrypt == 0 && plaintext.SequenceEqual(back);
            Console.WriteLine($"{layout}:密封 {sealedByUs.Length} 字节 签名 {Convert.ToHexString(sealedByUs[..16])} " +
                              $"→ 服务端 0x{decrypt:X8}{Describe(decrypt)}" +
                              (ok ? " ★ Windows 认我们的密封" : $" 明文对不上 {Convert.ToHexString(back)}"));

            Native.FreeSecurityContext(ref ctx);
        }
    }

    /// <summary>跑一遍握手,返回 AcceptSecurityContext 对 Type3 的判定码;为 0 时上下文可用。</summary>
    private static int Handshake(string user, string domain, string password, SecHandle serverCred,
        Config config, out RdpNtlm ours, out SecHandle context)
    {
        ours = new RdpNtlm(user, domain, password, Environment.MachineName)
        {
            AppendMicFlag = config.MicFlag,
            AppendTargetName = config.Spn,
            ServicePrincipalName = config.Spn ? "TERMSRV/localhost" : null,
            MicWithFinalKey = config.MicFinalKey,
            Keys = config.Keys,
        };
        context = default;

        // 我们的 Type1 → 系统服务端出 Type2
        var type1out = Build([(SecBufferToken, new byte[4096])]);
        var inType1 = Build([(SecBufferToken, ours.CreateNegotiate())]);
        var code = Native.AcceptNew(ref serverCred, Null, ref inType1,
            ReqIntegrity | ReqConfidentiality, 0, out context, ref type1out, out _, out _);
        var serverType2 = Take(type1out, 0);
        if (code != ContinueNeeded)
            return code == 0 ? unchecked((int)0x80090FFF) : code;

        // 我们的 Type3 → 系统服务端确认
        var type3 = ours.CreateAuthenticate(serverType2);
        var type3out = Build([(SecBufferToken, new byte[4096])]);
        var inType3 = Build([(SecBufferToken, type3)]);
        return Native.AcceptContinue(ref serverCred, ref context, ref inType3,
            ReqIntegrity | ReqConfidentiality, 0, Null, ref type3out, out _, out _);
    }

    private static string Describe(int code) => code switch
    {
        0 => "(收下了)",
        unchecked((int)0x80090308) => "(SEC_E_INVALID_TOKEN)",
        unchecked((int)0x8009030C) => "(SEC_E_ILLEGAL_MESSAGE)",
        unchecked((int)0x8009030F) => "(SEC_E_MESSAGE_ALTERED)",
        unchecked((int)0x80090331) => "(SEC_E_ALGORITHM_MISMATCH)",
        unchecked((int)0xC000006A) => "(登录失败:用户名或密码不对)",
        _ => "",
    };

    // ---- 缓冲区描述符的手工装配(非托管内存,探针进程退出即回收) ----

    private static SecBufferDesc Build((int Type, byte[] Bytes)[] items)
    {
        var size = Marshal.SizeOf<SecBuffer>();
        var array = Marshal.AllocHGlobal(size * items.Length);
        for (var i = 0; i < items.Length; i++)
        {
            var data = Marshal.AllocHGlobal(Math.Max(1, items[i].Bytes.Length));
            if (items[i].Bytes.Length > 0)
                Marshal.Copy(items[i].Bytes, 0, data, items[i].Bytes.Length);

            var buffer = new SecBuffer
            {
                cbBuffer = items[i].Bytes.Length,
                BufferType = items[i].Type,
                pvBuffer = data,
            };
            Marshal.StructureToPtr(buffer, IntPtr.Add(array, i * size), false);
        }

        return new SecBufferDesc { ulVersion = 0, cBuffers = items.Length, pBuffers = array };
    }

    private static byte[] Take(SecBufferDesc desc, int index)
    {
        var buffer = Marshal.PtrToStructure<SecBuffer>(
            IntPtr.Add(desc.pBuffers, index * Marshal.SizeOf<SecBuffer>()));
        if (buffer.cbBuffer <= 0)
            return [];

        var data = new byte[buffer.cbBuffer];
        Marshal.Copy(buffer.pvBuffer, data, 0, buffer.cbBuffer);
        return data;
    }
}
