using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.Rdp;

namespace RdpProbe;

/// <summary>
/// NTLM 本地回环:让系统 SSPI 一边当客户端、一边当服务端,把认证在内存里走完,
/// 然后取「Windows 自己封出来的那段字节」当标准答案。
///
/// 为什么非得回环:上一轮对照台把签名钥×密封钥的一百种组合全试了一遍,
/// 服务端回的全是同一个 MESSAGE_ALTERED —— 钥匙怎么换都不影响结果,
/// 说明错的不是钥匙,是摘要的输入内容。手里没有标准答案就永远猜不下去。
///
/// 回环里客户端的角色是纯本地计算(不需要网络):Type2 是我们自己那个服务端给的。
/// 拿到了 Windows 的 Type1/Type2/Type3 和它封好的字节之后,再用我们知道的密码
/// 反解出客户端那一侧的会话密钥,逐字节看清:
///   ① Type3 里那 16 字节 MIC 究竟是用哪把钥匙算的;
///   ② 密封签名里那 8 字节摘要,是哪把钥匙、对什么内容、按什么顺序算出来的。
/// </summary>
internal static class SspiLoopback
{
    private const int SecBufferToken = 2;
    private const int SecBufferData = 1;
    // SSPI 的上下文请求标志(ISC_REQ_*/ASC_REQ_* 同一套数值)。
    // 这一组位值极易踩坑:0x1/0x2 是 DELEGACY/MUTUAL_AUTH,不是完整性/机密性;
    // 机密性是 0x10、完整性是 0x00010000。填错了 NTLM 客户端连 Type1 里的
    // NEGOTIATE_SEAL 都不会置,服务端随后直接回 ILLEGAL_MESSAGE。
    private const int ReqIntegrity = 0x00010000;
    private const int ReqConfidentiality = 0x00000010;
    private const int ReqReplayDetect = 0x00000004;
    private const int ReqSequenceDetect = 0x00000008;
    private const int ReqExtendedSessionSecurity = 0x00080000;
    private const int ReqAllocateMemory = 0x00000100;
    // SEC_WINNT_AUTH_IDENTITY 的 Flags:ANSI=0x1、UNICODE=0x2。这一位填错,
    // SSPI 会把 WCHAR* 当成 ANSI 字节串再逐字节拉宽,用户名直接乱掉。
    private const int AuthIdentityUnicode = 0x00000002;
    private const int CredInbound = 0x00000001;
    private const int CredOutbound = 0x00000002;
    private const int ContinueNeeded = 0x00090312;
    private const int CompleteAndContinue = 0x00090313;

    private static readonly IntPtr Null = IntPtr.Zero;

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
        public struct NullPtr
        {
            public IntPtr Value;

            public static implicit operator NullPtr(IntPtr value) => new() { Value = value };
        }

        [DllImport("secur32.dll", CharSet = CharSet.Unicode, EntryPoint = "AcquireCredentialsHandleW", SetLastError = true)]
        public static extern int AcquireCredentialsHandleW(
            string? principal, string package, int credentialUse, NullPtr logonId,
            IntPtr authData, NullPtr getKeyFn, NullPtr getKeyArg,
            out SecHandle credential, out long expiry);

        [DllImport("secur32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern int InitializeSecurityContextW(
            ref SecHandle credential, NullPtr context, string? targetName, int flags,
            int reserved1, int targetDataRep, NullPtr input, int reserved2,
            out SecHandle newContext, ref SecBufferDesc output,
            out int attributes, out long expiry);

        [DllImport("secur32.dll", CharSet = CharSet.Unicode, EntryPoint = "InitializeSecurityContextW", SetLastError = true)]
        public static extern int InitializeContinue(
            ref SecHandle credential, ref SecHandle context, string? targetName, int flags,
            int reserved1, int targetDataRep, ref SecBufferDesc input, int reserved2,
            NullPtr newContext, ref SecBufferDesc output,
            out int attributes, out long expiry);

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

        // 真实签名是 EncryptMessage(ctx, fQOP, pMessage, MessageSeqNo) —— 缓冲区描述符在序列号前面。
        // 把两个参数写反就是把一个整数当指针递进去,直接 0xC0000005 把探针进程带走。
        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int EncryptMessage(ref SecHandle context, int qualityOfProtection,
            ref SecBufferDesc message, int sequenceNumber);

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
        // 服务端凭据要不要带 SPN、客户端要不要绑服务名,两种因素各自试一遍。
        // 目标只是先让回环能跑完:只有跑完了才拿得到 Windows 自己封出来的标准答案。
        (string? Client, string? Server, string Label)[] variants =
        [
            ("TERMSRV/localhost", null, "客户端绑 SPN,服务端凭据不带名字"),
            ("TERMSRV/localhost", "TERMSRV/localhost", "两边都带 TERMSRV/localhost"),
            (null, null, "两边都不带服务名(不带 MIC)"),
        ];

        foreach (var variant in variants)
        {
            Console.WriteLine($"\n===== 回环方式:{variant.Label} =====");
            if (Roundtrip(user, domain, password, variant.Client, variant.Server) == 0)
            {
                Console.WriteLine($"\n跑通的是:{variant.Label}");
                return 0;
            }
        }

        Console.WriteLine("\n三种搭配都跑不完回环,得换思路拿标准答案。");
        return 1;
    }

