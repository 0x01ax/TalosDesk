using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using RdpProbe;

// ����:
// �� �����Լ���� X.224 ���������ֽڶԲ���(���� MS-RDPBCGR ���������ֽڱ�);
// �� �����ٷ������һ�� TCP �� Э�� �� TLS �� ָ��У�����������;
// �� ��ȥ������ 3389,������˵���Ҫ��ʲô��ȫ�㡣
//
// ���⼸��ʵ��ģʽ:
//   credssp <host> <port> <user> <password> [domain]  ���� �� CredSSP �ߵ���
//   nego    <host> <port> <user> <password>           ���� SPNEGO ��װ��ʽ����ʵ��
//   spnego  <host> <user> <password>                  ���� �ñ��� SSPI ��һ������������
//   selftest                                          ���� �� MS-NLMP �Ĺٷ�ʸ��У���ϣʵ��
//   ntlm    <host> <port> <user> <password> <mode>     ���� Type1/Type3 �ֲ�����(mine/sspi3/sspi)
//   type3   <host> <port> <user> <password>           ���� ���ֶαȶ� SSPI �����е� Type3
//   pk      <host> <port> <user> <password>           ���� ��ϵͳ�� Wrap ð�� pubKeyAuth
//   pkx     <host> <port> <user> <password> <n>       ���� pubKeyAuth �����ı���ɨ��
//   sspi    <host> <port> <user> <password>           ���� ȫ��ϵͳ SSPI ���� CredSSP,������ϵ
//   mic     <host> <port> <user> <password> <n>       ���� �� mechListMIC ��ʱ�����
//   tap     <host> <port> <user> <password>           ���� TLS ��¼���ֽ���ӡ
//   oracle  <user> <password> [domain]                 ���� ���� SSPI ����,�� NTLM �ܷ��Ƿ�� Windows һ��
//   loopback <user> <password> [domain]                ���� SSPI �Ե��ͻ���+�����,ȡ Windows �ܷ�����׼��

if (args.Length >= 1 && args[0] == "selftest")
    return NtlmSelfTest();

// ���� NTLM �ܷ����̨:������,��ϵͳ SSPI ��������������Լ�����Կ������
if (args.Length >= 1 && args[0] == "oracle")
    return RdpProbe.SspiOracle.Run(args.Length > 1 ? args[1] : "administrator",
        args.Length > 2 ? args[2] : "", args.Length > 3 ? args[3] : "");

// ���ػػ�:��ϵͳ SSPI �Լ���һ�� NTLM,������������ֽڵ���׼�𰸷����ŷ���
if (args.Length >= 1 && args[0] == "loopback")
    return RdpProbe.SspiLoopback.Run(args.Length > 1 ? args[1] : "administrator",
        args.Length > 2 ? args[2] : "", args.Length > 3 ? args[3] : "");

if (args.Length >= 5 && args[0] == "ntlm")
    return LiveNtlm(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? args[5] : "mine");

if (args.Length >= 5 && args[0] == "type3")
    return CompareType3(args[1], int.Parse(args[2]), args[3], args[4]);

if (args.Length >= 5 && args[0] == "pk")
    return SystemWrap(args[1], int.Parse(args[2]), args[3], args[4]);

if (args.Length >= 5 && args[0] == "pkx")
    return PubKeyVariants(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? int.Parse(args[5]) : 0);

if (args.Length >= 5 && args[0] == "sspi")
    return SspiFull(args[1], int.Parse(args[2]), args[3], args[4]);

// ϵͳ SSPI �� SPNEGO ����ԭ��͸��,��һ�� Windows �ͻ��˵ı걾
if (args.Length >= 5 && args[0] == "sspi2")
    return SspiRaw(args[1], int.Parse(args[2]), args[3], args[4]);

// SSPI ���� + SSPI Wrap,���� Type3 �� pubKeyAuth �ϳ�һ��(v95 �ṹ),
// �˵�����֤���� Windows �Լ�����ֽ��ܲ����ߵ� errorCode=0��������λ���������ǵ�
// NTLM ����/�ܷⲻ��,����Э��ʱ���������⡣
if (args.Length >= 5 && args[0] == "sspi3")
    return SspiCombined(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? args[5] : "",
        args.Length > 6 ? args[6] : "");

// ֻ�� X.224 Э��:ʵ�����˵���Ҫ�����ְ�ȫ��(1=SSL / 2=HYBRID / 8=HYBRID_EX,�ɵ���)��
if (args.Length >= 4 && args[0] == "neg")
    return NegOnly(args[1], int.Parse(args[2]), uint.Parse(args[3]));

// �� TLS(���� NLA):��֤����˽��� SSL-only,�� TLS �󱣳����ӵ� MCS(NLA ��ѡ)��
if (args.Length >= 3 && args[0] == "tls")
    return TlsOnly(args[1], int.Parse(args[2]));

// SSL + TLS �� MCS Connect Initial,�� Connect Response(��֤ MCS ��֡��ȷ)��
if (args.Length >= 3 && args[0] == "mcs")
    return McsProbe(args[1], int.Parse(args[2]));

// ���� MCS �� Client Info(��ƾ��),���������һ�� PDU(Licensing / Demand Active)��
if (args.Length >= 5 && args[0] == "info")
    return InfoProbe(args[1], int.Parse(args[2]), args[3], args[4]);

// ����Э��:�յ� Demand Active ��� Confirm Active + Synchronize/Control/Font List,
// ��������Ƿ�ʼ�·�λͼ���¡��� 5 �������ǰ�ȫͷ����(0=���� / 1=08 00 / 2=00 00)��
if (args.Length >= 5 && args[0] == "caps")
    return CapsProbe(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? int.Parse(args[5]) : 0);

// �˵��˳�����:����Э�� + FastPath λͼ����,�����һ�� PNG��
if (args.Length >= 5 && args[0] == "screen")
    return ScreenProbe(args[1], int.Parse(args[2]), args[3], args[4],
        args.Length > 5 ? int.Parse(args[5]) : 20, args.Length > 6 ? args[6] : "screen.png");

// �����¼�:���浽���ע�����/���̶���,�ٰѻ������������������û����Ӧ��
// �� 8 �������Ƕ���:click / double / right / key
if (args.Length >= 5 && args[0] == "input")
    return ScreenProbe(args[1], int.Parse(args[2]), args[3], args[4],
        args.Length > 5 ? int.Parse(args[5]) : 15, args.Length > 6 ? args[6] : "input.png",
        args.Length > 7 ? args[7] : "double");

// ��Ʒ·������ͷ��֤:ֱ���� TalosDesk.Rdp.RdpClient ��,�� RemoteFrame ƴ�������� PNG��
// ��֤�ľ��Ǵ������ճԵ����ֽ�,������̽���Լ���дһ�ס�
if (args.Length >= 5 && args[0] == "client")
    return ClientProbe(args[1], int.Parse(args[2]), args[3], args[4],
        args.Length > 5 ? int.Parse(args[5]) : 15, args.Length > 6 ? args[6] : "client.png",
        args.Length > 7 ? args[7] : "none",
        args.Length > 8 ? int.Parse(args[8]) : 0, args.Length > 9 ? int.Parse(args[9]) : 0,
        args.Length > 10 && args[10] == "tls");

// ��������� TLS ֤��(��������ʱ���ζ���,���꼴ɾ),�� 4 �������� DER ����·����
if (args.Length >= 3 && args[0] == "cert")
    return CertDump(args[1], int.Parse(args[2]), args.Length > 3 ? args[3] : "server.cer");

// ���׼�ɼ�:����ϵͳ credssp.dll �³���ʵ Windows CredSSP �ͻ��˵����ֽ� TSRequest��
if (args.Length >= 5 && args[0] == "cap")
    return RdpProbe.CredSspCapture.Run(args[1], int.Parse(args[2]), args[3], args[4]);

if (args.Length >= 5 && args[0] == "mic")
    return MicVariants(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? int.Parse(args[5]) : 0);

if (args.Length >= 5 && args[0] == "tap")
    return TapWire(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? int.Parse(args[5]) : 0);

if (args.Length >= 5 && args[0] == "credssp")
    return LiveCredSsp(args[1], int.Parse(args[2]), args[3], args[4], args.Length > 5 ? args[5] : "");

// ��Կ��/ƾ�ݱ����ʵ�鿪��ɨ��:pv <host> <port> <user> <pwd> <variant> [domain]
if (args.Length >= 5 && args[0] == "pv")
    return LiveCredSsp(args[1], int.Parse(args[2]), args[3], args[4],
        args.Length > 6 ? args[6] : "",
        args.Length > 5 ? int.Parse(args[5]) : 0);

if (args.Length >= 5 && args[0] == "nego")
    return ExperimentNegotiate(args[1], int.Parse(args[2]), args[3], args[4],
        args.Length > 5 ? int.Parse(args[5]) : -1);

if (args.Length >= 4 && args[0] == "spnego")
    return DumpSspiToken(args[1], args[2], args[3]);

var failures = 0;

Console.WriteLine("== �� X.224 ���������ֽ�");
var request = RdpNegotiation.BuildConnectionRequest(RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx);
var expected = new byte[]
{
    0x03, 0x00, 0x00, 0x13, 0x0E, 0xE0, 0x00, 0x00, 0x00, 0x00, 0x00,
    0x01, 0x00, 0x08, 0x00, 0x0B, 0x00, 0x00, 0x00,
};
var bytesOk = request.SequenceEqual(expected);
Console.WriteLine($"{Convert.ToHexString(request)} һ��={bytesOk}");
if (!bytesOk)
    failures++;

// ˳����һ�½���:��һ�����͵ķ����ȷ�ϰ�(ѡ Hybrid)ι��ȥ��
var confirm = new byte[]
{
    0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
    0x02, 0x00, 0x08, 0x00, 0x08, 0x00, 0x00, 0x00,
};
var parsed = RdpNegotiation.ParseConnectionConfirm(confirm);
var parseOk = parsed.X224Code == 0xD0 && parsed.Protocol == RdpProtocol.Hybrid && !parsed.IsFailure;
Console.WriteLine($"����ȷ�ϰ�:code=0x{parsed.X224Code:X2} protocol={parsed.Protocol} ��ȷ={parseOk}");
if (!parseOk)
    failures++;

// ʧ�ܰ�(Ҫ�� CredSSP ������)��
var failurePacket = new byte[]
{
    0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
    0x03, 0x00, 0x08, 0x00, 0x05, 0x00, 0x00, 0x00,
};
var parsedFailure = RdpNegotiation.ParseConnectionConfirm(failurePacket);
var failureOk = parsedFailure.Failure == RdpNegotiationFailure.HybridRequiredByServer;
Console.WriteLine($"�����ܾ���:failure={parsedFailure.Failure} ��ȷ={failureOk}");
if (!failureOk)
    failures++;

Console.WriteLine();
Console.WriteLine("== �� ���ؼٷ����(�˿� 13389)");
failures += await RunFakeServer();

Console.WriteLine();
Console.WriteLine("== �� �������� 3389");
failures += RealServer("127.0.0.1", 3389, RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx, expectReject: false);
// ֻ�� TLS ʱ Windows ���(ʧ���� 5 = Ҫ�� CredSSP),������֤�ܾ�·����
failures += RealServer("127.0.0.1", 3389, RdpProtocol.Tls, expectReject: true);

Console.WriteLine();
Console.WriteLine(failures == 0 ? "ȫ��ͨ��" : $"ʧ�� {failures} ��");
return failures;

// ---- ��ϣʵ�ֵĹٷ�ʸ���Լ�(MS-NLMP 4.2.4.1.1) ----
static int NtlmSelfTest()
{
    var failures = 0;

    // MD4 ��������׼ʸ����NT ��ϣ���� MD4(UTF-16LE(����)),���µ� MD4 ��һ���ַ�ȫ�̴��
    var vectors = new (string Input, string Expected)[]
    {
        ("", "31D6CFE0D16AE931B73C59D7E0C089C0"),
        ("abc", "A448017AAF21D8525FC10AE87AA6729D"),
        ("12345678901234567890123456789012345678901234567890123456789012345678901234567890",
            "E33B4DDC9C38F2199C3E7B164FCC0536"),
    };

    foreach (var (input, expected) in vectors)
    {
        var actual = Convert.ToHexString(RdpNtlm.ComputeNtHash(input));
        var ok = actual == expected;
        if (!ok)
            failures++;
        Console.WriteLine($"MD4(\"{input[..Math.Min(input.Length, 12)]}...\") = {actual} ���� {expected} {(ok ? "?" : "?")}");
    }

    // NTOWFv2 �ٷ�ʸ��:User / Domain / Password => 0C868A403BFD7A93A3001EF22EF02E3F
    var key = Convert.ToHexString(RdpNtlm.ComputeResponseKey("User", "Domain", "Password"));
    var keyOk = key == "0C868A403BFD7A93A3001EF22EF02E3F";
    if (!keyOk)
        failures++;
    Console.WriteLine($"NTOWFv2(User,Domain,Password) = {key} ���� 0C868A403BFD7A93A3001EF22EF02E3F {(keyOk ? "?" : "?")}");

    Console.WriteLine(failures == 0 ? "��ϣʵ���Լ�ͨ��" : $"�Լ�ʧ�� {failures} ��");
    return failures;
}

// ---- �ֲ�����:Type1 / Type3 �ֱ���˭,���֡�ƾ�ݲ��ԡ��롸����ƴ��� ----
// mode: mine(����������) / sspi3(���� Type1 + ϵͳ�� Type3) / sspi(ȫ��ϵͳ)
static int NegOnly(string host, int port, uint protocols)
{
    using var client = new TcpClient();
    if (!client.ConnectAsync(host, port).Wait(TimeSpan.FromSeconds(10)))
    {
        Console.WriteLine($"TCP {host}:{port} ��ʱ");
        return 1;
    }
    var stream = client.GetStream();
    stream.ReadTimeout = 10000;
    var cr = RdpNegotiation.BuildConnectionRequest((RdpProtocol)protocols);
    Console.WriteLine($"offer 0x{protocols:X2} ���� {cr.Length} �ֽ�: {Convert.ToHexString(cr)}");
    stream.Write(cr, 0, cr.Length);
    stream.Flush();
    byte[] confirm;
    try { confirm = RdpConnection.ReadTpkt(stream); }
    catch (Exception ex) { Console.WriteLine($"��ȷ��ʧ�� {ex.GetType().Name}: {ex.Message}"); return 1; }
    Console.WriteLine($"ȷ�� {confirm.Length} �ֽ�: {Convert.ToHexString(confirm)}");
    var r = RdpNegotiation.ParseConnectionConfirm(confirm);
    Console.WriteLine($"X224Code=0x{r.X224Code:X2} Protocol=0x{(int)r.Protocol:X} ({RdpNegotiation.Describe(r.Protocol)}) " +
                      $"Failure={(r.Failure is null ? "��" : RdpNegotiation.Describe(r.Failure.Value))} ExtClientData={r.ExtendedClientData}");
    client.Close();
    return 0;
}

