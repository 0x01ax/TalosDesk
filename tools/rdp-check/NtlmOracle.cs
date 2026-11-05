using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 本地 NTLM 对照台:用系统 SSPI 起一个真正的 NTLM 服务端(AcceptSecurityContext),
/// 让它收我们生成的 Type3。
///
/// 用途:把「我们 Type3 构造错了」和「服务端那边口令不对」这两种情况彻底分开 ——
/// 不连任何远程机器,全在本机内存里跑,不会触发账号锁定。
///
/// 判定:
///   0            → 系统认了我们的 Type3,说明构造正确、口令哈希算对了
///   0xC000006A   → 系统说「登录失败」,说明我们的 Type3 算出的 NT 响应和口令对不上(构造有偏差)
///   0x80090308   → 系统说「令牌非法」,说明 Type3 的字节结构就不对
/// </summary>
internal static class NtlmOracle
{
    private const int SecBufferToken = 2;
    private const int ReqIntegrity = 0x00010000;
    private const int ReqConfidentiality = 0x00000010;
    private const int AuthIdentityUnicode = 0x00000002;
    private const int ContinueNeeded = 0x00090312;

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
        public static extern int DeleteSecurityContext(ref SecHandle context);

        [DllImport("secur32.dll", SetLastError = true)]
        public static extern int FreeCredentialsHandle(ref SecHandle credential);
    }

    /// <summary>跑一轮对照,返回 0 表示系统认了我们的 Type3。</summary>
    public static int Check(string user, string domain, string password, string spn)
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
        if (status != 0)
        {
            Console.WriteLine($"AcquireCredentialsHandle 0x{status:X8}");
            return 1;
        }

        try
        {
            // 生产路径的默认形状:带 SPN、带 MIC 标志、MIC 用最终会话密钥。
            var ours = new RdpNtlm(user, domain, password, Environment.MachineName)
            {
                ServicePrincipalName = spn,
            };

            var context = default(SecHandle);
            var type1out = Build([(SecBufferToken, new byte[4096])]);
            var inType1 = Build([(SecBufferToken, ours.CreateNegotiate())]);
            var code = Native.AcceptNew(ref serverCred, Null, ref inType1,
                ReqIntegrity | ReqConfidentiality, 0, out context, ref type1out, out _, out _);
            var serverType2 = Take(type1out, 0);
            if (code != ContinueNeeded)
            {
                Console.WriteLine($"阶段一(Type1)就被拒 0x{code:X8}{Describe(code)}");
                return 1;
            }

            Console.WriteLine($"系统服务端出了 Type2({serverType2.Length} 字节)");

            var type3 = ours.CreateAuthenticate(serverType2);
            Console.WriteLine($"我们的 Type3 {type3.Length} 字节");
            Console.WriteLine($"NT 响应字段: len={ReadUInt16(type3, 20)} maxlen={ReadUInt16(type3, 22)} offset={ReadUInt32(type3, 24)}");
            Console.WriteLine($"Type3 flags: 0x{ReadUInt32(type3, 32):X8}  flags2: 0x{ReadUInt32(type3, 60):X8}");
            Console.WriteLine($"域字段: len={ReadUInt16(type3, 36)} offset={ReadUInt32(type3, 40)}");
            Console.WriteLine($"用户字段: len={ReadUInt16(type3, 44)} offset={ReadUInt32(type3, 48)}");
            Console.WriteLine($"工作站字段: len={ReadUInt16(type3, 52)} offset={ReadUInt32(type3, 56)}");

            var type3out = Build([(SecBufferToken, new byte[4096])]);
            var inType3 = Build([(SecBufferToken, type3)]);
            code = Native.AcceptContinue(ref serverCred, ref context, ref inType3,
                ReqIntegrity | ReqConfidentiality, 0, Null, ref type3out, out _, out _);

            Console.WriteLine($"判定: 0x{code:X8}{Describe(code)}");
            if (code == 0)
                Console.WriteLine("★ 我们的 Type3 被系统认了 —— 构造没问题,口径令和服务端不一致");
            else if (code == unchecked((int)0xC000006A))
                Console.WriteLine("→ 系统说登录失败:我们算出的 NT 响应和给定口令对不上,Type3 构造有偏差");
            else if (code == unchecked((int)0x80090308))
                Console.WriteLine("→ 系统说令牌非法:Type3 的字节结构就不对");

            Native.DeleteSecurityContext(ref context);
            return code;
        }
        finally
        {
            Native.FreeCredentialsHandle(ref serverCred);
            Marshal.FreeHGlobal(identity.UserName);
            Marshal.FreeHGlobal(identity.Domain);
            Marshal.FreeHGlobal(identity.Password);
        }
    }

    private static ushort ReadUInt16(byte[] data, int offset) =>
        (ushort)(data[offset] | (data[offset + 1] << 8));

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    private static string Describe(int code) => code switch
    {
        0 => "(收下了)",
        unchecked((int)0x80090308) => "(SEC_E_INVALID_TOKEN:令牌非法)",
        unchecked((int)0x8009030C) => "(SEC_E_ILLEGAL_MESSAGE:消息非法)",
        unchecked((int)0x8009030F) => "(SEC_E_MESSAGE_ALTERED:消息被改)",
        unchecked((int)0x80090331) => "(SEC_E_ALGORITHM_MISMATCH:算法不匹配)",
        unchecked((int)0xC000006A) => "(登录失败:用户名或口令不对)",
        unchecked((int)0xC000006D) => "(登录失败:用户名或口令不对)",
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