    private static int Roundtrip(string user, string domain, string password, string? clientTarget, string? serverPrincipal)
    {
        const int clientFlags = ReqIntegrity | ReqConfidentiality | ReqReplayDetect |
            ReqSequenceDetect | ReqExtendedSessionSecurity | ReqAllocateMemory;

        var identity = BuildIdentity(user, domain, password, bytes: false);
        var clientIdentity = BuildIdentity(user, domain, password, bytes: false);
        var serverCred = default(SecHandle);
        var clientCred = default(SecHandle);

        var s1 = Native.AcquireCredentialsHandleW(serverPrincipal, "NTLM", CredInbound, Null, identity,
            Null, Null, out serverCred, out _);
        var s2 = Native.AcquireCredentialsHandleW(null, "NTLM", CredOutbound, Null, clientIdentity,
            Null, Null, out clientCred, out _);
        if (s1 != 0 || s2 != 0)
        {
            Console.WriteLine($"凭据 0x{s1:X8} / 0x{s2:X8}");
            return 1;
        }

        try
        {
            // ① 客户端出 Type1
            var out1 = Build([(SecBufferToken, new byte[4096])]);
            var code = Native.InitializeSecurityContextW(ref clientCred, Null, clientTarget,
                clientFlags, 0, 0, Null, 0, out var clientCtx, ref out1, out _, out _);
            var type1 = Take(out1, 0);
            Console.WriteLine($"① SSPI Type1({type1.Length} 字节)状态 0x{code:X8} 标志 0x{ReadUInt32(type1, 12):X8}");
            if (code != ContinueNeeded || type1.Length < 16)
                return 1;

            // ② 服务端出 Type2
            var out2 = Build([(SecBufferToken, new byte[4096])]);
            var in2 = Build([(SecBufferToken, type1)]);
            code = Native.AcceptNew(ref serverCred, Null, ref in2,
                ReqIntegrity | ReqConfidentiality, 0, out var serverCtx, ref out2, out _, out _);
            var type2 = Take(out2, 0);
            Console.WriteLine($"② SSPI Type2({type2.Length} 字节)状态 0x{code:X8} 标志 0x{ReadUInt32(type2, 20):X8}");
            if (code != ContinueNeeded || type2.Length < 32)
                return 1;

            // ③ 客户端出 Type3
            var out3 = Build([(SecBufferToken, new byte[8192])]);
            var in3 = Build([(SecBufferToken, type2)]);
            code = Native.InitializeContinue(ref clientCred, ref clientCtx, clientTarget,
                clientFlags, 0, 0, ref in3, 0, Null, ref out3, out _, out _);
            var type3 = Take(out3, 0);
            Console.WriteLine($"③ SSPI Type3({type3.Length} 字节)状态 0x{code:X8} 标志 0x{ReadUInt32(type3, 60):X8}");
            if (type3.Length < 88)
                return 1;

            // ④ 服务端收下 Type3。本机自环这条路 Windows 自己都不让走(连 SSPI 自己的
            // Type3 也回 ILLEGAL_MESSAGE),所以这一步只当参考,不影响拿标准答案:
            // 客户端上下文在 ③ 就已经是完成态,它封出来的字节只取决于客户端自己那套密钥。
            var out4 = Build([(SecBufferToken, new byte[4096])]);
            var in4 = Build([(SecBufferToken, type3)]);
            code = Native.AcceptContinue(ref serverCred, ref serverCtx, ref in4,
                ReqIntegrity | ReqConfidentiality, 0, Null, ref out4, out var attrs, out _);
            Console.WriteLine($"④ 服务端收 Type3 → 0x{code:X8},属性 0x{attrs:X8}" + Describe(code));
            var serverUsable = code == 0;

            // ⑤ 标准答案:Windows 客户端自己封的字节
            var plaintext = Encoding.ASCII.GetBytes("0123456789abcdef0123456789abcdef");
            var seal = Seal(ref clientCtx, plaintext, 0);
            if (seal is null)
                return 1;
            Console.WriteLine($"⑤ 客户端密封 {seal.Length} 字节:签名 {Convert.ToHexString(seal[..16])} 密文 {Convert.ToHexString(seal[16..])}");

            // ⑤b 再来一份反方向的密封当第二份标准答案。两份一起才能把四个方向密钥和
            // 「哪条后缀属于哪个方向」同时钉死 —— 把 c2s 和 s2c 安倒是 NTLM 最常见的坑。
            byte[]? serverSeal = serverUsable ? Seal(ref serverCtx, plaintext, 0) : null;
            if (serverSeal is not null)
                Console.WriteLine($"⑤b 服务端密封 {serverSeal.Length} 字节:签名 {Convert.ToHexString(serverSeal[..16])} 密文 {Convert.ToHexString(serverSeal[16..])}");

            // ⑥ 服务端能解开自己客户端的密封吗(只有在 ④ 过了才有意义)
            var data = seal[16..];
            if (serverUsable)
            {
                var msg = Build([(SecBufferToken, seal[..16]), (SecBufferData, data)]);
                var selfCheck = Native.DecryptMessage(ref serverCtx, ref msg, 0, out _);
                // 解出来的明文在非托管缓冲区里,要重新取回来比,拿原副本比必然不一致。
                var back = Take(msg, 1);
                Console.WriteLine($"⑥ 服务端解 Windows 密封 → 0x{selfCheck:X8}," +
                                  (selfCheck == 0 && plaintext.SequenceEqual(back) ? "明文一致(回环成立)" : $"不一致:{Convert.ToHexString(back)}"));
            }
            else
            {
                Console.WriteLine("⑥ 跳过服务端自检(本机自环不收 Type3)");
            }

            // ⑦ 用密码反解客户端那一侧的会话密钥,再看 MIC 和摘要到底是怎么算的
            Analyze(user, domain, password, type1, type2, type3, seal, serverSeal, plaintext);

            Native.FreeSecurityContext(ref serverCtx);
            Native.FreeSecurityContext(ref clientCtx);
            return 0;
        }
        finally
        {
            Native.FreeCredentialsHandle(ref serverCred);
            Native.FreeCredentialsHandle(ref clientCred);
        }
    }