static int TlsOnly(string host, int port)
{
    try
    {
        using var conn = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Tls,
            TimeoutSeconds = 10,
            Log = Console.WriteLine,
        });
        Console.WriteLine($"Э�̵� {RdpNegotiation.Describe(conn.Result.Protocol)},֤�� {conn.ServerCertificate?.Subject}");
        try
        {
            var buf = new byte[4096];
            conn.Stream.ReadTimeout = 5000;
            var n = conn.Stream.Read(buf, 0, buf.Length);
            Console.WriteLine(n <= 0
                ? "����������ر� = ��ȻҪ�� NLA(?)"
                : $"������������� {n} �ֽ�: {Convert.ToHexString(buf, 0, n)}");
        }
        catch (IOException)
        {
            Console.WriteLine("�� ��ȡ��ʱ�����ӱ��ִ� = ������ѽ��ܴ� TLS�����ȿͻ��˷� MCS(NLA ��ǿ��,����)");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ʧ�� {ex.GetType().Name}: {ex.Message}");
    }
    return 0;
}

static int CertDump(string host, int port, string path)
{
    try
    {
        using var conn = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 10,
            Log = Console.WriteLine,
        });
        var cert = conn.ServerCertificate;
        if (cert is null)
        {
            Console.WriteLine("no cert");
            return 1;
        }
        File.WriteAllBytes(path, cert.GetRawCertData());
        Console.WriteLine($"subject={cert.Subject}");
        Console.WriteLine($"issuer={cert.Issuer}");
        Console.WriteLine($"notBefore={cert.NotBefore} notAfter={cert.NotAfter}");
        Console.WriteLine($"thumb(sha1)={cert.Thumbprint}");
        foreach (var ext in cert.Extensions)
        {
            if (ext is X509EnhancedKeyUsageExtension eku)
                Console.WriteLine($"eku={string.Join(",", eku.EnhancedKeyUsages.Cast<Oid>().Select(o => o.FriendlyName ?? o.Value))}");
            if (ext.Oid?.Value == "2.5.29.17")
                Console.WriteLine($"san={ext}");
        }
        Console.WriteLine($"wrote {path} {new FileInfo(path).Length} bytes");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"failed {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

