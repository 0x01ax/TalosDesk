using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using TalosDesk.Rdp;

namespace RdpProbe;

/// <summary>
/// 金标准采集台:直接驱动系统 credssp.dll(SSPI 的 "CredSSP" 包),
/// 让它像真实系统自带远程桌面一样,把每一步完整的 TSRequest(不透明令牌)吐出来。
/// 我们的手拼报文卡在服务端对客户端收尾令牌恒回 SEC_E_INVALID_TOKEN,
/// 而系统 SSPI 参照(sspi/sspi2)自己在 pubKeyAuth 也过不去 —— 手里没有「已知正确」的
/// 客户端字节可对拍。这里用 Windows 官方 CredSSP 客户端跑出逐字节的 TSRequest 标本,
/// 拿回本地和我们的手拼报文逐字段比,定位到底是哪一层的编码/顺序/内容不一致。
///
/// 约束:credssp.dll 只当「对照客户端」用于诊断,绝不进产品路径(产品路径仍走自研 RdpCredSsp)。
/// </summary>
internal static class CredSspCapture
{
    // SSPI 句柄 / 缓冲区描述符(与 SspiLoopback 同一套 ABI)。
    private const int SecBufferToken = 2;
    private const int SecBufferEmpty = 0;
    private const int SecBufferData = 1;
    private const int SecBufferStreamHeader = 3;
    private const int SecBufferStreamTrailer = 4;
    private const int SecBufferExtra = 5;

    // ISC_REQ_* 上下文请求标志。CredSSP 约定:MANUAL_CRED_VALIDATION 必置(0x80000)。
    private const int IscReqAllocateMemory = 0x00000100;
    private const int IscReqUseSuppliedCreds = 0x00000080;
    private const int IscReqMutualAuth = 0x00000002;
    private const int IscReqReplayDetect = 0x00000004;
    private const int IscReqSequenceDetect = 0x00000008;
    private const int IscReqConfidentiality = 0x00000010;
    private const int IscReqIntegrity = 0x00010000;
    private const int IscReqExtendedError = 0x00004000;
    private const int IscReqManualCredValidation = 0x00080000;

    private const int CredOutbound = 0x00000002;
    private const int AuthIdentityUnicode = 0x00000002;
    private const int Logon32LogonNewCredentials = 9;
    private const int Logon32ProviderWinnt50 = 3;
    private const int SecurityNetworkDrep = 0x00010001;

    private const int ContinueNeeded = 0x00090312;
    private const int CompleteNeeded = 0x00090313;
    private const int CompleteAndContinue = 0x00090314;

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

    // SECPKG_ATTR_STREAM_SIZES = 11:Schannel 的流式加解密需要知道头/尾/单条上限。
    [StructLayout(LayoutKind.Sequential)]
    private struct SecPkgContextStreamSizes
    {
        public int cbHeader;
        public int cbTrailer;
        public int cbMaximumMessage;
        public int cBuffers;
    }

    // winnt.h: User/UserLength/Domain/DomainLength/Password/PasswordLength/Flags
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

    /// <summary>
    /// credssp.dll 在 AcquireCredentialsHandle 中不接受 SEC_WINNT_AUTH_IDENTITY_W
    /// (直接把托管结构体指针递进去会 0xC0000005 把进程带走),必须用 SEC_WINNT_AUTH_IDENTITY_EXW——
    /// 开头多两个 DWORD(Version=0x200, Length=sizeof(结构体))当作版本与长度前缀。
    /// winnt.h 里 SEC_WINNT_AUTH_IDENTITY_EXW 的字段顺序是
    /// User/UserLength/Domain/DomainLength/Password/PasswordLength/Flags/PackageLists/McListCount/McList
    /// —— 注意 Password/PasswordLength 在 Flags 之前(与 PLAIN W 同,和旧注释相反)。
    /// 把 Flags 放到 Password 前面会让原生侧把密码指针当 Flags 读,直接 0x8009030D UNKNOWN_CREDENTIALS。
    /// </summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SecWinntAuthIdentityExW
    {
        public int Version;
        public int Length;
        public IntPtr UserName;
        public int UserLength;
        public IntPtr Domain;
        public int DomainLength;
        public IntPtr Password;
        public int PasswordLength;
        public int Flags;
        public int PackageLists;
        public int PackageListCount;
        public IntPtr PackageList;
    }