    /// <summary>
    /// 从 Windows 的 Type3 里把会话密钥反解出来,然后拿它去试所有可能的摘要算法:
    /// 哪把钥匙、摘要算在明文还是密文上、RC4 是先走正文还是先走摘要、走 8 字节还是 16 字节。
    /// 试中了就把组合名打出来 —— 那就是生产路径要照抄的写法。
    /// </summary>
    private static void Analyze(string user, string domain, string password,
        byte[] type1, byte[] type2, byte[] type3, byte[] seal, byte[]? serverSeal, byte[] expected)
    {
        // Windows 给本地账户填的不是空域,而是机器名;用户名也可能被规范化。
        // 所以直接用客户端 Type3 里写的域/用户算响应密钥,不要用探针参数猜。
        var type3User = Decode16(ReadField(type3, 36));
        var type3Domain = Decode16(ReadField(type3, 28));
        var type3Workstation = Decode16(ReadField(type3, 44));
        Console.WriteLine($"   Type3 字段:域='{type3Domain}' 用户='{type3User}' 工作站='{type3Workstation}' " +
                          $"参数是 域='{domain}' 用户='{user}'");
        for (var i = 0; i < 6; i++)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(type3.AsSpan(12 + i * 8));
            var position = BinaryPrimitives.ReadUInt32LittleEndian(type3.AsSpan(16 + i * 8));
            Console.Write($"   字段[{i}] 长 {length} 偏 {position};");
        }