static int McsProbe(string host, int port)
{
    try
    {
        return RunMcsSequence(host, port) ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ʧ�� {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

static bool RunMcsSequence(string host, int port)
{
    using var conn = RdpConnection.Connect(new RdpConnectOptions
    {
        Host = host,
        Port = port,
        RequestedProtocols = RdpProtocol.Tls,
        TimeoutSeconds = 10,
        Log = Console.WriteLine,
    });
    conn.Stream.ReadTimeout = 8000;

    HandshakeMcs(conn);
    Console.WriteLine("�� MCS ��ȫ����ͨ(Connect / Erect Domain / Attach User / Channel Join)");
    return true;
}

/// <summary>���� MCS �Ĳ�(Connect / Erect Domain / Attach User / Channel Join),����ͨ����Ϣ�� userId��</summary>
static (RdpMcs.McsConnectInfo Info, ushort UserId) HandshakeMcs(RdpConnection conn)
{
    // �� MCS Connect Initial �� Connect Response
    var initial = RdpMcs.BuildConnectInitial(1024, 768);
    Console.WriteLine($"�� �� Connect Initial {initial.Length} �ֽ�(�� X.224 ͷ)");
    conn.WriteTpkt(initial);
    var connectResponse = RdpConnection.ReadTpkt(conn.Stream);
    var info = RdpMcs.ParseConnectResponse(connectResponse);
    Console.WriteLine($"   �� Connect Response({connectResponse.Length} �ֽ�): {info}");
    if (info.Result != 0)
        throw new InvalidOperationException("Connect Response ������ 0");

    // �� Erect Domain Request(����˲���ȷ��)
    conn.WriteTpkt(RdpMcs.BuildErectDomainRequest());
    Console.WriteLine("�� �� Erect Domain Request(04 01 00 01 00)");

    // �� Attach User Request �� Attach User Confirm
    var attachUser = RdpMcs.BuildAttachUserRequest();
    conn.WriteTpkt(attachUser);
    Console.WriteLine($"�� �� Attach User Request {attachUser.Length} �ֽ�: {Convert.ToHexString(attachUser)}");
    var attachConfirm = RdpConnection.ReadTpkt(conn.Stream);
    Console.WriteLine($"   Attach User Confirm {attachConfirm.Length} �ֽ�: {Convert.ToHexString(attachConfirm)}");
    var userId = RdpMcs.ParseAttachUserConfirm(attachConfirm);
    Console.WriteLine($"   �� userId = {userId} (0x{userId:X4})");

    // �� ���淶˳�����ͨ��:�� user ͨ��(���� Attach User Confirm),
    //    �� I/O ͨ��,������̬����ͨ����
    var targets = new List<ushort> { userId, info.IoChannelId };
    targets.AddRange(info.VirtualChannels);
    foreach (var channelId in targets)
    {
        var join = RdpMcs.BuildChannelJoinRequest(userId, channelId);
        conn.WriteTpkt(join);
        var joinConfirm = RdpConnection.ReadTpkt(conn.Stream);
        var ok = joinConfirm.Length >= 12 && joinConfirm[^2] == (byte)(channelId >> 8) && joinConfirm[^1] == (byte)channelId;
        Console.WriteLine($"�� Channel Join {channelId}: {(ok ? "?" : "?")} {Convert.ToHexString(joinConfirm)}");
    }

    return (info, userId);
}

/// <summary>MCS ��ͨ�� Client Info(��ƾ��),�ٰѷ���˺���֡ȫ�� dump ������</summary>
static int InfoProbe(string host, int port, string user, string password)
{
    try
    {
        using var conn = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Tls,
            TimeoutSeconds = 10,
            Log = Console.WriteLine,
        });
        conn.Stream.ReadTimeout = 5000;

        var (info, userId) = HandshakeMcs(conn);

        // �� TLS ��û�� RC4 ��ȫ����,ֱ���� Client Info��
        var clientInfo = RdpClientInfo.Build("", user, password);
        conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId, clientInfo));
        Console.WriteLine($"�� �� Client Info PDU {clientInfo.Length} �ֽ�(�û� {user},INFO_AUTOLOGON)");

        for (var n = 1; n <= 8; n++)
        {
            byte[] pdu;
            try { pdu = RdpConnection.ReadTpkt(conn.Stream); }
            catch (Exception ex) { Console.WriteLine($"   (�� {n} ֡û������: {ex.GetType().Name})"); break; }
            DumpServerPdu(n, pdu);
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ʧ�� {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
    return 0;
}

static void DumpServerPdu(int index, byte[] pdu)
{
    Console.WriteLine($"   �� �� {index} ֡ {pdu.Length} �ֽ�: {Convert.ToHexString(pdu)}");
    if (pdu.Length <= 7) return;
    if (pdu[7] == 0x21)
    {
        Console.WriteLine("      [MCS Disconnect Provider Ultimatum]");
        return;
    }

    var rdp = RdpMcs.StripServerEnvelope(pdu);
    if (rdp.Length >= 4)
        TryDescribeShareControl("�ް�ȫͷ", rdp);
    if (rdp.Length >= 8)
        TryDescribeShareControl("�а�ȫͷ", rdp[4..]);
}

static void TryDescribeShareControl(string label, byte[] data)
{
    if (data.Length < 4) return;
    int totalLength = data[0] | (data[1] << 8);
    int pduType = data[2] | (data[3] << 8);
    if (totalLength < 4 || totalLength > data.Length) return;
    Console.WriteLine($"      [{label}] totalLength={totalLength} pduType=0x{pduType:X4} {PduTypeName(pduType)}");
}

static string PduTypeName(int pduType) => pduType switch
{
    0x0001 => "Demand Active",
    0x0003 => "Confirm Active",
    0x0006 => "Deactivate All",
    0x0007 => "Data",
    0x000A => "Server Redirection",
    0x000B => "Enhanced Security",
    _ => "δ֪(���ܲ��ǹ������ͷ)",
};

/// <summary>
/// ����Э��̽��:MCS + Client Info ֮��� Demand Active,�� Confirm Active ������
/// Synchronize / Control(Cooperate) / Control(Request Control) / Font List,
/// Ȼ��ѷ���˺���֡(��λͼ����)ȫ�� dump ������
/// </summary>
static int CapsProbe(string host, int port, string user, string password, int securityHeaderVariant)
{
    try
    {
        using var conn = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Tls,
            TimeoutSeconds = 10,
            Log = Console.WriteLine,
        });
        conn.Stream.ReadTimeout = 20000;

        var (info, userId) = HandshakeMcs(conn);

        var clientInfo = RdpClientInfo.Build("", user, password);
        conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId, clientInfo));
        Console.WriteLine($"�� �� Client Info PDU {clientInfo.Length} �ֽ�(�û� {user}),��ȫͷ����={securityHeaderVariant}");

        var confirmed = false;
        for (var n = 1; n <= 24; n++)
        {
            byte[] pdu;
            try { pdu = RdpConnection.ReadTpkt(conn.Stream); }
            catch (Exception ex)
            {
                Console.WriteLine($"   (�� {n} ֡û������: {ex.GetType().Name}: {ex.Message})");
                break;
            }

            var rdp = RdpMcs.StripServerEnvelope(pdu);
            Console.WriteLine($"   �� �� {n} ֡ {pdu.Length} �ֽ� / �غ� {rdp.Length} �ֽ�: {Head(rdp, 40)}");
            if (pdu.Length <= 160)
                Console.WriteLine($"      ��֡: {Convert.ToHexString(pdu)}");

            if (!TryReadShareHeader(rdp, out var pduType, out var pduSource, out var pduType2, out _))
            {
                Console.WriteLine("      (���ǹ������ͷ:�������Ȩ/��ɲ�,����)");
                continue;
            }

            Console.WriteLine($"      pduType=0x{pduType:X4} {PduTypeName(pduType)}" +
                (pduType == RdpSharePdus.PduTypeData ? $" / pduType2=0x{pduType2:X2} {PduType2Name(pduType2)}" : "") +
                $" pduSource={pduSource}");

            if (pduType != RdpCapabilities.PduTypeDemandActive) continue;

            // �� �� Confirm Active
            var demand = RdpCapabilities.ParseDemandActive(rdp);
            Console.WriteLine($"      �� Demand Active: {demand}");

            // ���� 3 = �����������ȫ��ԭ������;���� 4 = ֻ�������ǹ����� 10 �ࡣ
            var echoAll = securityHeaderVariant == 3;
            var echoFiltered = securityHeaderVariant == 4;
            var headerVariant = echoAll || echoFiltered ? 0 : securityHeaderVariant;
            byte[] confirm;
            if (echoAll)
            {
                confirm = RdpCapabilities.BuildConfirmActiveEcho(userId, demand.ShareId, pduSource,
                    demand.CapabilityTypes.Length, RdpCapabilities.ExtractCapabilityBytes(rdp), 0);
            }
            else if (echoFiltered)
            {
                var (caps, count) = RdpCapabilities.FilterCapabilityBytes(rdp, RdpCapabilities.AdvertisedTypes);
                confirm = RdpCapabilities.BuildConfirmActiveEcho(userId, demand.ShareId, pduSource, count, caps, 0);
                Console.WriteLine($"      ����˰�������({count} ��, {caps.Length} �ֽ�)");
                DumpCapabilitySets(caps);
            }
            else if (securityHeaderVariant >= 30)
            {
                // 30+: ȫ�����÷����ȡֵ,ֻ�����ǹ��ĵĸ����ֶ���΢����
                var serverCaps = RdpCapabilities.FilterCapabilityBytes(rdp, RdpCapabilities.AdvertisedTypes);
                var mine = RdpCapabilities.BuildCapabilitySets(1024, 768);
                var merged = ReplaceCapabilitySets(mine, serverCaps.Caps, RdpCapabilities.AdvertisedTypes);
                switch (securityHeaderVariant)
                {
                    case 30:   // ���� Input,ֻ�� inputFlags �ĳ� 0x0375
                        merged = ReplaceCapabilitySets(merged, mine, [13]);
                        merged = PatchSet(merged, 13, b => PutU16(b, 4, 0x0375));
                        break;
                    case 31:   // ���� Order,���� MSTSC �ķ� orderSupport �ֶ�
                        merged = ReplaceCapabilitySets(merged, mine, [3]);
                        merged = PatchSet(merged, 3, b =>
                        {
                            PutU16(b, 24, 1);      // desktopSaveXGranularity
                            PutU16(b, 26, 20);     // desktopSaveYGranularity
                            PutU16(b, 34, 0x002A); // orderFlags
                            PutU16(b, 68, 0x06A1); // textFlags
                            PutU32(b, 76, 0x38400);// desktopSaveSize
                        });
                        break;
                    case 32:   // ���� Order,ֻ�� orderFlags + textFlags
                        merged = ReplaceCapabilitySets(merged, mine, [3]);
                        merged = PatchSet(merged, 3, b =>
                        {
                            PutU16(b, 34, 0x002A);
                            PutU16(b, 68, 0x06A1);
                        });
                        break;
                    case 33:   // ���� Order,ֻ�� desktopSaveSize
                        merged = ReplaceCapabilitySets(merged, mine, [3]);
                        merged = PatchSet(merged, 3, b => PutU32(b, 76, 0x38400));
                        break;
                    case 34:   // ���� Bitmap,��λ��� 16
                        merged = ReplaceCapabilitySets(merged, mine, [2]);
                        merged = PatchSet(merged, 2, b => PutU16(b, 4, 16));
                        break;
                    case 35:   // ���� Bitmap,�� bitmapCompressionFlag = 1
                        merged = ReplaceCapabilitySets(merged, mine, [2]);
                        merged = PatchSet(merged, 2, b => PutU16(b, 20, 1));
                        break;
                    case 36:   // ���� Order + Input(���߶�����,��������)
                        merged = ReplaceCapabilitySets(merged, mine, [3, 13]);
                        break;
                }
                Console.WriteLine($"      ���� {securityHeaderVariant} ������:");
                DumpCapabilitySets(merged);
                confirm = RdpCapabilities.BuildConfirmActiveEcho(userId, demand.ShareId, pduSource, 10, merged, 0);
            }
            else if (securityHeaderVariant >= 10)
            {
                // 10+x = ������ x ���ɷ����ȡֵ;20+x = �������� x ���ⶼ���ɷ����ȡֵ��
                var serverCaps = RdpCapabilities.FilterCapabilityBytes(rdp, RdpCapabilities.AdvertisedTypes);
                var slot = securityHeaderVariant % 10;
                ushort[] ours = slot switch
                {
                    0 => [2],        // Bitmap
                    1 => [8],        // Pointer
                    2 => [1],        // General
                    3 => [3],        // Order
                    4 => [14, 9],    // Font + Share
                    5 => [13],       // Input
                    _ => RdpCapabilities.AdvertisedTypes,
                };
                var replaced = securityHeaderVariant < 20
                    ? ours
                    : RdpCapabilities.AdvertisedTypes.Where(t => Array.IndexOf(ours, t) < 0).ToArray();

                var mine = RdpCapabilities.BuildCapabilitySets(1024, 768);
                var merged = ReplaceCapabilitySets(mine, serverCaps.Caps, replaced);
                Console.WriteLine($"      �������������=[{string.Join(",", ours)}] (���໻�����ֵ)");
                DumpCapabilitySets(merged);
                confirm = RdpCapabilities.BuildConfirmActiveEcho(userId, demand.ShareId, pduSource,
                    10, merged, 0);
            }
            else if (securityHeaderVariant >= 40)
            {
                // 40/41 = ����������,ֻ�� General.extraFlags(��̽ FastPath ����ǲ��Ƿ���˿�����ǰ��)��
                var flags = securityHeaderVariant == 40 ? (ushort)0x0001 : (ushort)0x0003;
                var mine = RdpCapabilities.BuildCapabilitySets(1024, 768);
                var merged = PatchSet(mine, 1, b => PutU16(b, 14, flags));
                Console.WriteLine($"      ���� {securityHeaderVariant}: General.extraFlags=0x{flags:X4}");
                DumpCapabilitySets(merged);
                confirm = RdpCapabilities.BuildConfirmActiveEcho(userId, demand.ShareId, pduSource, 10, merged, 0);
            }
            else
            {
                confirm = RdpCapabilities.BuildConfirmActive(userId, demand.ShareId, pduSource, 1024, 768, 0);
                var mine = RdpCapabilities.BuildCapabilitySets(1024, 768);
                Console.WriteLine($"      ����������({mine.Length} �ֽ�)");
                DumpCapabilitySets(mine);
            }

            conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId,
                WithSecurityHeader(confirm, headerVariant)));
            Console.WriteLine($"      �� �� Confirm Active {confirm.Length} �ֽ�" +
                $"(shareId=0x{demand.ShareId:X8}, originatorID={pduSource}, PDUSource={userId}, ����={securityHeaderVariant})");

            // �� �Ự������
            var followUps = new (string Name, byte[] Pdu)[]
            {
                ("Synchronize", RdpSharePdus.BuildSynchronize(userId, demand.ShareId, userId)),
                ("Control/Cooperate", RdpSharePdus.BuildControlCooperate(userId, demand.ShareId)),
                ("Control/RequestControl", RdpSharePdus.BuildControlRequestControl(userId, demand.ShareId)),
                ("Font List", RdpSharePdus.BuildFontList(userId, demand.ShareId)),
                // ������һ��ȫ���ػ�:�������˿�����Ϊ�����ޱ仯�����·�λͼ��
                ("Refresh Rect", RdpSharePdus.BuildRefreshRect(userId, demand.ShareId, 0, 0, 1023, 767)),
            };
            foreach (var (name, pduBytes) in followUps)
            {
                conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId,
                    WithSecurityHeader(pduBytes, headerVariant)));
                Console.WriteLine($"      �� �� {name} {pduBytes.Length} �ֽ�");
            }

            confirmed = true;
        }

        Console.WriteLine(confirmed
            ? "�� �ѷ� Confirm Active,����˲���û��,��������֡ = ����Э�̹���"
            : "�� û�ȵ� Demand Active");
        return confirmed ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ʧ�� {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

/// <summary>
/// �˵��˳�����:�ܵ�����Э�����,Ȼ�󲻹���·������ FastPath,
/// ��λͼ���½��֡����(BGRA)����һ�� PNG ���� �����۾�ȷ��������ĳ����ˡ�
/// </summary>
static int ScreenProbe(string host, int port, string user, string password, int seconds, string outPath,
    string? injectMode = null)
{
    const ushort width = 1024;
    const ushort height = 768;

    try
    {
        using var conn = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Tls,
            TimeoutSeconds = 10,
            Log = Console.WriteLine,
        });
        conn.Stream.ReadTimeout = 500;      // �̳�ʱ:�á������û���������һ������ѯ�Ľ���

        var (info, userId) = HandshakeMcs(conn);

        var clientInfo = RdpClientInfo.Build("", user, password);
        conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId, clientInfo));
        Console.WriteLine($"�� �� Client Info PDU {clientInfo.Length} �ֽ�(�û� {user})");

        // ����ע����:shareId Ҫ�� Demand Active ���˲�֪����
        var shareIdForInput = 0u;
        var injected = false;
        var injectedAt = DateTime.MinValue;

        var screen = new RdpFramebuffer(width, height);
        var reader = new RdpFrameReader(conn.Stream);
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        var rectCount = 0;
        var skipped = 0;
        var lastRectAt = DateTime.MinValue;

        while (DateTime.UtcNow < deadline)
        {
            RdpFrame? frame;
            try
            {
                frame = reader.Read();
            }
            catch (Exception ex) when (IsReadTimeout(ex))
            {
                // ����ʱ���Ƕ���:����һ�Ρ�����û���ݡ��Ľ��ġ�
                // ��������ֱ�� break/���쳣,ע����������Զ�ֲ���ִ�� ���� �����һ����,
                // ����Ͷ��ڶ���ֱ����ʱ,ҳ�滭����Ҳ��ע�롣
                frame = null;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"   (��֡����: {ex.GetType().Name}: {ex.Message})");
                break;
            }

            if (frame is null)
            {
                // ��Ĭ����:ʲô������,�䵽�����ע��/�˳��жϡ�
            }
            else if (frame.IsFastPath)
            {
                foreach (var update in RdpFastPath.ParseUpdates(frame.Payload))
                {
                    if (update.UpdateCode != RdpFastPath.UpdateTypeBitmap)
                    {
                        Console.WriteLine($"   �� FastPath {RdpFastPath.DescribeType(update.UpdateCode)}" +
                            $" {update.Data.Length} �ֽ� frag={update.Fragment}");
                        continue;
                    }

                    foreach (var rect in RdpBitmapUpdate.Parse(update.Data))
                    {
                        Console.WriteLine($"   �� λͼ {rect}");
                        try
                        {
                            screen.Apply(rect);
                            rectCount++;
                            lastRectAt = DateTime.UtcNow;
                        }
                        catch (Exception ex)
                        {
                            skipped++;
                            Console.WriteLine($"     ! ��ͼʧ��: {ex.Message}");
                        }
                    }
                }
            }
            else if (TryReadShareHeader(RdpMcs.StripServerEnvelope(frame.Payload),
                out var pduType, out var pduSource, out var pduType2, out var offset))
            {
                if (pduType == RdpCapabilities.PduTypeDemandActive)
                {
                    var rdp = RdpMcs.StripServerEnvelope(frame.Payload);
                    // �ȿ�������Լ����� Input ����λ:������ FASTPATH_INPUT,�͸������ᴦ�� FastPath ���롣
                    Console.WriteLine($"   �����������: {RdpCapabilities.DescribeCapabilities(rdp)}");
                    var demand = RdpCapabilities.ParseDemandActive(rdp);
                    Console.WriteLine($"   �� Demand Active: shareId=0x{demand.ShareId:X8} �����ͨ��={pduSource}");

                    var confirm = RdpCapabilities.BuildConfirmActive(userId, demand.ShareId, pduSource, width, height, 0);
                    shareIdForInput = demand.ShareId;
                    conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId, confirm));

                    var followUps = new (string Name, byte[] Pdu)[]
                    {
                        ("Synchronize", RdpSharePdus.BuildSynchronize(userId, demand.ShareId, userId)),
                        ("Control/Cooperate", RdpSharePdus.BuildControlCooperate(userId, demand.ShareId)),
                        ("Control/RequestControl", RdpSharePdus.BuildControlRequestControl(userId, demand.ShareId)),
                        ("Font List", RdpSharePdus.BuildFontList(userId, demand.ShareId)),
                        ("Refresh Rect", RdpSharePdus.BuildRefreshRect(userId, demand.ShareId,
                            0, 0, (ushort)(width - 1), (ushort)(height - 1))),
                    };
                    foreach (var (name, pduBytes) in followUps)
                        conn.WriteTpkt(RdpMcs.BuildSendDataRequest(userId, info.IoChannelId, pduBytes));
                    Console.WriteLine($"   �� Confirm Active {confirm.Length} �ֽ� + �Ự�ļ��� + Refresh Rect �ѷ�");
                }
                else if (pduType == RdpSharePdus.PduTypeData && pduType2 == 0x02)
                {
                    // ��·��λͼ����:�������ͷ 6 + ��������ͷ 12 ֮����� PDUDATA��
                    var rdp = RdpMcs.StripServerEnvelope(frame.Payload);
                    var body = rdp[(offset + 18)..];
                    foreach (var rect in RdpBitmapUpdate.Parse(body))
                    {
                        Console.WriteLine($"   �� λͼ(��·��) {rect}");
                        try { screen.Apply(rect); rectCount++; lastRectAt = DateTime.UtcNow; }
                        catch (Exception ex) { skipped++; Console.WriteLine($"     ! ��ͼʧ��: {ex.Message}"); }
                    }
                }
                else
                {
                    Console.WriteLine($"   �� ��·�� pduType=0x{pduType:X4} {PduTypeName(pduType)}" +
                        (pduType == RdpSharePdus.PduTypeData ? $" pduType2=0x{pduType2:X2} {PduType2Name(pduType2)}" : ""));
                }
            }

            // ע��ʱ��:��������Ļ��ꡢ���Ұ����� 1.2 �롣
            // �������ڡ����� 2.5 ����ʱ��ע��,��ʱ���ڳ��λ�����,�����ʱ��ʱ������� RST ���
            // ��ʵ�ͻ���Ҳ�ǵȻỰ��ȫ������ŷ�����,����Ͱ����˳������
            // ����ȻҪ����ͼ������� 2.5 ��,����ᱻ�Ự�л�ʱ�ġ����Ժ������ӵ���
            if (injectMode != null && !injected && shareIdForInput != 0 &&
                screen.PixelBytes > 5L * width * height / 2 &&
                (DateTime.UtcNow - lastRectAt).TotalMilliseconds > 1200)
            {
                injected = true;
                injectedAt = DateTime.UtcNow;
                InjectInputs(conn, injectMode, (ushort)userId, info.IoChannelId, shareIdForInput);
            }

            // ע���֮������ 4 �뻭��,��������ɵ��ػ��ս�����
            if (injected && (DateTime.UtcNow - injectedAt).TotalSeconds > 4)
                break;

            // ûע�����ͨ�ܷ�:���氲�������ͽ�����
            // ������ "none" ���˳�:Ҫ�۲����˻᲻����û���κ������������Լ������ӡ�
            if (!injected && injectMode != "none" && rectCount > 0 &&
                (DateTime.UtcNow - lastRectAt).TotalMilliseconds > 1500)
                break;
        }

        var path = Path.GetFullPath(outPath);
        PngWriter.SaveBgra(path, width, height, screen.Pixels);
        Console.WriteLine($"�� �յ����� {rectCount} ��(���� {skipped}),FastPath ֡ {reader.FastPathFrames} /" +
            $" ��·��֡ {reader.SlowPathFrames}");
        Console.WriteLine($"�� ֡������д��: {path}");
        return rectCount > 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ʧ�� {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

/// <summary>
/// �ж�һ�ζ�ʧ���ǡ���ʱ�����ǡ���������
/// SSL/TCP ����ʱ�� Windows ���� IOException + �ڲ� SocketException(TimedOut/WouldBlock);
/// �����Ķ����� RST/FIN,�����벻��������,��Ȼ������������
/// </summary>
static bool IsReadTimeout(Exception ex) =>
    ex is TimeoutException ||
    ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock };

/// <summary>
/// ��һ�����/���̶���,������֤������ϲ������ǵ����롣
/// mode ǰ��ӡ�slow:��������·�� TS_INPUT_PDU(װ�� MCS Send Data Request),
/// ���Ӿ��� FastPath ����д������·�����嶯����ȫһ��,���ܵ���һ�鵥�������ա�
/// ÿ������һ�� PDU ������־,������һ�ֶ���,��־���һ�о��ǃ��֡�
/// </summary>
static void InjectInputs(RdpConnection conn, string mode, ushort userId, ushort ioChannel, uint shareId)
{
    const ushort x = 28;
    const ushort y = 28;

    if (mode == "none")
    {
        // ������:һ���ֽڶ���������������ܷ�������Ҳ���,��˵�������������޹ء�
        Console.WriteLine("   >> ������:���β�ע���κ�����");
        return;
    }

    // ���䷽��ǰ׺����·���¼��ı�������һ��(��ʱ����� messageType),�� RdpInput ������ɽӿڸ���
    var slow = mode.StartsWith("slow", StringComparison.OrdinalIgnoreCase);
    if (slow)
        mode = mode[4..].TrimStart(':');

    // ���������ǡ�ͬһ�����������ֱ��롹:��·������ PDU ���� MCS ���� TPKT,FastPath ֱ����д��
    byte[] Mouse(ushort flags, ushort mx, ushort my) => slow
        ? RdpMcs.BuildSendDataRequest(userId, ioChannel, RdpInput.BuildMouse(ioChannel, shareId, flags, mx, my))
        : RdpInput.BuildFastPathMouse(flags, mx, my);

    byte[] Click(int button, ushort mx, ushort my) => slow
        ? RdpMcs.BuildSendDataRequest(userId, ioChannel, RdpInput.BuildClick(ioChannel, shareId, button, mx, my))
        : RdpInput.BuildFastPathClick(button, mx, my);

    byte[] Key(ushort scan, bool down, bool extended = false) => slow
        ? RdpMcs.BuildSendDataRequest(userId, ioChannel, down
            ? RdpInput.BuildKeyDown(ioChannel, shareId, scan, extended)
            : RdpInput.BuildKeyUp(ioChannel, shareId, scan, extended))
        : RdpInput.BuildFastPathKey(scan, down, extended);

    // ÿ���¼�����һ�� PDU:FastPath ͷ�� numEvents ���޲� 15,�ֿ���Ҳ���㶨λ����һ���ϵġ�
    var steps = new List<(string Label, Func<byte[]> Build)>();

    switch (mode)
    {
        case "sync":
            // ͬ���¼�ֻ�� FastPath һ��д��(��·���� TS_INPUT_EVENT_SYNC ��û��),���ŵ�����������
            steps.Add(("ͬ���¼�", () => RdpInput.BuildFastPathSync()));
            break;

        case "ctx":
            // �ڿհ������Ҽ�:�����Ĳ˵���һֱ����,�ǡ���������Ч�ˡ������Ʋ�����֤�ݡ�
            steps.Add(("�Ƶ��հ�����", () => Mouse(RdpPointer.Move, 600, 300)));
            steps.Add(("�Ҽ�����", () => Click(2, 600, 300)));
            break;

        case "deselect":
            // ��ɾ���һ�γɰ��ж�:�������Ǹ���ѡ�е�ͼ��(ǳ������),
            // �����һ�¿հ״���Ӧ��ȡ��ѡ�С�ѡ��/��ѡ���ڽ�ͼ�Ϻڰ׷���,
            // ���������ڵ�û����Ҳ�²������ػ浽���ǲ���������ġ���
            steps.Add(("�Ƶ��հ�����", () => Mouse(RdpPointer.Move, 600, 300)));
            steps.Add(("��������հ״�", () => Click(1, 600, 300)));
            break;

        case "move":
            // ������ʵ��:ֻ��һ������ƶ���ָ���ƶ������ܡ��Ƿ���,
            // ���������Ҳ������,��˵���ǡ��㷢����������·����������ܡ�
            steps.Add(("�ƶ���굽����վ", () => Mouse(RdpPointer.Move, x, y)));
            break;

        case "click":
            steps.Add(("�ƹ�굽����վ", () => Mouse(RdpPointer.Move, x, y)));
            steps.Add(("�������", () => Click(1, x, y)));
            break;

        case "double":
            steps.Add(("�ƹ�굽����վ", () => Mouse(RdpPointer.Move, x, y)));
            steps.Add(("���˫����", () => Click(1, x, y)));
            steps.Add(("���˫����", () => Click(1, x, y)));
            break;

        case "right":
            steps.Add(("�ƹ�굽����վ", () => Mouse(RdpPointer.Move, x, y)));
            steps.Add(("�Ҽ�����", () => Click(2, x, y)));
            break;

        case "key":
            // F5 = ˢ������:���ı�ϵͳ״̬,�����÷�����ػ�����,����õļ��̴��̽�롣
            // ɨ���� 0x3F,����չ����
            steps.Add(("F5 ����", () => Key(0x3F, down: true)));
            steps.Add(("F5 ̧��", () => Key(0x3F, down: false)));
            break;

        case "wine":
            // Win+E = ��һ����Դ���������ڡ��ȵ��� Win Ӳ:���ڻ���������,
            // ����ʼ�˵�������Ϊĳ��ԭ���Լ�����,��������û��Ч����
            steps.Add(("Win ����", () => Key(0x5B, down: true, extended: true)));
            steps.Add(("E ����", () => Key(0x12, down: true)));
            steps.Add(("E ̧��", () => Key(0x12, down: false)));
            steps.Add(("Win ̧��", () => Key(0x5B, down: false, extended: true)));
            break;

        case "win":
            // Win ������չ��,����� FASTPATH_INPUT_KBDFLAGS_EXTENDED��
            steps.Add(("Win ����", () => Key(0x5B, down: true, extended: true)));
            steps.Add(("Win ̧��", () => Key(0x5B, down: false, extended: true)));
            break;

        default:
            Console.WriteLine($"   ! δ֪ע�붯�� {mode}");
            return;
    }

    Console.WriteLine($"   >> ���䷽��: {(slow ? "��·�� TS_INPUT_PDU" : "FastPath ��д")}");
    foreach (var (label, build) in steps)
    {
        var pdu = build();
        // �ֽ�Ҳ�����:����д��ͷ���˲�����������,ֻ�п� hex �ŷֵ��塣
        Console.WriteLine($"   >> {label}   0x{Convert.ToHexString(pdu)}");
        try
        {
            if (slow)
                conn.WriteTpkt(pdu);
            else
                conn.WriteRaw(pdu);
        }
        catch (Exception ex)
        {
            // дʧ�� == ������Ѿ����� TCP��λ�þ����ϴγɹ���һ��֮��
            Console.WriteLine($"   !! ��{label}��дʧ��: {ex.GetType().Name}: {ex.Message}");
            return;
        }

        System.Threading.Thread.Sleep(120);
    }

    Console.WriteLine($"   >> ���붯�� {mode} ��ȫ������");
}

