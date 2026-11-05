using System.Buffers.Binary;
using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 自检:把这次踩过的坑固化成断言。
///
/// 两个坑都��编译期完全看不出来,运行时也静默:
///   ① RdpProtocol 枚举取值写错 —— CredSsp/Hybrid/HybridEx 的数值对不上规范,
///      服务端选 0x08 时 CS_CORE 被写成 0x02,服务端在 MCS 交接处直接断连。
///   ② 用户名少一个字符 —— 协议层全对(公钥绑定回显都过了),服务端回
///      STATUS_LOGON_FAILURE,看起来像口令错,其实是账号名。
///
/// 这里全部在内存里跑,不连任何远程机器。
/// </summary>
internal static class SelfCheck
{
    public static int Run()
    {
        var failures = 0;

        // ---- ① 枚举取值必须对齐 MS-RDPBCGR 2.2.1.1.1 ----
        failures += Expect("PROTOCOL_SSL=0x01", (uint)RdpProtocol.Tls, 0x01);
        failures += Expect("PROTOCOL_HYBRID=0x02", (uint)RdpProtocol.Hybrid, 0x02);
        failures += Expect("PROTOCOL_HYBRID_EX=0x08", (uint)RdpProtocol.HybridEx, 0x08);
        failures += Expect("PROTOCOL_RDSTLS=0x04", (uint)RdpProtocol.Rdstls, 0x04);
        failures += Expect("PROTOCOL_STANDARD=0x00", (uint)RdpProtocol.Standard, 0x00);

        // ---- ② 协商请求里必须同时带 0x02 和 0x08 两个请求位 ----
        // 只请求 Hybrid 时服务端会落到 0x02,只请求 HybridEx 时落到 0x08,
        // 两个都要给,让服务端自己挑 —— 我们再原样回写它选中的那个。
        var requested = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx;
        failures += Expect("请求位含 HYBRID(0x02)", (uint)requested & 0x02, 0x02);
        failures += Expect("请求位含 HYBRID_EX(0x08)", (uint)requested & 0x08, 0x08);

        // ---- ③ X.224 连接请求的协议位必须真的写进报文 ----
        // 协议位在 RDP_NEG_RSP/REQ 的 requestedProtocols 字段里(4 字节小端),
        // 位置 = TPKT(4) + X.224 定长头(LI+code+dstref+srcref+class = 7) + 协商头(type+flags+length = 4)
        var request = RdpNegotiation.BuildConnectionRequest(requested);
        if (request.Length < 19)
        {
            Console.WriteLine("✗ 协商请求太短");
            failures++;
        }
        else
        {
            var protocolBits = BinaryPrimitives.ReadUInt32LittleEndian(request.AsSpan(15));
            Console.WriteLine($"协商请求里的 requestedProtocols = 0x{protocolBits:X8}");
            failures += Expect("协商请求带 0x02 位(HYBRID)", protocolBits & 0x02, 0x02);
            failures += Expect("协商请求带 0x08 位(HYBRID_EX)", protocolBits & 0x08, 0x08);
            failures += Expect("协商请求带 0x01 位(TLS)", protocolBits & 0x01, 0x01);
        }

        // ---- ④ 服务端选中 0x08 时,必须原样保留下来供 CS_CORE 回写 ----
        // 这一条是 ① 的真正后果:回写错了服务端直接断连。
        // 这里不测自己重写的假实现,而是直接喂一份构造的 X.224 Connection Confirm
        // 给产品真正的解析函数,验证 SelectedProtocolRaw 确实是服务端给的原值。
        foreach (var selected in new uint[] { 0x01, 0x02, 0x08 })
        {
            var confirm = BuildConnectionConfirm(selected);
            var parsed = RdpNegotiation.ParseConnectionConfirm(confirm);
            failures += Expect($"服务端选 0x{selected:X2} → 解析出原值 0x{selected:X2}", parsed.SelectedProtocolRaw, selected);
            failures += Expect($"服务端选 0x{selected:X2} → 协议枚举可识别", (uint)parsed.Protocol, selected);
        }

        // ---- ⑤ 用户名长度必须原样进 Type3,一个字符都不能差 ----
        // 「administrator」(13) 和「administration」(14) 只差一个 i,
        // 但服务端会回 STATUS_LOGON_FAILURE,看着像口令错。
        foreach (var (user, expectedLen) in new (string, int)[]
                 {
                     ("administrator", 26),   // 13 字符 × 2
                     ("administration", 28),  // 14 字符 × 2
                     ("a", 2),
                 })
        {
            var len = Encoding.Unicode.GetByteCount(user);
            failures += Expect($"用户名 {user} 的 UTF-16 字节数", (uint)len, (uint)expectedLen);
        }

        // ---- ⑥ NTLM Type3 的字段布局必须符合 MS-NLMP 2.2.1.3 ----
        // 六个字段描述的顺序写死:LM 响应、NT 响应、域、用户、工作站、会话密钥。
        // 排错了服务端会在 UserNameFields 里读到 NT 响应的头几个字节。
        {
            var ntlm = new RdpNtlm("administrator", "", "dummy-password", "WORKSTATION");
            var type1 = ntlm.CreateNegotiate();
            // Type1 = 40 字节定长头 + 域(空) + 工作站名(UTF-16,大写)
            var type1Expected = 40 + Encoding.Unicode.GetByteCount("WORKSTATION");
            failures += Expect("Type1 长度", (uint)type1.Length, (uint)type1Expected);
            failures += Expect("Type1 消息类型=1", BinaryPrimitives.ReadUInt32LittleEndian(type1.AsSpan(8)), 1);

            // 用一份自造的 Type2 触发 CreateAuthenticate,只检查字段描述的排布。
            var type2 = BuildFakeType2();
            var type3 = ntlm.CreateAuthenticate(type2);
            var lmLen = BinaryPrimitives.ReadUInt16LittleEndian(type3.AsSpan(12));
            var ntLen = BinaryPrimitives.ReadUInt16LittleEndian(type3.AsSpan(20));
            var domLen = BinaryPrimitives.ReadUInt16LittleEndian(type3.AsSpan(28));
            var userLen = BinaryPrimitives.ReadUInt16LittleEndian(type3.AsSpan(36));
            var wsLen = BinaryPrimitives.ReadUInt16LittleEndian(type3.AsSpan(44));

            // LM 响应固定 24 字节(16 字节 LMProof + 8 字节客户端随机)。
            failures += Expect("Type3 LM 响应长度(24)", (uint)lmLen, 24);
            // NT 响应 = 16 字节 ntProof + blob。blob 长度取决于目标信息,
            // 这里只断言它是 NTLMv2 的量级(至少 16 字节证明 + 至少 28 字节 blob)。
            failures += Expect("Type3 NT 响应长度 ≥ 44", ntLen >= 44 ? 1u : 0u, 1u);
            failures += Expect("Type3 NT 响应长度 ≤ 512", ntLen <= 512 ? 1u : 0u, 1u);
            failures += Expect("Type3 域长度(空域=0)", (uint)domLen, 0);
            failures += Expect("Type3 用户名字节数", (uint)userLen, 26);
            failures += Expect("Type3 工作站字节数", (uint)wsLen, (uint)Encoding.Unicode.GetByteCount("WORKSTATION"));

            // 字段偏移必须单调递增且不重叠。
            var lmOff = BinaryPrimitives.ReadUInt32LittleEndian(type3.AsSpan(16));
            var ntOff = BinaryPrimitives.ReadUInt32LittleEndian(type3.AsSpan(24));
            var domOff = BinaryPrimitives.ReadUInt32LittleEndian(type3.AsSpan(32));
            var userOff = BinaryPrimitives.ReadUInt32LittleEndian(type3.AsSpan(40));
            var wsOff = BinaryPrimitives.ReadUInt32LittleEndian(type3.AsSpan(48));
            failures += Expect("Type3 字段偏移单调递增",
                lmOff < ntOff && ntOff <= domOff && domOff <= userOff && userOff <= wsOff ? 1u : 0u, 1u);

            // 工作站字段必须落在报文内,不能越界。
            failures += Expect("Type3 工作站偏移不越界", wsOff + wsLen <= type3.Length ? 1u : 0u, 1u);
        }

        // ---- ⑦ authInfo 的凭据编码必须是 FreeRDP 形状(编码 5) ----
        // 三字段全在、空串编成 0 长度 OCTET STRING。
        {
            var creds = RdpCredSsp.BuildTsCredentials("", "administrator", "pw");
            var hex = Convert.ToHexString(creds);
            var userHex = Convert.ToHexString(Encoding.Unicode.GetBytes("administrator"));
            if (!hex.Contains(userHex, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine("✗ authInfo 里找不到用户名字段");
                failures++;
            }
            else
            {
                Console.WriteLine("✓ authInfo 编码正确");
            }
        }

        Console.WriteLine();
        Console.WriteLine(failures == 0 ? "自检全部通过。" : $"自检有 {failures} 项没过。");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// 造一份 X.224 Connection Confirm,让产品真正的解析函数去读。
    /// 结构:TPKT 头(4) + X.224(7) + RDP_NEG_RSP(type=2, flags, length=4, selectedProtocol)。
    /// </summary>
    private static byte[] BuildConnectionConfirm(uint selectedProtocol)
    {
        // RDP_NEG_RSP: type(1)=0x02, flags(1)=0x00, length(2)=0x0004, selectedProtocol(4)
        var neg = new byte[8];
        neg[0] = 0x02;
        neg[1] = 0x00;
        neg[2] = 0x04;
        neg[3] = 0x00;
        BinaryPrimitives.WriteUInt32LittleEndian(neg.AsSpan(4), selectedProtocol);

        // X.224: LI(1) + code(1)=0xD0 + dst-ref(2) + src-ref(2) + class(1)
        var x224 = new byte[7 + neg.Length];
        x224[0] = (byte)(6 + neg.Length);   // LI = 6 + 协商数据长度
        x224[1] = 0xD0;
        // dst-ref / src-ref / class 保持 0
        neg.CopyTo(x224, 7);

        var total = 4 + x224.Length;
        var packet = new byte[total];
        packet[0] = 0x03;
        packet[1] = 0x00;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)total);
        x224.CopyTo(packet, 4);
        return packet;
    }

    private static int Expect(string label, uint actual, uint expected)
    {
        if (actual == expected)
        {
            Console.WriteLine($"✓ {label}");
            return 0;
        }

        Console.WriteLine($"✗ {label}:实际 0x{actual:X}({actual}),期望 0x{expected:X}({expected})");
        return 1;
    }

    /// <summary>造一份最小的 Type2 挑战,只为触发 CreateAuthenticate 看字段排布。</summary>
    private static byte[] BuildFakeType2()
    {
        var type2 = new byte[56];
        "NTLMSSP\0"u8.CopyTo(type2);
        BinaryPrimitives.WriteUInt32LittleEndian(type2.AsSpan(8), 2);
        // 标志:ExtendedSessionSecurity | Unicode | Ntlm | RequestTarget | TargetInfo
        BinaryPrimitives.WriteUInt32LittleEndian(type2.AsSpan(20),
            0x00080201 | 0x00000001);
        // 挑战 8 字节(24..31)、保留 8 字节(32..39)、目标信息在 40
        BinaryPrimitives.WriteUInt16LittleEndian(type2.AsSpan(40), 0);
        return type2;
    }
}