        Console.WriteLine();

        // Windows 的 UserName 字段长度比实际名字大一大截,得看清它到底填了什么,
        // 因为响应密钥 NTOWFv2 = HMAC(MD4(密码), UPPER(用户)+域) 差一个字节就全错。
        DumpRows("Type3", type3);
        Dump("用户字段", ReadField(type3, 36));

        var responseKey = RdpNtlm.ComputeResponseKey(type3User, type3Domain, password);
        var ntProof = ReadField(type3, 20).AsSpan(0, 16).ToArray();
        var sessionBase = RdpNtlm.Hmac(responseKey, ntProof);
        var encryptedRandom = ReadField(type3, 52);
        var finalKey = encryptedRandom.Length == 16
            ? new Rc4(sessionBase).Run(encryptedRandom)
            : sessionBase;

        Console.WriteLine($"⑦ 会话基钥 {Convert.ToHexString(sessionBase)}");
        Console.WriteLine($"   最终密钥 {Convert.ToHexString(finalKey)}(反解自客户端的加密随机数,{encryptedRandom.Length} 字节随机数)");

        // MIC:Type3 里 offset 72 那 16 字节。把 MIC 抹零之后按「Type1+Type2+Type3」算两遍,
        // 分别用会话基钥和最终密钥,看哪一把和 Windows 写进去的值一致。
        var mic = type3.AsSpan(72, 16).ToArray();
        var zeroed = type3.ToArray();
        Array.Clear(zeroed, 72, 16);
        var concatenated = Der.Concat(type1, type2, zeroed);
        Console.WriteLine($"   MIC(Windows) {Convert.ToHexString(mic)}");
        Report("MIC = HMAC(最终密钥)", mic, RdpNtlm.Hmac(finalKey, concatenated));
        Report("MIC = HMAC(会话基钥)", mic, RdpNtlm.Hmac(sessionBase, concatenated));

        // 密封:签名里 offset 4..12 那 8 字节是 RC4(HMAC(...)) 的结果。候选钥匙一次算好,
        // 两个方向的密封共用这张表,四把方向钥能同时筛出来。

        // 候选钥匙拓宽:除了 MS-NLMP 写的 HMAC(密钥, 后缀),还要试
        // 后缀去掉结尾 NUL、HMAC 两个参数反序、MD5(密钥+后缀) 直拼、
        // 以及 56/40 位的截断。上一轮十把全解不回明文,阐明 Windows 的派生不是我们照书读的那一种。
        var magics = new (string Name, byte[] Magic)[]
        {
            ("签c2s", RdpNtlm.ClientSigningMagicBytes),
            ("签s2c", RdpNtlm.ServerSigningMagicBytes),
            ("密c2s", RdpNtlm.ClientSealingMagicBytes),
            ("密s2c", RdpNtlm.ServerSealingMagicBytes),
        };
        var bases = new (string Name, byte[] Key)[] { ("F", finalKey), ("B", sessionBase) };
        var sources = new List<(string Name, byte[] Key)>();
        foreach (var (baseName, baseKey) in bases)
        {
            foreach (var (magicName, magic) in magics)
            {
                sources.Add(($"{baseName}{magicName} HMAC(钥,后缀)", RdpNtlm.Hmac(baseKey, magic)));
                sources.Add(($"{baseName}{magicName} 后缀无NUL", RdpNtlm.Hmac(baseKey, magic[..^1])));
                sources.Add(($"{baseName}{magicName} HMAC(后缀,钥)", RdpNtlm.Hmac(magic, baseKey)));
                sources.Add(($"{baseName}{magicName} MD5(钥+后缀)", MD5(Der.Concat(baseKey, magic))));
                sources.Add(($"{baseName}{magicName} 前7字节", RdpNtlm.Hmac(baseKey, magic)[..7]));
                sources.Add(($"{baseName}{magicName} 前5字节", RdpNtlm.Hmac(baseKey, magic)[..5]));
            }
        }

        sources.Add(("F", finalKey));
        sources.Add(("B", sessionBase));
        sources.Add(("F前7", finalKey[..7]));
        sources.Add(("F前5", finalKey[..5]));
        sources.Add(("B前7", sessionBase[..7]));
        sources.Add(("B前5", sessionBase[..5]));
        sources.Add(("响应密钥", responseKey));
        sources.Add(("MD5(F)", MD5(finalKey)));
        sources.Add(("MD5(B)", MD5(sessionBase)));