/// <summary>
/// ��ͷ��һ���Ʒ·��:RdpClient ���� �� �� RemoteFrame �� ƴ������ �� �� PNG��
/// ���ﲻֱ���� RdpFramebuffer,���ǰ�����ķ�ʽ���� RemoteFrame ����
/// ��֤������ WPF �ǲ������õ����ֽڡ�
/// </summary>
static int ClientProbe(string host, int port, string user, string password, int seconds, string outPath, string action,
    int requestedWidth = 0, int requestedHeight = 0, bool tlsOnly = false)
{
    // ��������֡�� ScreenWidth/Height ��:�ķֱ���֮�������,д���ͻ᳭���硣
    var width = requestedWidth > 0 ? requestedWidth : RdpClient.DefaultWidth;
    var height = requestedHeight > 0 ? requestedHeight : RdpClient.DefaultHeight;

    var canvas = new byte[width * height * 4];
    for (var i = 3; i < canvas.Length; i += 4)
        canvas[i] = 0xFF;

    var gate = new object();
    var frames = 0;
    var lastFrameAt = DateTime.UtcNow;

    try
    {
        using var client = tlsOnly
            ? RdpClient.Connect(host, port, user, password, Console.WriteLine,
                width: width, height: height, requestedProtocols: RdpProtocol.Tls)
            : RdpClient.Connect(host, port, user, password, Console.WriteLine,
                width: width, height: height);
        // trace:��������,ֻ��ÿ��λͼ���δ������
        if (action == "trace")
            client.TraceBitmaps = true;

        var startedAt = DateTime.UtcNow;

        // ����Ҫ��:���̻߳�ȴ���� Frame ���ϲſ�ʼ�ա�
        client.Frame += frame =>
        {
            lock (gate)
            {
                if (frame.ScreenWidth != width || frame.ScreenHeight != height)
                {
                    width = frame.ScreenWidth;
                    height = frame.ScreenHeight;
                    canvas = new byte[width * height * 4];
                    for (var i = 3; i < canvas.Length; i += 4)
                        canvas[i] = 0xFF;
                    Console.WriteLine($"   >> �����ؽ��� {width}x{height}");
                }

                // 像素可能来自整幅帧缓冲(零拷贝),也可能是脏块本身 —— 口径收在 RemoteFrame 里。
                var source = frame.PixelSource;
                var stride = frame.PixelStride;
                for (var row = 0; row < frame.Height; row++)
                {
                    var src = frame.PixelOffset + row * stride;
                    var dst = ((frame.Y + row) * width + frame.X) * 4;
                    if (src < 0 || src + frame.Width * 4 > source.Length)
                        continue;
                    if (dst < 0 || dst + frame.Width * 4 > canvas.Length)
                        continue;

                    Array.Copy(source, src, canvas, dst, frame.Width * 4);
                }

                frames++;
                lastFrameAt = DateTime.UtcNow;
            }
        };

        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(5, seconds));
        while (DateTime.UtcNow < deadline)
        {
            lock (gate) { if (frames > 0) break; }
            Thread.Sleep(50);
        }

        int seen;
        lock (gate) { seen = frames; }
        Console.WriteLine($"�� ����֡ {(DateTime.UtcNow - startedAt).TotalSeconds:F1}s,���� {seen} ֡");
        if (seen == 0)
        {
            Console.WriteLine("ʧ��:�����ȴ���û���յ��κ� RemoteFrame");
            return 1;
        }

        // �����������ٶ�:�Ự�л�����һ�������Ժ�,��ʱ������û���塣
        Thread.Sleep(2500);

        switch (action)
        {
            case "none":
                Console.WriteLine("   >> ��ע������");
                break;

            case "trace":
                Console.WriteLine("   >> ֻ��ӡλͼ����,��ע������");
                break;

            case "double":
                Console.WriteLine("   >> ˫������վͼ��(28,28)");
                client.SendPointer(28, 28, 0);
                Thread.Sleep(80);
                for (var i = 0; i < 2; i++)
                {
                    client.SendPointer(28, 28, 1);
                    Thread.Sleep(60);
                    client.SendPointer(28, 28, 0);
                    Thread.Sleep(90);
                }
                break;

            case "ctx":
                // ����հ״��Ҽ�:�������Ĳ˵���һֱ����,�ǡ���갴ť�����Ч�ˡ���Ӳ��֤�ݡ�
                Console.WriteLine("   >> ����հ״��Ҽ�(120,600)");
                client.SendPointer(120, 600, 0);
                Thread.Sleep(120);
                client.SendPointer(120, 600, 4);      // X11 ���� 4 = �Ҽ�
                Thread.Sleep(120);
                client.SendPointer(120, 600, 0);
                break;

            case "wine":
                Console.WriteLine("   >> Win+E");
                client.SendKey(true, 0xFFEB);
                Thread.Sleep(60);
                client.SendKey(true, 0x65);
                Thread.Sleep(60);
                client.SendKey(false, 0x65);
                Thread.Sleep(60);
                client.SendKey(false, 0xFFEB);
                break;

            case "resize":
                // ���Ÿ�����:ģ���϶�����ʱ�������ļ�������(�ڶ����ܿ��������ؼ����ڼ�)��
                Console.WriteLine($"   >> ����ķֱ��� {client.Width}x{client.Height} �� 1440x900");
                client.Resize(1440, 900);
                Thread.Sleep(120);
                Console.WriteLine("   >> �������Ҫ 1100x700");
                client.Resize(1100, 700);
                Thread.Sleep(3500);
                Console.WriteLine($"   >> �Ự���ڵ�����ߴ� {client.Width}x{client.Height}");
                break;

            default:
                Console.WriteLine($"   ! δ֪���� {action}");
                break;
        }

        if (action != "none")
            Thread.Sleep(4000);

        byte[] snapshot;
        int total;
        double quiet;
        lock (gate)
        {
            snapshot = (byte[])canvas.Clone();
            total = frames;
            quiet = (DateTime.UtcNow - lastFrameAt).TotalSeconds;
        }

        var path = Path.GetFullPath(outPath);
        PngWriter.SaveBgra(path, width, height, snapshot);

        // �Ǻ�����ռ��:ռλ֡(ȫ��)����Ļ�������,����һ�����ϲ�ú�Զ��
        var lit = 0;
        for (var i = 0; i < snapshot.Length; i += 4)
            if (snapshot[i] != 0 || snapshot[i + 1] != 0 || snapshot[i + 2] != 0)
                lit++;

        Console.WriteLine($"�� RemoteFrame �� {total} ֡,�����Ѿ�Ĭ {quiet:F1}s");
        Console.WriteLine($"�� �Ǻ����� {lit * 100.0 / (width * height):F1}%");
        Console.WriteLine($"�� ������д��: {path}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ʧ�� {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

/// <summary>�� PDU ���� 4 �ֽ� TS_SECURITY_HEADER(���� 0 = ����)��</summary>
static byte[] WithSecurityHeader(byte[] pdu, int variant) => variant switch
{
    1 => [0x08, 0x00, 0x00, 0x00, .. pdu],   // SEC_ENCRYPT
    2 => [0x00, 0x00, 0x00, 0x00, .. pdu],   // flags ȫ 0
    _ => pdu,
};

/// <summary>
/// �� MCS �غ���� TS_SHARECONTROLHEADER(����ǰ���� 4 �ֽڰ�ȫͷ)��
/// pduType2 ֻ�� Data PDU(pduType = 0x0017)ʱ��Ч��
/// </summary>
static bool TryReadShareHeader(byte[] rdp, out ushort pduType, out ushort pduSource, out byte pduType2, out int offset)
{
    pduType = 0;
    pduSource = 0;
    pduType2 = 0;
    offset = 0;

    foreach (var skip in new[] { 0, 4 })
    {
        if (skip + 6 > rdp.Length) continue;
        int totalLength = rdp[skip] | (rdp[skip + 1] << 8);
        int type = rdp[skip + 2] | (rdp[skip + 3] << 8);
        if ((type & 0x0010) == 0) continue;              // 0x0010 = TS_PROTOCOL_VERSION
        if (totalLength < 6 || skip + totalLength > rdp.Length) continue;

        pduType = (ushort)type;
        pduSource = (ushort)(rdp[skip + 4] | (rdp[skip + 5] << 8));
        offset = skip + 6;
        if ((type & 0x000F) == 0x0007 && offset + 12 <= rdp.Length)
            pduType2 = rdp[offset + 8];                    // pduType2 �� uncompressedLength ֮��
        return true;
    }

    return false;
}

static string Head(byte[] data, int max) =>
    Convert.ToHexString(data.AsSpan(0, Math.Min(max, data.Length))) + (data.Length > max ? "��" : "");

/// <summary>��һ���������鰴 type/length �����д�ӡ(�������ֶζԱ�)��</summary>
static void DumpCapabilitySets(byte[] caps)
{
    var i = 0;
    while (i + 4 <= caps.Length)
    {
        var type = caps[i] | (caps[i + 1] << 8);
        var length = caps[i + 2] | (caps[i + 3] << 8);
        if (length < 4 || i + length > caps.Length)
        {
            Console.WriteLine($"         !! β�β�����: type={type} len={length} ʣ��={caps.Length - i}");
            break;
        }
        Console.WriteLine($"         type={type,2} len={length,3}: {Convert.ToHexString(caps.AsSpan(i + 4, length - 4))}");
        i += length;
    }
}

/// <summary>�������������������ָ�����͵��ֽڻ��ɷ����ͬ�����ֽڡ�</summary>
static byte[] ReplaceCapabilitySets(byte[] mine, byte[] serverCaps, ushort[] types)
{
    var server = new Dictionary<ushort, byte[]>();
    for (var i = 0; i + 4 <= serverCaps.Length;)
    {
        var t = (ushort)(serverCaps[i] | (serverCaps[i + 1] << 8));
        var len = serverCaps[i + 2] | (serverCaps[i + 3] << 8);
        if (len < 4 || i + len > serverCaps.Length) break;
        server[t] = serverCaps[i..(i + len)];
        i += len;
    }

    var result = new List<byte>();
    for (var i = 0; i + 4 <= mine.Length;)
    {
        var t = (ushort)(mine[i] | (mine[i + 1] << 8));
        var len = mine[i + 2] | (mine[i + 3] << 8);
        if (len < 4 || i + len > mine.Length) break;
        result.AddRange(Array.IndexOf(types, t) >= 0 && server.TryGetValue(t, out var replaced)
            ? replaced
            : mine[i..(i + len)]);
        i += len;
    }
    return result.ToArray();
}

static void PutU16(byte[] b, int off, int value)
{
    b[off] = (byte)value;
    b[off + 1] = (byte)(value >> 8);
}

static void PutU32(byte[] b, int off, uint value)
{
    PutU16(b, off, (int)(value & 0xFFFF));
    PutU16(b, off + 2, (int)(value >> 16));
}

/// <summary>��ָ�����͵��������ֽ���ԭ��΢��(�ֶμ�ʵ����)��</summary>
static byte[] PatchSet(byte[] caps, ushort type, Action<byte[]> patch)
{
    var copy = (byte[])caps.Clone();
    for (var i = 0; i + 4 <= copy.Length;)
    {
        var t = (ushort)(copy[i] | (copy[i + 1] << 8));
        var len = copy[i + 2] | (copy[i + 3] << 8);
        if (len < 4 || i + len > copy.Length) break;
        if (t == type)
        {
            var segment = new byte[len];
            Array.Copy(copy, i, segment, 0, len);
            patch(segment);
            Array.Copy(segment, 0, copy, i, len);
            return copy;
        }
        i += len;
    }
    return copy;
}

static string PduType2Name(int pduType2) => pduType2 switch
{
    0x02 => "Update(����)",
    0x14 => "Control",
    0x1B => "Pointer",
    0x1C => "Input",
    0x1F => "Synchronize",
    0x21 => "Refresh Rect",
    0x22 => "Play Sound",
    0x26 => "Save Session Info",
    0x27 => "Font List",
    0x28 => "Font Map",
    0x2F => "Set Error Info",
    _ => "δ֪",
};

static int LiveNtlm(string host, int port, string user, string password, string mode)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var ntlm = new RdpNtlm(user, "", password, Environment.MachineName);
        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);

        var negotiate = mode == "sspi"
            ? sspi.GetOutgoingBlob((byte[]?)null, out _) ?? []
            : ntlm.CreateNegotiate();

        WriteTs(connection.Stream, BuildSpnegoInit(negotiate), clientNonce);
        var reply1 = ReadTs(connection.Stream);
        var challenge = PickNtlm(reply1);
        Console.WriteLine($"  [{mode}] Type1 {negotiate.Length} �ֽ�,��ս {challenge.Length} �ֽ�,����� errorCode 0x{PickError(reply1):X8}");

        var authenticate = mode == "mine"
            ? ntlm.CreateAuthenticate(challenge)
            : sspi.GetOutgoingBlob(challenge, out _) ?? [];
        Console.WriteLine($"  [{mode}] Type3 {authenticate.Length} �ֽ�");

        WriteTs(connection.Stream, Der.Context(1, Der.Sequence(Der.ContextOctetString(2, authenticate))), clientNonce);
        var reply2 = ReadTs(connection.Stream);
        var code = PickError(reply2);
        Console.WriteLine($"  [{mode}] ����˻ذ� {reply2.Length} �ֽ�: {Convert.ToHexString(reply2)}");
        Console.WriteLine(code == 0 ? $"  [{mode}] NTLM ��֤ͨ��(ע:��[4]�ֶ�ʱ PickError Ҳ���� 0,�迴�����ԭʼ�ֽ�)" : $"  [{mode}] NTLM ��֤ʧ�� 0x{code:X8}");
        return code == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [{mode}] {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

static byte[] BuildSpnegoInit(byte[] ntlmMessage)
{
    byte[] spnegoOid = [0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02];
    byte[] ntlmOid = [0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A];
    var init = Der.Sequence(Der.Context(0, Der.Sequence(ntlmOid)), Der.ContextOctetString(2, ntlmMessage));
    return Der.Tagged(0x60, Der.Concat(spnegoOid, Der.Context(0, init)));
}

static void WriteTs(Stream stream, byte[] negoToken, byte[] clientNonce)
{
    var message = Der.Sequence(
        Der.Context(0, Der.Integer(6)),
        Der.Context(1, Der.Sequence(Der.Sequence(Der.ContextOctetString(0, negoToken)))),
        Der.ContextOctetString(5, clientNonce));
    stream.Write(message);
    stream.Flush();
}

static byte[] ReadTs(Stream stream)
{
    var head = new byte[2];
    stream.ReadExactly(head);
    int length;
    if (head[1] < 0x80)
    {
        length = head[1];
    }
    else
    {
        var raw = new byte[head[1] & 0x7F];
        stream.ReadExactly(raw);
        length = 0;
        foreach (var b in raw)
            length = (length << 8) | b;
    }

    var body = new byte[length];
    stream.ReadExactly(body);
    return body;
}

// �� TSRequest ���� "NTLMSSP" ǩ��,�ٰ� Type 2 �Լ����ֶ������㳤�ȡ�
static byte[] PickNtlm(byte[] body)
{
    var index = body.AsSpan().IndexOf("NTLMSSP\0"u8);
    if (index < 0)
        throw new RdpException("�ذ���û�� NTLM ��ս");

    var message = body.AsSpan(index);
    var length = 48;
    foreach (var field in (ReadOnlySpan<int>)[12, 40])
    {
        var size = BitConverter.ToUInt16(message[field..]);
        var start = BitConverter.ToInt32(message[(field + 4)..]);
        if (size > 0 && start >= 48 && start + size > length && start + size <= message.Length)
            length = start + size;
    }

    return message[..length].ToArray();
}

// TSRequest ��� errorCode �� context [4]��
static int PickError(byte[] body)
{
    var reader = new DerReader(body);
    while (reader.HasMore)
    {
        var (tag, item) = reader.ReadElement();
        if (tag == 0xA4)
            return new DerReader(item).ReadInteger();
    }

    return 0;
}

// ---- �����ĵı���ɨ�� ----
static int PubKeyVariants(string host, int port, string user, string password, int variant)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);
        WriteTs(connection.Stream, BuildSpnegoInit(sspi.GetOutgoingBlob((byte[]?)null, out _) ?? []), clientNonce);
        var challenge = PickNtlm(ReadTs(connection.Stream));
        WriteTs(connection.Stream, Der.Context(1, Der.Sequence(Der.ContextOctetString(2, sspi.GetOutgoingBlob(challenge, out _) ?? []))), clientNonce);
        ReadTs(connection.Stream);

        var certificate = connection.ServerCertificate ?? throw new RdpException("û�õ�֤��");
        using var rsa = certificate.GetRSAPublicKey() ?? throw new RdpException("û�� RSA ��Կ");

        var magic = System.Text.Encoding.ASCII.GetBytes("CredSSP Client-To-Server Binding Hash\0");
        var magic37 = magic[..37];

        // ������֤�� DER ��ȡ�� subjectPublicKey BIT STRING ������
        var certReader = new DerReader(certificate.RawData);
        var (_, certBody) = certReader.ReadElement();
        var (_, tbsBody) = new DerReader(certBody).ReadElement();
        var tbs = new DerReader(tbsBody);
        if (tbs.Peek(1)[0] == 0xA0)
            tbs.ReadElement();
        for (var i = 0; i < 5; i++)
            tbs.ReadElement();
        var (_, spkiBody) = tbs.ReadElement();
        var spkiReader = new DerReader(spkiBody);
        spkiReader.ReadElement();
        var (_, bitBody) = spkiReader.ReadElement();
        var subjectPublicKey = bitBody[1..];

        var spanKey = rsa.ExportSubjectPublicKeyInfo();
        var plaintext = variant switch
        {
            0 => SHA256.HashData(Der.Concat(magic, clientNonce, spanKey)),
            1 => SHA256.HashData(Der.Concat(magic, clientNonce, certificate.RawData)),
            2 => SHA256.HashData(Der.Concat(magic37, clientNonce, spanKey)),
            3 => SHA256.HashData(Der.Concat(magic, clientNonce, subjectPublicKey)),
            4 => spanKey,
            _ => SHA256.HashData(Der.Concat(magic, clientNonce, spanKey)),
        };

        Console.WriteLine($"[v{variant}] ���� {plaintext.Length} �ֽ� (SPKI={spanKey.Length} subjectPublicKey={subjectPublicKey.Length} cert={certificate.RawData.Length})");

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        if (sspi.Wrap(plaintext, buffer, true, out _) != System.Net.Security.NegotiateAuthenticationStatusCode.Completed)
            throw new RdpException("Wrap ʧ��");

        var message = Der.Sequence(
            Der.Context(0, Der.Integer(variant == 5 ? 5 : 6)),
            Der.ContextOctetString(3, buffer.WrittenSpan.ToArray()),
            Der.ContextOctetString(5, clientNonce));
        connection.Stream.Write(message);
        connection.Stream.Flush();

        var reply = ReadTs(connection.Stream);
        var code = PickError(reply);
        Console.WriteLine(code == 0 ? $"[v{variant}] ͨ!�ذ� {reply.Length} �ֽ�" : $"[v{variant}] ʧ�� 0x{code:X8}");
        return code == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        var inner = ex.InnerException?.Message ?? "";
        Console.WriteLine($"[v{variant}] {ex.GetType().Name}: {ex.Message} {inner}");
        return 1;
    }
}

// ---- ��ϵͳ�� Wrap ð�� pubKeyAuth,�ж������ڡ��ܷ⡱���ǡ����ġ� ----
static int SystemWrap(string host, int port, string user, string password)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);
        WriteTs(connection.Stream, BuildSpnegoInit(sspi.GetOutgoingBlob((byte[]?)null, out _) ?? []), clientNonce);

        var challenge = PickNtlm(ReadTs(connection.Stream));
        var type3 = sspi.GetOutgoingBlob(challenge, out _) ?? [];
        WriteTs(connection.Stream, Der.Context(1, Der.Sequence(Der.ContextOctetString(2, type3))), clientNonce);

        var empty = ReadTs(connection.Stream);
        Console.WriteLine($"NTLM ���,����˻� {empty.Length} �ֽ� errorCode 0x{PickError(empty):X8}");
        Console.WriteLine($"�ذ����� {Convert.ToHexString(empty)}");

        var certificate = connection.ServerCertificate
                          ?? throw new RdpException("û�õ�֤��");
        using var rsa = certificate.GetRSAPublicKey() ?? throw new RdpException("û�� RSA ��Կ");
        var publicKey = rsa.ExportSubjectPublicKeyInfo();

        var hash = SHA256.HashData(Der.Concat(
            System.Text.Encoding.ASCII.GetBytes("CredSSP Client-To-Server Binding Hash\0"), clientNonce, publicKey));
        Console.WriteLine($"�󶨹�ϣ {Convert.ToHexString(hash)}");

        var wrappedBuffer = new System.Buffers.ArrayBufferWriter<byte>();
        var wrapOk = sspi.Wrap(hash, wrappedBuffer, true, out var signed);
        var wrapped = wrappedBuffer.WrittenSpan.ToArray();
        Console.WriteLine($"Wrap �ɹ�={wrapOk} ��ǩ��={signed} ��� {wrapped.Length} �ֽ�: {Convert.ToHexString(wrapped)}");

        var message = Der.Sequence(
            Der.Context(0, Der.Integer(6)),
            Der.ContextOctetString(3, wrapped),
            Der.ContextOctetString(5, clientNonce));
        connection.Stream.Write(message);
        connection.Stream.Flush();

        var reply = ReadTs(connection.Stream);
        Console.WriteLine($"pubKeyAuth �ذ� {reply.Length} �ֽ� errorCode 0x{PickError(reply):X8}");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