    // 变体:Flags 排在 Password 之前(与 winnt.h 相反),用于实测 credssp 到底认哪种。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SecWinntAuthIdentityExFlagsFirstW
    {
        public int Version;
        public int Length;
        public IntPtr UserName;
        public int UserLength;
        public IntPtr Domain;
        public int DomainLength;
        public int Flags;
        public IntPtr Password;
        public int PasswordLength;
        public int PackageLists;
        public int PackageListCount;
        public IntPtr PackageList;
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

        // 第一次调用:phContext=NULL,用 out newContext;后续:phContext=ref ctx,输出同一句柄。
        [DllImport("secur32.dll", CharSet = CharSet.Unicode, EntryPoint = "InitializeSecurityContextW", SetLastError = true)]
        public static extern int InitializeFirst(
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

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int FreeContextBuffer(IntPtr buffer);

        [DllImport("secur32.dll", EntryPoint = "DeleteSecurityContext", SetLastError = true)]
        public static extern int FreeSecurityContext(ref SecHandle context);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int FreeCredentialsHandle(ref SecHandle credential);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "LogonUserW", SetLastError = true)]
        public static extern bool LogonUserW(string user, string domain, string password, int logonType, int logonProvider, out IntPtr token);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int QueryContextAttributes(ref SecHandle context, int attribute, out SecPkgContextStreamSizes sizes);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int EncryptMessage(ref SecHandle context, int quality, int reserved, ref SecBufferDesc message);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int DecryptMessage(ref SecHandle context, ref SecBufferDesc message, int reserved, out int sequence);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);
    }

    public static int Run(string host, int port, string user, string password)
    {
        // 把远端账号“喂”给 credssp.dll 的正规做法:LogonUser(LOGON32_LOGON_NEW_CREDENTIALS)
        // 建一个带网络凭据的登录会话 → 线程模拟 → credssp.dll 用 NULL 身份(即当前登录会话凭据)认证。
        // 直接塞 SEC_WINNT_AUTH_IDENTITY 会被 credssp 判 UNKNOWN_CREDENTIALS(0x8009030D,已实测)。
        if (Environment.GetEnvironmentVariable("RDP_CAP_IMPERSONATE") == "1")
        {
            if (!Native.LogonUserW(user, ".", password, Logon32LogonNewCredentials, Logon32ProviderWinnt50, out var hToken))
            {
                Console.WriteLine($"LogonUser(NEW_CREDENTIALS) 失败 Win32={Marshal.GetLastWin32Error()}");
                return 1;
            }
            try
            {
                using var id = new WindowsIdentity(hToken);
                Console.WriteLine($"[imp] LogonUser OK,RunImpersonated as {id.Name}");
                return WindowsIdentity.RunImpersonated(id.AccessToken, () => RunCore(host, port, user, password, forceNull: true));
            }
            finally
            {
                Native.CloseHandle(hToken);
            }
        }

        return RunCore(host, port, user, password, forceNull: false);
    }

    private static int RunCore(string host, int port, string user, string password, bool forceNull)
    {
        // 关键事实(实测确认):credssp.dll 自己会弹起一层 TLS——它的第一个不透明令牌就是
        // TLS ClientHello(16 03 03 .. 01 ..)。而我们的 RdpConnection 已经在 X.224 确认后又做了
        // 一层 RDP-TLS,两层 TLS 撞在一起直接“解密失败”。
        // 所以这里不能用 RdpConnection(它会抢着做 TLS),而是:
        //   裸 TCP → 发 X.224 CR(offer HYBRID) → 读确认包 → 然后把 credssp.dll 的字节原样写 socket、
        //   把服端回来的 TLS 记录原样喏回 credssp.dll——TLS 完整交给 CredSSP 自己管。
        using var client = new TcpClient();
        if (!client.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(15)))
        {
            Console.WriteLine($"TCP 连接 {host}:{port} 超时");
            return 1;
        }

        var stream = client.GetStream();
        stream.ReadTimeout = 15000;
        stream.WriteTimeout = 15000;

        var cr = RdpNegotiation.BuildConnectionRequest(
            RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx);
        stream.Write(cr, 0, cr.Length);
        stream.Flush();
        var confirm = RdpConnection.ReadTpkt(stream);
        var negotiated = RdpNegotiation.ParseConnectionConfirm(confirm);
        Console.WriteLine($"X.224 协商结果:{RdpNegotiation.Describe(negotiated.Protocol)}");
        if (negotiated.Protocol != RdpProtocol.Hybrid && negotiated.Protocol != RdpProtocol.HybridEx)
            Console.WriteLine("    ⚠ 服务端没选 HYBRID/CredSsp——嵌入式 TLS 路线可能对不上。");

        const int flags = IscReqUseSuppliedCreds | IscReqManualCredValidation |
            IscReqMutualAuth | IscReqReplayDetect | IscReqSequenceDetect |
            IscReqConfidentiality | IscReqIntegrity | IscReqExtendedError;

        // SEC_WINNT_AUTH_IDENTITY_*_W 里 UserLength/DomainLength/PasswordLength
        // 的单位是字符数(WCHAR 个数),不是字节数。
        // 上一版写成 *2 导致长度超过真实字符一倍,原生侧按 WCHAR[] 读到越界垃圾,
        // 密码自然对不上——AcquireCredentialsHandle 直接回 SEC_E_UNKNOWN_CREDENTIALS (0x8009030D)。
        var identity = new SecWinntAuthIdentityW
        {
            UserName = Marshal.StringToHGlobalUni(user),
            UserLength = user.Length,
            Domain = Marshal.StringToHGlobalUni(""),
            DomainLength = 0,
            Password = Marshal.StringToHGlobalUni(password),
            PasswordLength = password.Length,
            Flags = AuthIdentityUnicode,
        };

        // credssp.dll 对身份结构的接受度实测:
        //   Ⅰ SEC_WINNT_AUTH_IDENTITY_W(修正后的 winnt.h 字段顺序:Flags 在 Password 之前)
        //   Ⅱ SEC_WINNT_AUTH_IDENTITY_EXW(Version+Length 前缀)
        // 环境变量 RDP_CAP_EXW=1 默认强制走 EXW;默认先试 plain W,
        // 不行再自动回退到 EXW。两次尝试结果都打印,方便定位 credssp 到底认哪个。
        // 实测 credssp.dll 到底认哪种身份结构:用 RDP_CAP_IDENTITY 选择,
        // 每个变体在独立进程里跑(exw / exwff / plainw / null),避免原生 AV 连带主进程。
        var layout = forceNull ? "null"
            : (Environment.GetEnvironmentVariable("RDP_CAP_IDENTITY") ?? "exw").Trim().ToLowerInvariant();
        var exIdentity = new SecWinntAuthIdentityExW
        {
            Version = 0x200,   // SEC_WINNT_AUTH_IDENTITY_VERSION
            Length = Marshal.SizeOf<SecWinntAuthIdentityExW>(),
            UserName = identity.UserName,
            UserLength = identity.UserLength,
            Domain = identity.Domain,
            DomainLength = identity.DomainLength,
            Password = identity.Password,
            PasswordLength = identity.PasswordLength,
            Flags = AuthIdentityUnicode,
            PackageLists = 0,
            PackageListCount = 0,
            PackageList = Null,
        };
        IntPtr authBlock = Null;
        switch (layout)
        {
            case "exwff":
                var ff = new SecWinntAuthIdentityExFlagsFirstW
                {
                    Version = 0x200,
                    Length = Marshal.SizeOf<SecWinntAuthIdentityExFlagsFirstW>(),
                    UserName = identity.UserName,
                    UserLength = identity.UserLength,
                    Domain = identity.Domain,
                    DomainLength = identity.DomainLength,
                    Flags = AuthIdentityUnicode,
                    Password = identity.Password,
                    PasswordLength = identity.PasswordLength,
                    PackageLists = 0,
                    PackageListCount = 0,
                    PackageList = Null,
                };
                authBlock = Marshal.AllocHGlobal(Marshal.SizeOf<SecWinntAuthIdentityExFlagsFirstW>());
                Marshal.StructureToPtr(ff, authBlock, false);
                break;
            case "plainw":
                authBlock = Marshal.AllocHGlobal(Marshal.SizeOf<SecWinntAuthIdentityW>());
                Marshal.StructureToPtr(identity, authBlock, false);
                break;
            case "null":
                authBlock = Null;
                break;
            default: // exw
                layout = "exw";
                authBlock = Marshal.AllocHGlobal(Marshal.SizeOf<SecWinntAuthIdentityExW>());
                Marshal.StructureToPtr(exIdentity, authBlock, false);
                break;
        }
        Console.WriteLine($"[identity] layout={layout} authBlock={(authBlock == Null ? "NULL" : authBlock.ToString("X"))}");

        var cred = default(SecHandle);
        var acquire = Native.AcquireCredentialsHandleW(null, "CredSSP", CredOutbound, Null,
            authBlock, Null, Null, out cred, out _);
        Console.WriteLine($"AcquireCredentialsHandle(CredSSP/{layout}) 0x{acquire:X8}");

        if (acquire != 0)
        {
            if (authBlock != Null) Marshal.FreeHGlobal(authBlock);
            Marshal.FreeHGlobal(identity.UserName);
            Marshal.FreeHGlobal(identity.Domain);
            Marshal.FreeHGlobal(identity.Password);
            return 1;
        }

        var context = default(SecHandle);
        var haveContext = false;
        byte[]? serverToken = null;
        var round = 0;

        // SPN 可单独指定:credssp.dll 会用服务端 TLS 证书的 CN/SAN 去校验 TERMSRV/<host>,
        // 而本机 RDP 证书是 CN=机器名(自签),用 IP 连必然 0x80090363。这里允许
        // RDP_CAP_SPN=TERMSRV/26004PC1 之类覆盖,让 TCP 目标与 SPN 解耦(仍只连本机)。
        var spn = Environment.GetEnvironmentVariable("RDP_CAP_SPN");
        if (string.IsNullOrWhiteSpace(spn)) spn = $"TERMSRV/{host}";
        Console.WriteLine($"[spn] {spn}");

        try
        {
            while (round < 8)
            {
                round++;
                var outDesc = BuildOut();
                int code;
                if (!haveContext)
                {
                    code = Native.InitializeFirst(ref cred, Null, spn, flags, 0,
                        SecurityNetworkDrep, Null, 0, out context, ref outDesc, out _, out _);
                    haveContext = true;
                }
                else
                {
                    var inDesc = BuildIn(serverToken!);
                    code = Native.InitializeContinue(ref cred, ref context, spn, flags, 0,
                        SecurityNetworkDrep, ref inDesc, 0, Null, ref outDesc, out _, out _);
                }

                var clientToken = Take(outDesc, 0);
                Console.WriteLine($"\n[{round}] InitializeSecurityContext → 0x{code:X8}{Describe(code)}," +
                                  $"客户端 TSRequest {clientToken.Length} 字节");
                Console.WriteLine($"    {Convert.ToHexString(clientToken)}");

                if (clientToken.Length > 0)
                {
                    stream.Write(clientToken, 0, clientToken.Length);
                    stream.Flush();
                }

                if (code == 0 || code == CompleteNeeded)
                {
                    // CredSSP 认证走完(服务端回了 errorCode=0 的那条已在上一轮喏给 credssp 并解密确认)。
                    Console.WriteLine("    ★ CredSSP 认证完成(客户端侧走完,服务端尚未表态)");
                    PostAuth(stream, ref context);
                    break;
                }

                if (code != ContinueNeeded && code != CompleteAndContinue)
                {
                    Console.WriteLine($"    非预期状态 0x{code:X8},停止。");
                    break;
                }

                // 需要继续:把服务端当前能读到的完整 TLS 记录攒成一块再喂回 credssp。
                serverToken = ReadTlsRecords(stream);
                Console.WriteLine($"    服务端 TLS 记录 {serverToken.Length} 字节\n    {Convert.ToHexString(serverToken)}");
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"抛错 {ex.GetType().Name}: {ex.Message}" +
                              (ex.InnerException is null ? "" : $" <- {ex.InnerException.GetType().Name}: {ex.InnerException.Message}"));
            Console.WriteLine("栈:\n" + ex.StackTrace);
        }
        finally
        {
            if (haveContext)
                Native.FreeSecurityContext(ref context);
            Native.FreeCredentialsHandle(ref cred);
            if (authBlock != Null) Marshal.FreeHGlobal(authBlock);
            Marshal.FreeHGlobal(identity.UserName);
            Marshal.FreeHGlobal(identity.Domain);
            Marshal.FreeHGlobal(identity.Password);
        }

        return 0;
    }

    /// <summary>
    /// credssp 走完 clientInfo 之后,用同一个 SSPI 上下文把流量接着做下去:
    ///   ① DecryptMessage 读服务端的第一响应(对照那 4 个零字节);
    ///   ② EncryptMessage 把 MCS Connect Initial 密封发进去;
    ///   ③ DecryptMessage 看服务端是否回 MCS Connect Response。
    /// 这一步是为了把「NLA 之后的交接」彻底钉死:正确客户端能走通,就说明我们
    /// 的 MCS 字节没问题,卡点在 CredSSP 内部;正确客户端也走不通,就说明问题在 MCS 本身。
    /// </summary>
    private static void PostAuth(Stream stream, ref SecHandle ctx)
    {
        var pending = new List<byte>();

        var first = ReadPlain(stream, ref ctx, pending, 4000);
        Console.WriteLine($"    ★服务端第一响应明文 {first.Length} 字节: {Hex(first, 64)}");

        var mcs = RdpMcs.BuildConnectInitial(1024, 768);
        var frame = new byte[mcs.Length + 4];
        frame[0] = 0x03;
        frame[1] = 0x00;
        frame[2] = (byte)((mcs.Length + 4) >> 8);
        frame[3] = (byte)(mcs.Length + 4);
        mcs.CopyTo(frame, 4);
        Console.WriteLine($"    发出 MCS Connect Initial(含 TPKT {frame.Length} 字节): {Hex(frame, 32)}");
        if (!EncryptSend(stream, ref ctx, frame))
        {
            Console.WriteLine("    EncryptMessage 失败,停在这里。");
            return;
        }

        for (var i = 0; i < 4; i++)
        {
            var p = ReadPlain(stream, ref ctx, pending, 4000);
            if (p.Length == 0)
            {
                Console.WriteLine($"    第 {i + 1} 次读:没有再收到明文");
                break;
            }

            Console.WriteLine($"    ★服务端回包 {p.Length} 字节: {Hex(p, 96)}");
        }
    }

    private static string Hex(byte[] data, int max) =>
        Convert.ToHexString(data, 0, Math.Min(max, data.Length)) + (data.Length > max ? "..." : "");

    /// <summary>用 credssp 上下文把明密封成 TLS 记录写出去(Schannel 流式四缓冲模式)。
    /// 按 cbMaximumMessage 分块,单块缓冲按 max(header+块长+trailer) 分配,越界写会直接抛
    /// AccessViolation —— 上一版 pData 只按 cbMaximumMessage 分配却拷整帧,就是这么崩的。</summary>
    private static bool EncryptSend(Stream stream, ref SecHandle ctx, byte[] data)
    {
        // SECPKG_ATTR_STREAM_SIZES = 11
        var q = Native.QueryContextAttributes(ref ctx, 11, out var sizes);
        if (q != 0 || sizes.cbMaximumMessage <= 0)
        {
            Console.WriteLine($"    QueryContextAttributes(STREAM_SIZES) 0x{q:X8}{Describe(q)},sizes={sizes.cbHeader}/{sizes.cbTrailer}/{sizes.cbMaximumMessage}");
            return false;
        }

        Console.WriteLine($"    stream sizes: header={sizes.cbHeader} trailer={sizes.cbTrailer} max={sizes.cbMaximumMessage}");
        var sent = 0;
        while (sent < data.Length)
        {
            var chunk = Math.Min(sizes.cbMaximumMessage, data.Length - sent);
            if (!EncryptChunk(stream, ref ctx, sizes, data, sent, chunk))
                return false;
            sent += chunk;
        }

        return true;
    }

    private static bool EncryptChunk(Stream stream, ref SecHandle ctx, SecPkgContextStreamSizes sizes,
        byte[] data, int offset, int len)
    {
        var pHdr = Marshal.AllocHGlobal(Math.Max(1, sizes.cbHeader));
        // DATA 缓冲必须留够明文空间:credssp 会就地加密,长度不能小于 chunk。
        var pData = Marshal.AllocHGlobal(Math.Max(1, len));
        var pTrl = Marshal.AllocHGlobal(Math.Max(1, sizes.cbTrailer));
        var pEnd = Marshal.AllocHGlobal(1);
        try
        {
            Marshal.Copy(data, offset, pData, len);
            var bufs = new[]
            {
                new SecBuffer { cbBuffer = sizes.cbHeader, BufferType = SecBufferStreamHeader, pvBuffer = pHdr },
                new SecBuffer { cbBuffer = len, BufferType = SecBufferData, pvBuffer = pData },
                new SecBuffer { cbBuffer = sizes.cbTrailer, BufferType = SecBufferStreamTrailer, pvBuffer = pTrl },
                new SecBuffer { cbBuffer = 0, BufferType = SecBufferEmpty, pvBuffer = pEnd },
            };
            var desc = PackBuffers(bufs);
            var code = Native.EncryptMessage(ref ctx, 0, 0, ref desc);
            if (code != 0)
            {
                Console.WriteLine($"    EncryptMessage 0x{code:X8}{Describe(code)}");
                UnpackBuffers(desc, bufs.Length);
                return false;
            }

            var after = ReadBuffers(desc, bufs.Length);
            var outBytes = new byte[after[0].cbBuffer + after[1].cbBuffer + after[2].cbBuffer];
            var at = 0;
            foreach (var b in new[] { after[0], after[1], after[2] })
            {
                if (b.cbBuffer <= 0) continue;
                var part = new byte[b.cbBuffer];
                Marshal.Copy(b.pvBuffer, part, 0, b.cbBuffer);
                part.CopyTo(outBytes, at);
                at += b.cbBuffer;
            }

            stream.Write(outBytes, 0, outBytes.Length);
            stream.Flush();
            Console.WriteLine($"    EncryptMessage 产出 {outBytes.Length} 字节记录: {Hex(outBytes, 24)}");
            UnpackBuffers(desc, bufs.Length);
            return true;
        }
        finally
        {
            Marshal.FreeHGlobal(pHdr); Marshal.FreeHGlobal(pData); Marshal.FreeHGlobal(pTrl); Marshal.FreeHGlobal(pEnd);
        }
    }

    /// <summary>
    /// 从 socket 上攒字节交给 credssp 解密,返回第一条完整明文(不够就等到超时为止)。
    /// 未消费完的尾巴留在 pending 里,下次接着用。
    /// </summary>
    private static byte[] ReadPlain(Stream stream, ref SecHandle ctx, List<byte> pending, int totalMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(totalMs);
        stream.ReadTimeout = 800;
        var scratch = new byte[16384];
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var n = stream.Read(scratch, 0, scratch.Length);
                if (n <= 0)
                {
                    Console.WriteLine("    服务端把连接关了(FIN)");
                    return [];
                }

                pending.AddRange(scratch.AsSpan(0, n).ToArray());
            }
            catch (IOException)
            {
                continue;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    读断:{ex.GetType().Name} {ex.Message}");
                return [];
            }

            var bytes = pending.ToArray();
            var ptr = Marshal.AllocHGlobal(Math.Max(1, bytes.Length));
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
            var bufs = new[]
            {
                new SecBuffer { cbBuffer = bytes.Length, BufferType = SecBufferData, pvBuffer = ptr },
                new SecBuffer { cbBuffer = 0, BufferType = SecBufferEmpty, pvBuffer = Null },
                new SecBuffer { cbBuffer = 0, BufferType = SecBufferEmpty, pvBuffer = Null },
                new SecBuffer { cbBuffer = 0, BufferType = SecBufferEmpty, pvBuffer = Null },
            };
            var desc = PackBuffers(bufs);
            var code = Native.DecryptMessage(ref ctx, ref desc, 0, out _);
            var after = ReadBuffers(desc, bufs.Length);
            UnpackBuffers(desc, bufs.Length);

            if (code == 0)
            {
                var dataBuf = after.FirstOrDefault(b => b.BufferType == SecBufferData);
                var extra = after.FirstOrDefault(b => b.BufferType == SecBufferExtra);
                var plain = new byte[dataBuf.cbBuffer];
                if (plain.Length > 0) Marshal.Copy(dataBuf.pvBuffer, plain, 0, plain.Length);
                pending.Clear();
                if (extra.cbBuffer > 0)
                {
                    var rest = new byte[extra.cbBuffer];
                    Marshal.Copy(extra.pvBuffer, rest, 0, rest.Length);
                    pending.AddRange(rest);
                }

                Marshal.FreeHGlobal(ptr);
                return plain;
            }

            Marshal.FreeHGlobal(ptr);
            if (code == unchecked((int)0x8009030C)) continue; // SEC_E_INCOMPLETE_MESSAGE
            Console.WriteLine($"    DecryptMessage 0x{code:X8}");
            return [];
        }

        return [];
    }

    private static SecBufferDesc PackBuffers(SecBuffer[] bufs)
    {
        var size = Marshal.SizeOf<SecBuffer>();
        var array = Marshal.AllocHGlobal(size * bufs.Length);
        for (var i = 0; i < bufs.Length; i++)
            Marshal.StructureToPtr(bufs[i], IntPtr.Add(array, i * size), false);
        return new SecBufferDesc { ulVersion = 0, cBuffers = bufs.Length, pBuffers = array };
    }

    private static SecBuffer[] ReadBuffers(SecBufferDesc desc, int count)
    {
        var size = Marshal.SizeOf<SecBuffer>();
        var result = new SecBuffer[count];
        for (var i = 0; i < count; i++)
            result[i] = Marshal.PtrToStructure<SecBuffer>(IntPtr.Add(desc.pBuffers, i * size));
        return result;
    }

    private static void UnpackBuffers(SecBufferDesc desc, int count) =>
        Marshal.FreeHGlobal(desc.pBuffers);

    /// <summary>
    /// credssp 走完 clientInfo 之后,原样把服务端继续发来的 TLS 记录头打出来。
    /// 目的只有一个:对照「正确客户端」收到的第一响应是不是我们熟悉的那 4 个零字节。
    /// 记录头(类型+版本+长度)是明文,不需要解密就能看出形状。
    /// </summary>
    private static void DumpRawAfterAuth(Stream stream)
    {
        var deadline = DateTime.UtcNow.AddSeconds(6);
        stream.ReadTimeout = 1200;
        var buffer = new byte[5];
        var n = 0;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                ReadExact(stream, 5).CopyTo(buffer);
                var length = (buffer[3] << 8) | buffer[4];
                var body = length > 0 ? ReadExact(stream, length) : [];
                var head = body.Length > 0 ? Convert.ToHexString(body, 0, Math.Min(24, body.Length)) : "";
                Console.WriteLine($"    服务端记录 #{++n} type=0x{buffer[0]:X2} len={length}" +
                                  $" 正文={head}{(body.Length > 24 ? "..." : "")}");
            }
            catch (IOException)
            {
                // 读超时:这一秒没动静,继续等到截止时间。
            }
            catch (Exception ex)
            {
                Console.WriteLine($"    服务端记录 #{++n} 读断:{ex.GetType().Name} {ex.Message}");
                break;
            }
        }

        Console.WriteLine($"    共读到 {n} 条服务端记录");
    }

    /// <summary>
    /// 从裸 socket 上读完整的 TLS 记录(头 5 字节:类型1+版本2+长度2),把当前这一拨
    /// 能读到的记录(可能多条,如 ServerHello/Cert/SKE/ServerHelloDone 连发) concatenated 返回。
    /// CredSSP 自己会在内部解 TLS,我们只负责按记录边界原样搬字节。
    /// </summary>
    private static byte[] ReadTlsRecords(Stream stream)
    {
        var all = new List<byte>();
        // 先阻塞式读一条(保证至少有进展),再排空当前已到达的后续记录。
        ReadOneTlsRecord(stream, all);
        while (stream is NetworkStream ns && ns.DataAvailable)
            ReadOneTlsRecord(stream, all);
        return all.ToArray();
    }

    private static void ReadOneTlsRecord(Stream stream, List<byte> sink)
    {
        var header = ReadExact(stream, 5);
        sink.AddRange(header);
        var length = (header[3] << 8) | header[4];
        if (length > 0)
            sink.AddRange(ReadExact(stream, length));
    }

    private static byte[] ReadExact(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0) throw new EndOfStreamException("TLS 记录正文截断");
            read += n;
        }

        return buffer;
    }

    private static SecBufferDesc BuildOut()
    {
        // 预先分配 16KB 输出缓冲——credssp.dll 对 ISC_REQ_ALLOCATE_MEMORY 的支持不稳,
        // 同目录里 SspiLoopback 一直靠预分配跑得稳,沿用同一策略。
        var size = Marshal.SizeOf<SecBuffer>();
        var array = Marshal.AllocHGlobal(size);
        var scratch = Marshal.AllocHGlobal(16384);
        var buffer = new SecBuffer { cbBuffer = 16384, BufferType = SecBufferToken, pvBuffer = scratch };
        Marshal.StructureToPtr(buffer, array, false);
        return new SecBufferDesc { ulVersion = 0, cBuffers = 1, pBuffers = array };
    }

    private static SecBufferDesc BuildIn(byte[] token)
    {
        var size = Marshal.SizeOf<SecBuffer>();
        var array = Marshal.AllocHGlobal(size * 2);

        var ptr = Marshal.AllocHGlobal(token.Length);
        Marshal.Copy(token, 0, ptr, token.Length);
        var first = new SecBuffer { cbBuffer = token.Length, BufferType = SecBufferToken, pvBuffer = ptr };
        Marshal.StructureToPtr(first, array, false);

        var second = new SecBuffer { cbBuffer = 0, BufferType = SecBufferEmpty, pvBuffer = Null };
        Marshal.StructureToPtr(second, IntPtr.Add(array, size), false);

        return new SecBufferDesc { ulVersion = 0, cBuffers = 2, pBuffers = array };
    }

    private static byte[] Take(SecBufferDesc desc, int index)
    {
        var buffer = Marshal.PtrToStructure<SecBuffer>(
            IntPtr.Add(desc.pBuffers, index * Marshal.SizeOf<SecBuffer>()));
        if (buffer.cbBuffer <= 0 || buffer.pvBuffer == Null)
            return [];
        var data = new byte[buffer.cbBuffer];
        Marshal.Copy(buffer.pvBuffer, data, 0, buffer.cbBuffer);
        // 预先分配的缓冲由连接自行释放;不能调 FreeContextBuffer(会破坏堆)。
        return data;
    }

    private static string Describe(int code) => code switch
    {
        0 => "(SEC_E_OK)",
        ContinueNeeded => "(继续)",
        CompleteNeeded => "(完成)",
        CompleteAndContinue => "(完成且继续)",
        unchecked((int)0x80090308) => "(SEC_E_INVALID_TOKEN)",
        unchecked((int)0x80090304) => "(SEC_E_INTERNAL_ERROR)",
        unchecked((int)0x8009030C) => "(SEC_E_ILLEGAL_MESSAGE)",
        unchecked((int)0x80090301) => "(SEC_E_OUT_OF_SEQUENCE)",
        unchecked((int)0x80090312) => "(SEC_I_CONTINUE_NEEDED?)",
        _ => $"(0x{code:X8})",
    };
}