        Sieve("客户端→服务端", seal, expected, sources);
        if (serverSeal is not null)
            Sieve("服务端→客户端", serverSeal, expected, sources);
    }

    /// <summary>
    /// 拿一份 Windows 密封当标准答案筛候选钥匙,分两层:
    /// 第一层只看「RC4 能不能把密文解回已知明文」—— 32 字节全对上,能过的那一把就是密封钥,
    /// 和摘要怎么排无关;第二层只在密封钥已确认的流上试摘要钥和先后顺序。
    /// </summary>
    private static void Sieve(string label, byte[] seal, byte[] expected, List<(string Name, byte[] Key)> sources)
    {
        Console.WriteLine($"\n   ==== {label} ====");
        var signature = seal[..16];
        var ciphertext = seal[16..];
        var want = signature.AsSpan(4, 8).ToArray();
        var sequence = ReadUInt32(signature, 12);
        Console.WriteLine($"   version={ReadUInt32(signature, 0)} seq={sequence} 签名 {Convert.ToHexString(signature)}");

        var matched = new List<(string Name, byte[] Key)>();
        foreach (var (name, key) in sources)
        {
            if (!new Rc4(key).Run(ciphertext).AsSpan().SequenceEqual(expected))
                continue;

            Console.WriteLine($"   ★ 密封钥 = {name} = {Convert.ToHexString(key)}");
            matched.Add((name, key));
        }

        if (matched.Count == 0)
        {
            Console.WriteLine("   没有任何候选能把密文解回明文。");
            return;
        }

        // 正文和摘要共用同一条 RC4 流,所以「谁先走」必须和密封钥一起试;
        // 摘要本身固定按 HMAC-MD5(摘要钥, seq ‖ 内容) 算,内容再分别试明文和密文。
        foreach (var (sealName, sealKey) in matched)
        {
            var plaintextBack = new Rc4(sealKey).Run(ciphertext);
            foreach (var (signName, signKey) in sources)
            {
                var digestPlain = RdpNtlm.Hmac(signKey, Der.Concat(Sig(sequence), expected));
                var rc4 = new Rc4(sealKey);
                rc4.Run(plaintextBack);
                if (rc4.Run(digestPlain[..8]).AsSpan().SequenceEqual(want))
                    Console.WriteLine($"   ★ [摘要钥] {signName} = {Convert.ToHexString(signKey)}(正文先/摘要后,摘要算在明文上)");

                var rc4b = new Rc4(sealKey);
                if (rc4b.Run(digestPlain[..8]).AsSpan().SequenceEqual(want))
                    Console.WriteLine($"   ★ [摘要钥] {signName}(摘要先/正文后,摘要算在明文上)");

                var digestCipher = RdpNtlm.Hmac(signKey, Der.Concat(Sig(sequence), ciphertext));
                var rc4c = new Rc4(sealKey);
                rc4c.Run(plaintextBack);
                if (rc4c.Run(digestCipher[..8]).AsSpan().SequenceEqual(want))
                    Console.WriteLine($"   ★ [摘要钥] {signName}(正文先/摘要后,摘要算在密文上)");
            }
        }
    }

    private static byte[] MD5(byte[] data) => System.Security.Cryptography.MD5.HashData(data);

    private static void Report(string label, byte[] want, byte[] got)
        => Console.WriteLine($"   {label}:" +
            (want.AsSpan().SequenceEqual(got) ? "一致 ✓" : "不一致") +
            $"({Convert.ToHexString(got)})");

    private static byte[] Sig(uint sequence)
    {
        var raw = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, sequence);
        return raw;
    }

    private static byte[]? Seal(ref SecHandle context, byte[] plaintext, uint sequence)
    {
        var copy = plaintext.ToArray();
        var buffers = Build([(SecBufferToken, new byte[16]), (SecBufferData, copy)]);
        var code = Native.EncryptMessage(ref context, ReqConfidentiality, ref buffers, (int)sequence);
        if (code != 0)
        {
            Console.WriteLine($"⑤ EncryptMessage → 0x{code:X8}{Describe(code)}");
            return null;
        }

        return [.. Take(buffers, 0), .. Take(buffers, 1)];
    }

    private static string Decode16(byte[] field)
        => field.Length == 0 ? "" : Encoding.Unicode.GetString(field);

    /// <summary>按 16 字节一行把整条消息摊开,手工比对字段描述表用。</summary>
    private static void DumpRows(string label, byte[] message)
    {
        Console.WriteLine($"   ---- {label}({message.Length} 字节) ----");
        for (var offset = 0; offset < message.Length; offset += 16)
        {
            var row = message.AsSpan(offset, Math.Min(16, message.Length - offset)).ToArray();
            var text = Encoding.Unicode.GetString([.. row.Where(b => b != 0)]);
            Console.WriteLine($"   {offset,4:X4}  {Convert.ToHexString(row)}  {(text.Length > 0 ? text : "")}");
        }
    }

    /// <summary>十六进制 + 两种解码各打一行,字段里塞了什么一眼就能看出来。</summary>
    private static void Dump(string label, byte[] field)
    {
        if (field.Length == 0)
        {
            Console.WriteLine($"   {label}:空");
            return;
        }

        Console.WriteLine($"   {label}({field.Length} 字节) {Convert.ToHexString(field)}");
        Console.WriteLine($"          UTF16='{Decode16(field)}' ASCII={Encoding.ASCII.GetString(field.Where(b => b != 0).ToArray())}");
    }

    private static uint ReadUInt32(byte[] buffer, int offset)
        => offset + 4 <= buffer.Length ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(offset)) : 0;

    /// <summary>读 NTLM 消息里「长度/长度/偏移」三元组指向的字段。</summary>
    private static byte[] ReadField(byte[] message, int offset)
    {
        if (offset + 8 > message.Length)
            return [];

        var length = BinaryPrimitives.ReadUInt16LittleEndian(message.AsSpan(offset));
        var position = BinaryPrimitives.ReadUInt32LittleEndian(message.AsSpan(offset + 4));
        if (length == 0 || position + length > message.Length)
            return [];

        return message.AsSpan((int)position, length).ToArray();
    }

    /// <param name="bytes">true 按字节数填长度(服务端角色实测就是这样),false 按字符数填。
    /// 文档里 SEC_WINNT_AUTH_IDENTITY_W 的长度是字符数,但两个角色实际读法不同:
    /// 服务端按字节数喂能正常认出账户,客户端按字节数喂会把每个字符拉宽成 4 字节。</param>
    private static IntPtr BuildIdentity(string user, string domain, string password, bool bytes)
    {
        var block = Marshal.AllocHGlobal(Marshal.SizeOf<SecWinntAuthIdentityW>());
        var scale = bytes ? 2 : 1;
        var identity = new SecWinntAuthIdentityW
        {
            UserName = Marshal.StringToHGlobalUni(user),
            UserLength = user.Length * scale,
            Domain = Marshal.StringToHGlobalUni(domain),
            DomainLength = domain.Length * scale,
            Password = Marshal.StringToHGlobalUni(password),
            PasswordLength = password.Length * scale,
            Flags = AuthIdentityUnicode,
        };
        Marshal.StructureToPtr(identity, block, false);
        return block;
    }

    private static string Describe(int code) => code switch
    {
        0 => "(成功)",
        ContinueNeeded => "(还需要一轮)",
        CompleteAndContinue => "(本端完成,还需一轮)",
        unchecked((int)0x80090308) => "(SEC_E_INVALID_TOKEN)",
        unchecked((int)0x8009030C) => "(SEC_E_ILLEGAL_MESSAGE)",
        unchecked((int)0x8009030F) => "(SEC_E_MESSAGE_ALTERED)",
        unchecked((int)0x80090301) => "(SEC_E_OUT_OF_SEQUENCE)",
        unchecked((int)0x80090305) => "(SEC_E_INSUFFICIENT_MEMORY)",
        unchecked((int)0x80090300) => "(SEC_E_UNSUPPORTED_FUNCTION)",
        unchecked((int)0x8009030A) => "(SEC_E_UNKNOWN_CREDENTIALS)",
        unchecked((int)0x80090303) => "(SEC_E_BADBINDING)",
        unchecked((int)0xC000006A) => "(登录失败:用户名或密码不对)",
        _ => "",
    };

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