// ---- ϵͳ SSPI �� SPNEGO �ͻ���,����ԭ�ⲻ�����ͽ�ȥ/������ ----
// Ŀ�Ĳ�����һ�����õĿͻ���,�����õ�һ�ݡ� Windows �ͻ��˵��׷���ʲô���ı걾:
// ÿһ��������ԭ�����ʮ������,�����������ֽڶ����ǵ���ƴ���ġ�
static int SspiRaw(string host, int port, string user, string password)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var stream = connection.Stream;
        var certificate = connection.ServerCertificate ?? throw new RdpException("û�õ�֤��");
        using var rsa = certificate.GetRSAPublicKey() ?? throw new RdpException("û�� RSA ��Կ");
        var publicKey = rsa.ExportSubjectPublicKeyInfo();

        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
                RequiredProtectionLevel = System.Net.Security.ProtectionLevel.EncryptAndSign,
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);

        var first = sspi.GetOutgoingBlob((byte[]?)null, out var code) ?? [];
        Console.WriteLine($"�� SSPI ������ {first.Length} �ֽ� ״̬ {code}\n   {Convert.ToHexString(first)}");
        RdpCredSsp.Send(stream, 6, negoToken: first, clientNonce: clientNonce);

        var established = false;
        for (var round = 2; round <= 6 && !established; round++)
        {
            var response = RdpCredSsp.Receive(stream);
            RdpCredSsp.EnsureSuccess(response, $"�� {round} ��");
            Console.WriteLine($"�� ����� {Describe(response)}");

            if (response.NegoToken is not { Length: > 0 } nego)
            {
                Console.WriteLine("   ����˲��ٴ� SPNEGO ����,��ȫ�������ѽ���");
                established = true;
                break;
            }

            var next = sspi.GetOutgoingBlob(nego, out code) ?? [];
            Console.WriteLine($"   SSPI ������ {next.Length} �ֽ� ״̬ {code}\n   {Convert.ToHexString(next)}");
            if (code != System.Net.Security.NegotiateAuthenticationStatusCode.Completed &&
                code != System.Net.Security.NegotiateAuthenticationStatusCode.ContinueNeeded)
            {
                Console.WriteLine($"   SSPI ״̬����:{code}");
                return 1;
            }

            if (next.Length > 0)
                RdpCredSsp.Send(stream, 6, negoToken: next, clientNonce: clientNonce);

            // ʵ��:�������ԭʼ NTLM(���� SPNEGO ���)ģʽ���յ� Type3 �󲻻ػ�ִ,
            // ֱ�ӵȹ�Կ�󶨡�SSPI һ���� Completed �Ͳ��ٵ���һ�����ơ�
            established = code == System.Net.Security.NegotiateAuthenticationStatusCode.Completed;
        }

        if (!established)
        {
            Console.WriteLine("SPNEGO û��β,���������·�");
            return 1;
        }

        // ��Կ��
        var magic = System.Text.Encoding.ASCII.GetBytes("CredSSP Client-To-Server Binding Hash\0");
        var hash = SHA256.HashData(Der.Concat(magic, clientNonce, publicKey));
        var sealedHash = SspiWrap(sspi, hash);
        Console.WriteLine($"�� pubKeyAuth {sealedHash.Length} �ֽ�\n   {Convert.ToHexString(sealedHash)}");
        RdpCredSsp.Send(stream, 6, pubKeyAuth: sealedHash, clientNonce: clientNonce);

        var reply = RdpCredSsp.Receive(stream);
        RdpCredSsp.EnsureSuccess(reply, "��Կ��");
        Console.WriteLine($"�� ����� {Describe(reply)}");

        if (reply.PubKeyAuth is { Length: > 0 } back)
        {
            var openedWriter = new System.Buffers.ArrayBufferWriter<byte>();
            sspi.Unwrap(back, openedWriter, out _);
            var opened = openedWriter.WrittenSpan.ToArray();
            var expect = SHA256.HashData(Der.Concat(
                System.Text.Encoding.ASCII.GetBytes("CredSSP Server-To-Client Binding Hash\0"), clientNonce, publicKey));
            Console.WriteLine(opened.SequenceEqual(expect)
                ? "   ����˻���У��ͨ�� ���� ����·��ͨ��"
                : $"   ���Բ�һ��:\n     ��� {Convert.ToHexString(opened)}\n     ���� {Convert.ToHexString(expect)}");
        }

        // ƾ��
        var sealedCreds = SspiWrap(sspi, RdpCredSsp.BuildTsCredentials("", user, password));
        Console.WriteLine($"�� authInfo {sealedCreds.Length} �ֽ�");
        RdpCredSsp.Send(stream, 6, authInfo: sealedCreds);

        var final = RdpCredSsp.Receive(stream);
        Console.WriteLine(final.ErrorCode == 0
            ? $"�� CredSSP ȫ�����!�ذ� {Describe(final)}"
            : $"�� ����˻� errorCode 0x{final.ErrorCode:X8}");
        return final.ErrorCode == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message} {ex.InnerException?.Message}");
        return 1;
    }
}

// ��ϵͳ SSPI ������ + SSPI Wrap,���� Type3 �� pubKeyAuth �ϳ�һ��(v95 �ṹ),
// �˵����ߵ� authInfo�����˾�˵�������ǵ� NTLM ����/�ܷⲻ��;ͬ�����ؾ�˵����ʱ�����⡣
static int SspiCombined(string host, int port, string user, string password, string domain, string mode = "")
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var stream = connection.Stream;
        var certificate = connection.ServerCertificate ?? throw new RdpException("û�õ�֤��");
        using var rsa = certificate.GetRSAPublicKey() ?? throw new RdpException("û�� RSA ��Կ");
        var publicKey = rsa.ExportSubjectPublicKeyInfo();

        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
                RequiredProtectionLevel = System.Net.Security.ProtectionLevel.EncryptAndSign,
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);

        // �� �� NTLM Type1 �� ����� Type2 �� �� �� NTLM Type3(Completed)
        var type1 = sspi.GetOutgoingBlob((byte[]?)null, out var code) ?? [];
        Console.WriteLine($"�� SSPI Type1 {type1.Length} �ֽ� ״̬ {code}");
        RdpCredSsp.Send(stream, 6, negoToken: type1, clientNonce: clientNonce);

        var r2 = RdpCredSsp.Receive(stream);
        RdpCredSsp.EnsureSuccess(r2, "Type1");
        var type2 = r2.NegoToken ?? [];
        Console.WriteLine($"�� ����� Type2 {type2.Length} �ֽ�");

        var type3 = sspi.GetOutgoingBlob(type2, out code) ?? [];
        Console.WriteLine($"�� SSPI Type3 {type3.Length} �ֽ� ״̬ {code}");
        if (code != System.Net.Security.NegotiateAuthenticationStatusCode.Completed)
        {
            Console.WriteLine($"Type3 δ���:{code}");
            return 1;
        }

        // �� Type3 + pubKeyAuth �ϳ�һ������(v95 �ṹ)���������� v95 ��֤�� BIT ���� + SHA256��
        var bindingSource = RdpCredSsp.BitStringContent(RdpCredSsp.SubjectPublicKeyBits(publicKey));
        var clientHash = RdpCredSsp.BindingHash("CredSSP Client-To-Server Binding Hash\0", clientNonce, bindingSource, false);
        var pubKeyAuth = SspiWrap(sspi, clientHash);
        Console.WriteLine($"�� �ϳɷ���:Type3 + pubKeyAuth {pubKeyAuth.Length} �ֽ�(SSPI Wrap)");
        RdpCredSsp.Send(stream, 6, negoToken: type3, pubKeyAuth: pubKeyAuth, clientNonce: clientNonce);

        var r3 = RdpCredSsp.Receive(stream);
        RdpCredSsp.EnsureSuccess(r3, "��Կ��");
        Console.WriteLine($"�� ����� {Describe(r3)}");
        if (r3.PubKeyAuth is { Length: > 0 } back)
        {
            var writer = new System.Buffers.ArrayBufferWriter<byte>();
            sspi.Unwrap(back, writer, out _);
            var opened = writer.WrittenSpan.ToArray();
            var expect = RdpCredSsp.BindingHash("CredSSP Server-To-Client Binding Hash\0", clientNonce, bindingSource, false);
            Console.WriteLine(opened.AsSpan().SequenceEqual(expect)
                ? "   ����У��ͨ�� ��"
                : $"   ���Բ�һ�� ��� {Convert.ToHexString(opened)} ���� {Convert.ToHexString(expect)}");
        }

        // mode:skip=���� authInfo ֻ��������Ƿ��ڵ�;nonce=authInfo ���� clientNonce;v5=�汾 5
        if (mode == "skip")
        {
            Console.WriteLine("�� [skip] ���� authInfo ���� ��̽������Ƿ��ڵ� MCS(��֡)");
            try
            {
                stream.ReadTimeout = 3000;
                var peek = stream.Read(new byte[1], 0, 1);
                Console.WriteLine(peek == 0
                    ? "   ������ѹر�(EOF)���� ���� authInfo ��Ҳ������,˵�� authInfo ֮�⻹�б������"
                    : "   ����˻�������(�������ڵ���һ��)");
            }
            catch (TimeoutException)
            {
                Console.WriteLine("   �� ����ʱ(û������)���� ������ڵ���һ��,�ܿ��� NLA ��ͨ��ֻ�� MCS ��֡");
            }
            catch (IOException ex)
            {
                Console.WriteLine($"   IO:{ex.Message}(�����ǳ�ʱ��ر�)");
            }
            return 0;
        }

        // �� authInfo(�� SSPI Wrap,seq �� pubKeyAuth ֮��)��
        var authInfo = SspiWrap(sspi, RdpCredSsp.BuildTsCredentials(domain, user, password));
        Console.WriteLine($"�� authInfo {authInfo.Length} �ֽڷ���(��='{domain}',ģʽ='{mode}')");
        if (mode == "bare")
        {
            Console.WriteLine("   [bare] ֻ���汾��(���� authInfo)");
            RdpCredSsp.Send(stream, 6);
        }
        else if (mode == "emptyauth")
        {
            Console.WriteLine("   [emptyauth] ���� authInfo");
            RdpCredSsp.Send(stream, 6, authInfo: []);
        }
        else
        {
            var authInfoNonce = mode == "nonce" ? clientNonce : null;
            RdpCredSsp.Send(stream, mode == "v5" ? 5 : 6, authInfo: authInfo, clientNonce: authInfoNonce);
        }

        var final = RdpCredSsp.Receive(stream);
        Console.WriteLine(final.ErrorCode == 0
            ? $"�� ���� CredSSP ȫ�����!SSPI ���ն˵���ͨ�� errorCode=0 �ذ� {Describe(final)}"
            : $"�� ����˻� errorCode 0x{final.ErrorCode:X8}");
        return final.ErrorCode == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message} {ex.InnerException?.Message}");
        return 1;
    }
}

static byte[] SspiWrap(System.Net.Security.NegotiateAuthentication sspi, byte[] plaintext)
{
    var buffer = new System.Buffers.ArrayBufferWriter<byte>();
    var status = sspi.Wrap(plaintext, buffer, true, out _);
    if (status != System.Net.Security.NegotiateAuthenticationStatusCode.Completed)
        throw new RdpException($"SSPI Wrap ʧ��:{status}");

    return buffer.WrittenSpan.ToArray();
}

static string Describe(TsRequest request)
{
    var parts = new List<string> { $"�汾 {request.Version}" };
    if (request.NegoToken is { Length: > 0 } nego)
        parts.Add($"negoToken {nego.Length} �ֽ� {Convert.ToHexString(nego)}");
    if (request.PubKeyAuth is { Length: > 0 } pubKey)
        parts.Add($"pubKeyAuth {pubKey.Length} �ֽ�");
    if (request.AuthInfo is { Length: > 0 } auth)
        parts.Add($"authInfo {auth.Length} �ֽ�");
    if (request.ErrorCode != 0)
        parts.Add($"errorCode 0x{request.ErrorCode:X8}");
    return string.Join(", ", parts);
}

// ---- �� SSPI �����е� Type3 ���ֶΰ���һ�� ----
static int CompareType3(string host, int port, string user, string password)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var negotiate = sspi.GetOutgoingBlob((byte[]?)null, out _) ?? [];
        WriteTs(connection.Stream, BuildSpnegoInit(negotiate), clientNonce);

        var challenge = PickNtlm(ReadTs(connection.Stream));
        DumpType2(challenge);

        var sspiType3 = sspi.GetOutgoingBlob(challenge, out var status) ?? [];
        DumpType3(sspiType3, $"SSPI({status})");

        var mine = new RdpNtlm(user, "", password, Environment.MachineName);
        DumpType3(mine.CreateAuthenticate(challenge), "����");
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

static void DumpType2(byte[] t2)
{
    var flags = BitConverter.ToUInt32(t2, 20);
    Console.WriteLine($"== Type2 {t2.Length} �ֽ� flags=0x{flags:X8}");

    var len = BitConverter.ToUInt16(t2, 40);
    var off = BitConverter.ToInt32(t2, 44);
    if (len > 0)
        DumpAvPairs(t2.AsSpan(off, len));
}

static void DumpType3(byte[] t3, string label)
{
    if (t3.Length < 64)
    {
        Console.WriteLine($"== {label} Type3 ֻ�� {t3.Length} �ֽ�");
        return;
    }

    var flags = BitConverter.ToUInt32(t3, 60);
    Console.WriteLine($"== {label} Type3 {t3.Length} �ֽ� flags=0x{flags:X8}");
    Console.WriteLine($"  Domain      {Field(28)}");
    Console.WriteLine($"  User        {Field(36)}");
    Console.WriteLine($"  Workstation {Field(44)}");
    Console.WriteLine($"  SessionKey  {Field(52)}");
    Console.WriteLine($"  LM          {Field(12)}");

    var ntLength = BitConverter.ToUInt16(t3, 20);
    var ntOffset = BitConverter.ToInt32(t3, 24);
    var nt = t3.AsSpan(ntOffset, ntLength);
    Console.WriteLine($"  NT {ntLength} �ֽ� proof={Convert.ToHexString(nt[..16])}");

    // blob = 4+4 �汾/���� + 8 ʱ��� + 8 �ͻ������ + 4 ����,Ȼ����� AV pair ��
    var blob = nt[16..];
    Console.WriteLine($"  blob {blob.Length} �ֽ� ͷ={Convert.ToHexString(blob[..28])}");
    DumpAvPairs(blob[28..]);

    string Field(int offset)
    {
        var length = BitConverter.ToUInt16(t3, offset);
        var start = BitConverter.ToInt32(t3, offset + 4);
        if (length == 0)
            return "(��)";
        var raw = t3.AsSpan(start, length);
        return $"{Convert.ToHexString(raw)} | {System.Text.Encoding.Unicode.GetString(raw)}";
    }
}

static void DumpAvPairs(ReadOnlySpan<byte> av)
{
    var p = 0;
    while (p + 4 <= av.Length)
    {
        var id = BitConverter.ToUInt16(av[p..]);
        var len = BitConverter.ToUInt16(av[(p + 2)..]);
        p += 4;

        if (id == 0)
        {
            Console.WriteLine($"  AV ����,���滹ʣ {av.Length - p} �ֽ�");
            return;
        }

        if (p + len > av.Length)
        {
            Console.WriteLine($"  AV id={id} ����Խ��(len={len},ʣ={av.Length - p})");
            return;
        }

        var value = av.Slice(p, len);
        var text = id is 1 or 2 or 3 or 4 or 5 or 9 or 10
            ? $"\"{System.Text.Encoding.Unicode.GetString(value).TrimEnd('\0')}\""
            : Convert.ToHexString(value);
        Console.WriteLine($"  AV id={id} len={len} {text}");
        p += len;
    }
}

// ---- ȫ��ϵͳ SSPI ���� CredSSP,��������˵��׽Ӳ������������ ----
/// <summary>��������� context ��ǩ([1] ֮��),���������ŵ��Ƕ� DER��</summary>
static byte[] StripTopContext(byte[] der)
{
    if (der.Length < 2 || der[0] < 0xA0 || der[0] > 0xBF)
        return der;

    var index = 1;
    var first = der[index];
    if (first < 0x80)
        index += 1;
    else
        index += 1 + (first & 0x7F);

    return index <= der.Length ? der[index..] : der;
}

static int SspiFull(string host, int port, string user, string password)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var stream = connection.Stream;
        var sspi = new System.Net.Security.NegotiateAuthentication(
            new System.Net.Security.NegotiateAuthenticationClientOptions
            {
                Package = "Negotiate",
                TargetName = $"TERMSRV/{host}",
                Credential = new System.Net.NetworkCredential(user, password, ""),
            });

        var clientNonce = RandomNumberGenerator.GetBytes(32);

        // �� Э��
        WriteTs(stream, BuildSpnegoInit(sspi.GetOutgoingBlob((byte[]?)null, out _) ?? []), clientNonce);
        var reply1 = ReadTs(stream);
        var challenge = PickNtlm(reply1);
        Console.WriteLine($"�� ��ս {challenge.Length} �ֽ� errorCode 0x{PickError(reply1):X8}");

        // �� ��֤
        var type3 = sspi.GetOutgoingBlob(challenge, out var status2) ?? [];
        Console.WriteLine($"�� Type3 {type3.Length} �ֽ�,SSPI ״̬ {status2}");
        WriteTs(stream, Der.Context(1, Der.Sequence(Der.ContextOctetString(2, type3))), clientNonce);
        var reply2 = ReadTs(stream);
        Console.WriteLine($"�� �ذ� {reply2.Length} �ֽ� errorCode 0x{PickError(reply2):X8}");

        // ��b �ѷ���˵���β����ι�� SSPI��
        // ������������ NegTokenResp û�� [0] EXPLICIT ���(RFC 4178 Ҫ����),
        // ԭ��ι��ȥ SSPI ֱ�Ӹ� GenericFailure���Ȱ� A1 ��ǲ����ٲ��� [0] ιһ��:
        // ��һ��д������ Windows �Լ��� SPNEGO �ͻ��˽���������,��һ�־��Ƿ�����ϵ�д����
        var final = PickNegoToken(reply2);
        Console.WriteLine($"�� ��β���� {final.Length} �ֽ�: {Convert.ToHexString(final)}");
        if (final.Length > 0)
        {
            var inner = StripTopContext(final);
            foreach (var (name, body) in new (string, byte[])[]
                     {
                         ("ԭ��", final),
                         ("��� [1] �� [0]", Der.Context(0, inner)),
                         ("ֻ�� [1]", inner),
                     })
            {
                var extra = sspi.GetOutgoingBlob(body, out var status3);
                Console.WriteLine($"�� ι�롸{name}��({body.Length} �ֽ�) �� ״̬ {status3},��� {extra?.Length ?? 0} �ֽ�"
                                  + (extra is { Length: > 0 } e ? $" {Convert.ToHexString(e)}" : ""));
                if (status3 is System.Net.Security.NegotiateAuthenticationStatusCode.Completed
                    or System.Net.Security.NegotiateAuthenticationStatusCode.ContinueNeeded)
                    break;
            }
        }

        // �ܷ����:˭�ܽ�˭
        var probe = Der.Concat("probe-"u8.ToArray(), clientNonce);
        var sspiSealed = new System.Buffers.ArrayBufferWriter<byte>();
        var wrapStatus = sspi.Wrap(probe, sspiSealed, true, out var encrypted);
        var sspiBytes = sspiSealed.WrittenSpan.ToArray();
        Console.WriteLine($"SSPI Wrap ״̬ {wrapStatus} ����={encrypted} {sspiBytes.Length} �ֽ�: {Convert.ToHexString(sspiBytes)}");

        var mine = new RdpNtlm(user, "", password, Environment.MachineName);
        var myType3 = mine.CreateAuthenticate(challenge);
        Console.WriteLine($"���� Type3 {myType3.Length} �ֽ�(����������Ự��Կ)");
        try
        {
            var recovered = mine.Unseal(sspiBytes);
            var ok = recovered.AsSpan().SequenceEqual(probe);
            Console.WriteLine($"���� Unseal(SSPI ����) => {(ok ? "����һ��,�Ự��Կ��ǩ�����ֶ���" : $"���Ĳ�һ��: {Convert.ToHexString(recovered)}")}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"���� Unseal(SSPI ����) ʧ��: {ex.Message}");
        }

        var mySealed = mine.Seal(probe);
        Console.WriteLine($"���� Seal {mySealed.Length} �ֽ�: {Convert.ToHexString(mySealed)}");

        // �� pubKeyAuth(ȫ�� SSPI ��)
        var certificate = connection.ServerCertificate ?? throw new RdpException("û�õ�֤��");
        using var rsa = certificate.GetRSAPublicKey() ?? throw new RdpException("û�� RSA ��Կ");
        var publicKey = rsa.ExportSubjectPublicKeyInfo();
        var hash = SHA256.HashData(Der.Concat(
            System.Text.Encoding.ASCII.GetBytes("CredSSP Client-To-Server Binding Hash\0"), clientNonce, publicKey));

        var bound = new System.Buffers.ArrayBufferWriter<byte>();
        var boundStatus = sspi.Wrap(hash, bound, true, out _);
        var boundBytes = bound.WrittenSpan.ToArray();
        Console.WriteLine($"�� �󶨹�ϣ {Convert.ToHexString(hash)} Wrap ״̬ {boundStatus} {boundBytes.Length} �ֽ�");

        var message = Der.Sequence(
            Der.Context(0, Der.Integer(6)),
            Der.ContextOctetString(3, boundBytes),
            Der.ContextOctetString(5, clientNonce));
        stream.Write(message);
        stream.Flush();

        var reply3 = ReadTs(stream);
        Console.WriteLine($"�� �ذ� {reply3.Length} �ֽ� errorCode 0x{PickError(reply3):X8}: {Convert.ToHexString(reply3)}");
        return PickError(reply3) == 0 ? 0 : 1;
    }
    catch (Exception ex)
    {
        var inner = ex.InnerException is null ? "" : $" <- {ex.InnerException.GetType().Name}: {ex.InnerException.Message}";
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message}{inner}");
        return 1;
    }
}

// ---- mechListMIC:����˻� accept_incomplete ��ͻ��˵ò�һ�� MIC ----
static int MicVariants(string host, int port, string user, string password, int variant)
{
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
        });

        var stream = connection.Stream;
        var ntlm = new RdpNtlm(user, "", password, Environment.MachineName);
        var clientNonce = RandomNumberGenerator.GetBytes(32);

        WriteTs(stream, BuildSpnegoInit(ntlm.CreateNegotiate()), clientNonce);
        var challenge = PickNtlm(ReadTs(stream));

        WriteTs(stream, Der.Context(1, Der.Sequence(Der.ContextOctetString(2, ntlm.CreateAuthenticate(challenge)))), clientNonce);
        var reply2 = ReadTs(stream);

        var final = PickNegoToken(reply2);
        var (state, serverMic) = ParseNegTokenResp(final);
        Console.WriteLine($"[v{variant}] �������β���� {final.Length} �ֽ� negState={state} MIC={Convert.ToHexString(serverMic)}");

        // MIC �������� NegTokenInit �� mechTypes �� DER
        var mechList = Der.Sequence([0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A]);
        var mic = ntlm.Sign(mechList);
        Console.WriteLine($"[v{variant}] �ͻ��� MIC {Convert.ToHexString(mic)}");

        var certificate = connection.ServerCertificate ?? throw new RdpException("û�õ�֤��");
        using var rsa = certificate.GetRSAPublicKey() ?? throw new RdpException("û�� RSA ��Կ");
        var hash = SHA256.HashData(Der.Concat(
            System.Text.Encoding.ASCII.GetBytes("CredSSP Client-To-Server Binding Hash\0"),
            clientNonce, rsa.ExportSubjectPublicKeyInfo()));

        // ��ǩ����ɺ�����к�/��λ�ðڷ�
        switch (variant & 3)
        {
            case 0:
                ntlm.SetSendSequence(0);
                break;
            case 1:
                break;
            case 2:
                ntlm.ResetSeal(0);
                break;
            default:
                ntlm.ResetSeal(1);
                break;
        }

        var pubKeyAuth = ntlm.Seal(hash);
        var micToken = Der.Context(1, Der.Sequence(Der.ContextOctetString(3, mic)));

        var parts = new List<byte[]> { Der.Context(0, Der.Integer(6)) };
        if (variant >= 4)
            parts.Add(micToken);
        parts.Add(Der.ContextOctetString(3, pubKeyAuth));
        parts.Add(Der.ContextOctetString(5, clientNonce));

        if (variant < 4)
        {
            // �Ȱ� MIC ��������ȥ
            var micOnly = Der.Sequence(
                Der.Context(0, Der.Integer(6)),
                micToken,
                Der.ContextOctetString(5, clientNonce));
            Console.WriteLine($"[v{variant}] �� MIC ���� {micOnly.Length} �ֽ�: {Convert.ToHexString(micOnly)}");
            stream.Write(micOnly);
            stream.Flush();

            var micReply = ReadTs(stream);
            var (state2, mic2) = ParseNegTokenResp(PickNegoToken(micReply));
            Console.WriteLine($"[v{variant}] �� {micReply.Length} �ֽ� errorCode 0x{PickError(micReply):X8} negState={state2} MIC={Convert.ToHexString(mic2)}");
        }

        var message = Der.Sequence([.. parts]);
        Console.WriteLine($"[v{variant}] �� pubKeyAuth(���к� {variant & 3}) {message.Length} �ֽ�");
        stream.Write(message);
        stream.Flush();

        var reply = ReadTs(stream);
        var code = PickError(reply);
        Console.WriteLine($"[v{variant}] �� {reply.Length} �ֽ� errorCode 0x{code:X8}");
        return 0;
    }
    catch (Exception ex)
    {
        var inner = ex.InnerException is null ? "" : $" <- {ex.InnerException.GetType().Name}: {ex.InnerException.Message}";
        Console.WriteLine($"[v{variant}] {ex.GetType().Name}: {ex.Message}{inner}");
        return 1;
    }
}

// ---- TLS ��¼���ֽ���ӡ:��������� pubKeyAuth ֮�󵽵׷���ʲô ----
static int TapWire(string host, int port, string user, string password, int variant = 0)
{
    try
    {
        using var client = new TcpClient();
        client.Connect(host, port);
        var tap = new TapStream(client.GetStream());
        tap.ReadTimeout = 15000;

        var request = RdpNegotiation.BuildConnectionRequest(RdpProtocol.Hybrid | RdpProtocol.HybridEx);
        tap.Write(request, 0, request.Length);
        var confirm = RdpConnection.ReadTpkt(tap);
        var result = RdpNegotiation.ParseConnectionConfirm(confirm);
        Console.WriteLine($"Э�̽�� {result.Protocol}");

        var tls = new SslStream(tap, leaveInnerStreamOpen: true, (_, _, _, _) => true);
        tls.AuthenticateAsClient(new System.Net.Security.SslClientAuthenticationOptions
        {
            TargetHost = host,
            EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls12,
            CertificateRevocationCheckMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
        });
        Console.WriteLine($"TLS {tls.SslProtocol} {tls.NegotiatedCipherSuite}");

        var certificate = new X509Certificate2(tls.RemoteCertificate!);
        using var rsa = certificate.GetRSAPublicKey()!;
        var publicKey = rsa.ExportSubjectPublicKeyInfo();

        tap.Reset();
        try
        {
            RdpCredSsp.Authenticate(tls, publicKey, user, "", password, line => Console.WriteLine("   " + line),
                variant, certificateDer: certificate.RawData, spn: $"TERMSRV/{host}",
                cipherSuite: tls.NegotiatedCipherSuite);
            Console.WriteLine("CredSSP ͨ��");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"�״� {ex.GetType().Name}: {ex.Message} <- {ex.InnerException?.GetType().Name}: {ex.InnerException?.Message}");
        }

        Console.WriteLine("---- ����ԭʼ�ֽ� ----");
        foreach (var line in tap.Dump().Split('\n'))
            Console.WriteLine("  " + line);
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message} <- {ex.InnerException?.Message}");
        return 1;
    }
}

// NegTokenResp{ negState [0] ENUMERATED, mechListMIC [3] OCTET STRING }
static (int State, byte[] Mic) ParseNegTokenResp(byte[] token)
{
    var state = -1;
    byte[] mic = [];

    var reader = new DerReader(token);
    while (reader.HasMore)
    {
        var (tag, body) = reader.ReadElement();
        switch (tag)
        {
            case 0xA0:
                state = new DerReader(body).ReadInteger();
                break;
            case 0xA3:
                mic = new DerReader(body).ReadOctetString();
                break;
            case 0xA1 or 0x30:
            {
                var (nestedState, nestedMic) = ParseNegTokenResp(body);
                if (nestedState >= 0)
                    state = nestedState;
                if (nestedMic.Length > 0)
                    mic = nestedMic;
                break;
            }
        }
    }

    return (state, mic);
}

// �� TSRequest �� negoTokens [1] ��ĵ�һ������ȡ����(ԭ��,���� SPNEGO)��
static byte[] PickNegoToken(byte[] body)
{
    var outer = new DerReader(body);
    while (outer.HasMore)
    {
        var (tag, item) = outer.ReadElement();
        if (tag != 0xA1)
            continue;

        var reader = new DerReader(item);
        while (reader.HasMore)
        {
            var (listTag, listBody) = reader.ReadElement();
            if (listTag != 0x30)
                continue;

            var list = new DerReader(listBody);
            while (list.HasMore)
            {
                var (itemTag, itemBody) = list.ReadElement();
                if (itemTag != 0x30)
                    continue;

                var token = new DerReader(itemBody);
                if (!token.HasMore)
                    continue;

                var (tokenTag, tokenBody) = token.ReadElement();
                if (tokenTag == 0xA0)
                    return new DerReader(tokenBody).ReadOctetString();
            }
        }
    }

    return [];
}

// ---- ���:CredSSP �ߵ��� ----

static int LiveCredSsp(string host, int port, string user, string password, string domain, int probeVariant = 0)
{
    var logs = new List<string>();
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            TimeoutSeconds = 15,
            // ���ʱ�� Connect(�� RdpTap)����־ֱ�ӽ� Console:ԭ���� logs �б�ֻ�� Connect
            // ���غ�һ���� dump,���� CredSSP �׶� tap д��ļ�¼��Ҳ���ᱻ��ӡ������
            Log = line => Console.WriteLine("   " + line),
        });

        RdpCredSsp.Authenticate(connection, user, domain, password, line => Console.WriteLine("   " + line), probeVariant);
        Console.WriteLine("CredSSP ͨ��");
        return 0;
    }
    catch (Exception ex)
    {
        foreach (var line in logs)
            Console.WriteLine("   " + line);
        // TLS �ǲ��ʧ��ֻ����� InnerException ��(���� alert: decryption_failed /
        // access_denied),�������������ֻ�ܿ���һ��û�õ� IOException��
        var inner = ex.InnerException;
        var detail = inner is null ? "" : $"  �ڲ�:{inner.GetType().Name}: {inner.Message}";
        if (inner is System.ComponentModel.Win32Exception w32)
            detail += $"  ���� 0x{w32.NativeErrorCode:X8}";
        if (inner?.InnerException is { } deeper)
        {
            detail += $"  ���ڲ�:{deeper.GetType().Name}: {deeper.Message}";
            if (deeper is System.ComponentModel.Win32Exception w32d)
                detail += $"  ���� 0x{w32d.NativeErrorCode:X8}";
        }
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message}{detail}");
        return 1;
    }
}

// ---- �ñ��� SSPI ����һ�� NegTokenInit ����,�����е����ֽڶԱ� ----
static int DumpSspiToken(string host, string user, string password)
{
    try
    {
        var auth = new System.Net.Security.NegotiateAuthentication(new System.Net.Security.NegotiateAuthenticationClientOptions
        {
            Package = "Negotiate",
            TargetName = $"TERMSRV/{host}",
            Credential = new NetworkCredential(user, password, ""),
        });

        var blob = auth.GetOutgoingBlob((byte[]?)null, out var status);
        Console.WriteLine($"SSPI ״̬ {status},{blob?.Length ?? 0} �ֽ�");
        Console.WriteLine(Convert.ToHexString(blob ?? []));

        Console.WriteLine("---- ���� ----");
        var mine = new RdpNtlm(user, "", password, Environment.MachineName).CreateNegotiate();
        Console.WriteLine(Convert.ToHexString(mine));
        return 0;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"{ex.GetType().Name}: {ex.Message}");
        return 1;
    }
}

// ---- SPNEGO / NTLM ���ʵ�� ----
static int ExperimentNegotiate(string host, int port, string user, string password, int only)
{
    byte[] ntlmOid = [0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A];
    byte[] spnegoOid = [0x06, 0x06, 0x2B, 0x06, 0x01, 0x05, 0x05, 0x02];

    // SSPI ���ɵ��� NTLM Э�̰�,�����������顣
    var sspi = new System.Net.Security.NegotiateAuthentication(new System.Net.Security.NegotiateAuthenticationClientOptions
    {
        Package = "Negotiate",
        TargetName = $"TERMSRV/{host}",
        Credential = new NetworkCredential(user, password, ""),
    });
    var sspiToken = sspi.GetOutgoingBlob((byte[]?)null, out _) ?? [];

    for (var variant = 0; variant < 8; variant++)
    {
        if (only >= 0 && variant != only)
            continue;

        Console.WriteLine($"== ���� {variant}");
        try
        {
            using var connection = RdpConnection.Connect(new RdpConnectOptions
            {
                Host = host,
                Port = port,
                RequestedProtocols = RdpProtocol.Hybrid | RdpProtocol.HybridEx,
                TimeoutSeconds = 15,
            });

            var ntlm = new RdpNtlm(user, "", password, Environment.MachineName);

            var ntlmMessage = variant switch
            {
                4 => sspiToken,                                   // SSPI �����
                5 => ntlm.CreateNegotiate(),                      // ����,�� 0 һ��
                6 => ForceVersion(ntlm.CreateNegotiate()),        // ���� + Version �ֶ�
                7 => ntlm.CreateNegotiate(),
                _ => ntlm.CreateNegotiate(),
            };

            var mechToken = Der.ContextOctetString(2, ntlmMessage);
            var mechTypes = variant == 7
                ? Der.Context(0, Der.Sequence(ntlmOid, [0x06, 0x0A, 0x2B, 0x06, 0x01, 0x04, 0x01, 0x82, 0x37, 0x02, 0x02, 0x0A]))
                : Der.Context(0, Der.Sequence(ntlmOid));

            var init = Der.Sequence(mechTypes, mechToken);
            var token = variant == 5
                ? Der.Sequence(mechToken)                       // ��һ�� mechTypes
                : Der.Tagged(0x60, Der.Concat(spnegoOid, Der.Context(0, init)));

            var negoData = Der.Context(1, Der.Sequence(Der.Sequence(Der.ContextOctetString(0, token))));

            var message = Der.Sequence(Der.Context(0, Der.Integer(6)), negoData);
            Console.WriteLine($"   ���� {message.Length} �ֽ�: {Convert.ToHexString(message)}");
            connection.Stream.Write(message);
            connection.Stream.Flush();

            var buffer = new byte[1024];
            connection.Stream.ReadTimeout = 10000;
            var read = connection.Stream.Read(buffer, 0, buffer.Length);
            Console.WriteLine($"   �ذ� {read} �ֽ�: {Convert.ToHexString(buffer.AsSpan(0, Math.Max(read, 0)))}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"   {ex.GetType().Name}: {ex.Message}");
        }
    }

    return 0;
}

// �� 32 �ֽ�ͷ�� Type1 �ĳ� 40 �ֽ�(�� Version �ṹ�� VERSION ��־)
static byte[] ForceVersion(byte[] message)
{
    var flags = BitConverter.ToUInt32(message, 28) | 0x02000000u;
    var result = new byte[40];
    Array.Copy(message, 0, result, 0, 32);
    BitConverter.GetBytes(flags).CopyTo(result, 28);
    // 0x0A00614A = Windows 10 �ڲ��汾��,0x0000000F = NTLMSSP_REVISION_W2K3
    new byte[] { 0x0A, 0x00, 0x61, 0x4A, 0x00, 0x00, 0x00, 0x0F }.CopyTo(result, 32);
    return result;
}

// ---- ���ؼٷ����:֤��������һ��ı����� TLS ��װ����Ǣ�� ----
static async Task<int> RunFakeServer()
{
    const int port = 13389;
    var listener = new TcpListener(IPAddress.Loopback, port);
    listener.Start();

    var serverTask = Task.Run(async () =>
    {
        var requestOk = false;
        for (var round = 0; round < 2; round++)
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();

            var packet = RdpConnection.ReadTpkt(stream);
            requestOk = packet.Length == 19 && packet[5] == 0xE0 && packet[11] == 0x01 && packet[15] == 0x0B;
            Console.WriteLine($"������յ��������� {packet.Length} �ֽ�,���ݺϷ�={requestOk}");

            // ��һ��ѡ�� Hybrid ��ȷ�ϰ�
            var response = new byte[]
            {
                0x03, 0x00, 0x00, 0x13, 0x0E, 0xD0, 0x00, 0x00, 0x12, 0x34, 0x00,
                0x02, 0x01, 0x08, 0x00, 0x08, 0x00, 0x00, 0x00,
            };
            stream.Write(response);

            using var certificate = CreateSelfSigned();
            using var tls = new System.Net.Security.SslStream(stream, false);
            try
            {
                await tls.AuthenticateAsServerAsync(certificate, false, System.Security.Authentication.SslProtocols.Tls12, false);
            }
            catch
            {
                // �ͻ��˻���Ϊָ�Ʋ��Զ������Ͽ�,���ﲻ�ù�
            }
        }

        return requestOk;
    });

    var logs = new List<string>();
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = "127.0.0.1",
            Port = port,
            RequestedProtocols = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx,
            Log = logs.Add,
        });

        // �Ȱ��������Ӷ�����,�ٵȷ������������ ���� �� await �Ļ����߻����,ֱ��������
        var protocolOk = connection.Result.Protocol == RdpProtocol.Hybrid;
        var certOk = connection.CertificateSha256.Length == 64;
        Console.WriteLine($"�ͻ��˿��� protocol={connection.Result.Protocol} ֤��ָ��={connection.CertificateSha256[..16]}...");

        // ָ�ƶԲ���ʱӦ��ֱ�ӱ���(�ڶ��������ɼٷ���˵� 2 �ֽӴ�)
        var mismatchCaught = false;
        try
        {
            using var wrong = RdpConnection.Connect(new RdpConnectOptions
            {
                Host = "127.0.0.1",
                Port = port,
                ExpectedFingerprint = "0000000000000000000000000000000000000000000000000000000000000000",
            });
            _ = wrong;
        }
        catch (RdpException)
        {
            mismatchCaught = true;
        }

        var requestOk = await serverTask;
        Console.WriteLine($"���������Ϸ�={requestOk} Э��һ��={protocolOk} ָ�Ƴ�����ȷ={certOk}");
        Console.WriteLine($"ָ�Ʋ�һ�±���={mismatchCaught}");
        return requestOk && protocolOk && certOk && mismatchCaught ? 0 : 1;
    }
    catch (Exception ex)
    {
        Console.WriteLine($"�ٷ���˲����״� {ex.GetType().Name}: {ex.Message}");
        return 1;
    }
    finally
    {
        listener.Stop();
    }
}

// ---- ������:ֻ��Э�� + TLS,�ܵ���һ���ͱ�����һ�� ----
static int RealServer(string host, int port, RdpProtocol requested, bool expectReject)
{
    Console.WriteLine($"-- ����Э�� 0x{(int)requested:X}{(expectReject ? "(Ԥ�ڱ���)" : "")}");
    var logs = new List<string>();
    try
    {
        using var connection = RdpConnection.Connect(new RdpConnectOptions
        {
            Host = host,
            Port = port,
            RequestedProtocols = requested,
            Log = logs.Add,
        });

        foreach (var line in logs)
            Console.WriteLine("   " + line);

        if (!expectReject)
            return 0;

        Console.WriteLine("   Ԥ�ڱ��ܾ�,ȴ������");
        return 1;
    }
    catch (Exception ex)
    {
        foreach (var line in logs)
            Console.WriteLine("   " + line);

        var message = ex.Message.Replace("\n", " / ");
        Console.WriteLine($"   {ex.GetType().Name}: {message}");
        return expectReject && ex is RdpException ? 0 : 1;
    }
}

static X509Certificate2 CreateSelfSigned()
{
    using var rsa = RSA.Create(2048);
    var request = new CertificateRequest("CN=talos-rdp-probe", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
    return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
}

/// <summary>�����˵�ԭʼ�ֽ�(���ܺ�� TLS ��¼)����������ӡ,�����ֱ桰�Զ˷���ʲô���͡����������ڽ����Ϲ��ˡ���</summary>
sealed class TapStream : Stream
{
    private readonly Stream _inner;
    private readonly List<string> _log = [];

    public TapStream(Stream inner) => _inner = inner;

    public void Reset() => _log.Clear();

    public string Dump() => string.Join("\n", _log);

    private void Record(char dir, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
            return;

        var head = data.Length >= 5
            ? $"type=0x{data[0]:X2} ver=0x{data[1]:X2}{data[2]:X2} len={(data[3] << 8) | data[4]}"
            : "�̰�";
        _log.Add($"{dir} {data.Length} �ֽ� {head}: {Convert.ToHexString(data[..Math.Min(data.Length, 64)])}");
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = _inner.Read(buffer, offset, count);
        if (read > 0)
            Record('��', buffer.AsSpan(offset, read));
        else
            _log.Add("�� 0 �ֽ�(�Զ˹ر�)");
        return read;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        Record('��', buffer.AsSpan(offset, count));
        _inner.Write(buffer, offset, count);
    }

    public override bool CanRead => _inner.CanRead;
    public override bool CanWrite => _inner.CanWrite;
    public override bool CanSeek => false;
    public override void Flush() => _inner.Flush();
    public override long Length => _inner.Length;
    public override long Position { get => _inner.Position; set => _inner.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int ReadTimeout { get => _inner.ReadTimeout; set => _inner.ReadTimeout = value; }
    public override int WriteTimeout { get => _inner.WriteTimeout; set => _inner.WriteTimeout = value; }
}
