namespace TalosDesk.Rdp;

/// <summary>TS_KEYBOARD_EVENT 的 keyboardFlags(MS-RDPBCGR 2.2.8.1.1.3.1.1)。</summary>
public static class RdpKeyboard
{
    /// <summary>扩展键(方向键、Home/End、右 Ctrl/Alt 等)。</summary>
    public const ushort Extended = 0x0100;

    public const ushort Down = 0x4000;

    public const ushort Release = 0x8000;
}

/// <summary>TS_POINTER_EVENT 的 pointerFlags(MS-RDPBCGR 2.2.8.1.1.3.1.4)。</summary>
public static class RdpPointer
{
    /// <summary>滚轮一格,配合 <see cref="WheelNegative"/> 表示方向。</summary>
    public const ushort Wheel = 0x0200;

    public const ushort WheelNegative = 0x0100;

    /// <summary>横向滚轮,同样配合 <see cref="WheelNegative"/>。</summary>
    public const ushort HWheel = 0x0400;

    public const ushort Move = 0x0800;

    public const ushort Button1 = 0x1000;

    public const ushort Button2 = 0x2000;

    public const ushort Button3 = 0x4000;

    public const ushort Down = 0x8000;
}

/// <summary>
/// 客户端输入事件(键盘/鼠标),两条路都能走:
///   · 慢路径 TS_INPUT_PDU(pduType2 = 0x1C):装在 MCS Send Data Request 里,事件带时间戳,每条约 12 字节;
///   · FastPath TS_FP_INPUT_PDU:裸发,事件无时间戳,键盘 2 字节/鼠标 7 字节。mstsc 用后者。
/// 参照 MS-RDPBCGR 2.2.8.1。
/// </summary>
public static class RdpInput
{
    private const byte PduType2Input = 0x1C;

    private const ushort InputEventSync = 0x0000;
    private const ushort InputEventScancode = 0x0004;
    private const ushort InputEventUnicode = 0x0005;
    private const ushort InputEventMouse = 0x8001;

    /// <summary>键按下。scanCode 是 PS/2 扫描码(例如 'A' = 0x1E),不是虚拟键码。</summary>
    public static byte[] BuildKeyDown(ushort clientChannel, uint shareId, ushort scanCode, bool extended = false) =>
        BuildKeyboard(clientChannel, shareId, scanCode, down: true, extended);

    /// <summary>键抬起。</summary>
    public static byte[] BuildKeyUp(ushort clientChannel, uint shareId, ushort scanCode, bool extended = false) =>
        BuildKeyboard(clientChannel, shareId, scanCode, down: false, extended);

    public static byte[] BuildKeyboard(
        ushort clientChannel, uint shareId, ushort scanCode, bool down, bool extended = false)
    {
        var flags = (ushort)(down ? RdpKeyboard.Down : RdpKeyboard.Release);
        if (extended)
            flags |= RdpKeyboard.Extended;

        // messageType 叫 INPUT_EVENT_SCANCODE,keyCode 字段要填 PS/2 扫描码:
        //   字母/数字/F1~F12 是单字节扫描码;方向键、Win、右 Ctrl/Alt、小键盘 ÷ 等是扩展键,
        //   除了要传它本来的码值,还必须带上 KBDFLAGS_EXTENDED,否则服务端会当成另一个键。
        var ev = new RdpWriter()
            .UInt32(EventTime())
            .UInt16(InputEventScancode)
            .UInt16(flags)
            .UInt16(scanCode)
            .ToArray();

        return BuildInputPdu(clientChannel, shareId, ev);
    }

    /// <summary>鼠标事件。坐标是桌面绝对坐标,按下时 flags 要同时带 <see cref="RdpPointer.Down"/> 和按键位。</summary>
    public static byte[] BuildMouse(ushort clientChannel, uint shareId, ushort flags, ushort x, ushort y)
    {
        var ev = new RdpWriter()
            .UInt32(EventTime())
            .UInt16(InputEventMouse)
            .UInt16(flags)
            .UInt16(x)
            .UInt16(y)
            .ToArray();

        return BuildInputPdu(clientChannel, shareId, ev);
    }

    /// <summary>只移动光标。</summary>
    public static byte[] BuildMouseMove(ushort clientChannel, uint shareId, ushort x, ushort y) =>
        BuildMouse(clientChannel, shareId, RdpPointer.Move, x, y);

    /// <summary>按下或抬起某个键(1/2/3 对应左/右/中)。</summary>
    public static byte[] BuildMouseButton(
        ushort clientChannel, uint shareId, int button, bool down, ushort x, ushort y)
    {
        var flags = button switch
        {
            1 => RdpPointer.Button1,
            2 => RdpPointer.Button2,
            3 => RdpPointer.Button3,
            _ => throw new RdpException($"鼠标键只能是 1/2/3,收到 {button}"),
        };

        if (down)
            flags |= RdpPointer.Down;

        return BuildMouse(clientChannel, shareId, flags, x, y);
    }

    /// <summary>单击:按下和抬起两个事件打包在同一条 PDU 里,省一次往返。</summary>
    public static byte[] BuildClick(ushort clientChannel, uint shareId, int button, ushort x, ushort y)
    {
        var flags = button switch
        {
            1 => RdpPointer.Button1,
            2 => RdpPointer.Button2,
            3 => RdpPointer.Button3,
            _ => throw new RdpException($"鼠标键只能是 1/2/3,收到 {button}"),
        };

        var time = EventTime();
        var down = new RdpWriter()
            .UInt32(time).UInt16(InputEventMouse).UInt16((ushort)(flags | RdpPointer.Down))
            .UInt16(x).UInt16(y).ToArray();
        var up = new RdpWriter()
            .UInt32(time).UInt16(InputEventMouse).UInt16(flags)
            .UInt16(x).UInt16(y).ToArray();

        return BuildInputPdu(clientChannel, shareId, down, up);
    }

    /// <summary>滚轮,notches 为正向上、为负向下。</summary>
    public static byte[] BuildWheel(ushort clientChannel, uint shareId, int notches, ushort x, ushort y)
    {
        // 一次 PDU 只带一个方向的量,超出 255 格的极端情况直接钳住。
        var amount = (ushort)Math.Clamp(Math.Abs(notches), 1, 255);
        var flags = (ushort)(RdpPointer.Wheel | amount);
        if (notches < 0)
            flags |= RdpPointer.WheelNegative;

        return BuildMouse(clientChannel, shareId, flags, x, y);
    }

    /// <summary>
    /// 把若干条已编码的 TS_INPUT_EVENT 包成 TS_INPUT_PDU。
    /// 结构:numberEvents(2) + pad2Octets(2) + 事件数组。
    /// </summary>
    public static byte[] BuildInputPdu(ushort clientChannel, uint shareId, params byte[][] events)
    {
        var writer = new RdpWriter()
            .UInt16((ushort)events.Length)
            .UInt16(0);                 // pad2Octets

        foreach (var ev in events)
            writer.Raw(ev);

        return RdpSharePdus.Wrap(clientChannel, shareId, PduType2Input, writer.ToArray());
    }

    // ── 以下都是 FastPath(MS-RDPBCGR 2.2.8.1.2)。
    // FastPath 的「瘦身」是真的重排字段,不是把慢路径的结构原样搬过来:
    //   · 慢路径每条事件都带 eventTime(4 字节)和一个 2 字节的 messageType;
    //   · FastPath 把「事件类型」压进 eventHeader,时间戳直接取消。
    // 键盘因此从 12 字节缩到 2 字节,鼠标从 12 字节缩到 7 字节。
    //
    // eventHeader 的位序是这条路上最容易弄反的一处:
    //   eventCode = 高 3 位(bit 5~7),eventFlags = 低 5 位(bit 0~4) —— 即 eventCode << 5 | flags。
    // 写成 flags << 3 | eventCode 也能编译、也能发出去、服务端也不报协议错,
    // 但键盘会被当鼠标、鼠标会被当键盘,表现就是「输入被收了没事发生」。
    // 对照实现:FreeRDP fastpath_read_input_event_header 里 eventCode = header >> 5。
    private const byte EventCodeScancode = 0x0;
    private const byte EventCodeMouse = 0x1;
    private const byte EventCodeSync = 0x3;

    /// <summary>键抬起。注意:FastPath 用「抬起的位」表示抬起,和慢路径的 KBD_FLAGS_RELEASE 不是一回事。</summary>
    private const byte KbdFastpathRelease = 0x01;

    /// <summary>扩展键(方向键、Win、右 Ctrl/Alt 等)。</summary>
    private const byte KbdFastpathExtended = 0x02;

    /// <summary>
    /// 单条 FastPath 键盘事件(2 字节):eventHeader + keyCode。
    /// eventHeader = eventCode(高 3 位,SCANCODE=0) | eventFlags(低 5 位)。
    /// </summary>
    public static byte[] KeyEvent(ushort scanCode, bool down, bool extended = false)
    {
        byte flags = 0;
        if (!down)
            flags |= KbdFastpathRelease;
        if (extended)
            flags |= KbdFastpathExtended;

        // PS/2 扫描码是单字节,高位只会是 0xE0/0xE1 那种前缀,靠 extended 位表达,不进 keyCode。
        return [(byte)(EventCodeScancode << 5 | flags), (byte)scanCode];
    }

    /// <summary>单条 FastPath 鼠标事件(7 字节):eventHeader + pointerFlags + x + y。</summary>
    public static byte[] MouseEvent(ushort flags, ushort x, ushort y) =>
        new RdpWriter()
            .Byte(EventCodeMouse << 5)  // eventFlags 这 5 位规范要求置 0,按键状态全在 pointerFlags 里
            .UInt16(flags)
            .UInt16(x)
            .UInt16(y)
            .ToArray();

    /// <summary>单条 FastPath 同步事件(1 字节),用来告诉服务端 CapsLock/NumLock 等指示灯的初始状态。</summary>
    public static byte[] SyncEvent(bool numLock = false, bool capsLock = false, bool scrollLock = false)
    {
        byte toggle = 0;
        if (scrollLock) toggle |= 0x01;
        if (numLock) toggle |= 0x02;
        if (capsLock) toggle |= 0x04;

        return [(byte)(EventCodeSync << 5 | toggle)];
    }

    /// <summary>
    /// length 字段是否只算事件字节(不含 fpInputHeader/length1)。
    /// 探针用一个环境变量把它切成两种写法做单变量对照:规范在输入方向上只说了
    /// “长度”而没说含不含头,这一字之差恰好能解释“服务端收了但不当回事”。
    /// </summary>
    private static readonly bool LengthExcludesHeader =
        string.Equals(Environment.GetEnvironmentVariable("TALOS_FP_LEN"), "excl", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 包成 TS_FP_INPUT_PDU(MS-RDPBCGR 2.2.8.1.2)。
    /// 结构:fpInputHeader(1) + length1(1,必要时再加 1 字节 length2) + 事件数组。
    /// 事件个数压在 fpInputHeader 的中间 4 位里(1~15 个,超过 15 才需要额外的 numEvents 字节)。
    ///
    /// 两个容易踩的坑:
    ///   1. 那个 length 字节不能省。省了服务端会把第一条事件的首字节当成长度,后面全部错位,
    ///      表现为“它静静地等到更多数据、然后断链”——和传输层无关。
    ///   2. 这条 PDU 不套 TPKT / X.224 / MCS —— 这三层都被 FastPath 取代了,
    ///      fpInputHeader「就占据 TPKT 头第一个字节的位置」,必须原样写到流上(见
    ///      <see cref="RdpConnection.WriteRaw"/>)。好在 action 位为 0 时首字节落在 0x04~0x3C,
    ///      天然不会和 TPKT 的 0x03 撞车,服务端凭首字节就能判定这是 FastPath。
    /// </summary>
    public static byte[] BuildFastPathInput(params byte[][] events)
    {
        if (events.Length is < 1 or > 15)
            throw new RdpException($"一条 FastPath 输入 PDU 只能带 1~15 个事件,收到 {events.Length}");

        var body = new RdpWriter();
        foreach (var ev in events)
            body.Raw(ev);
        var bodyBytes = body.ToArray();

        // length 的语义规范描述得模糊,只能实测:两种算法都试过,用环境变量切。
        //   incl(默认)= 含头的整条 PDU 长度(和输出方向一致,那条路已在本机实机验证);
        //   excl       = 只算事件字节。
        // 两者差 2 字节:如果服务端按 excl 解读而我们发 incl,它就会一直“再等 2 字节”,
        // 于是后面每一条输入都被卡住——现象恰好是“被接受但什么也不发生”。
        const int headerBytes = 2;          // fpInputHeader + length1
        int total;
        bool wide;
        if (LengthExcludesHeader)
        {
            total = bodyBytes.Length;
            wide = total >= 0x80;
        }
        else
        {
            total = bodyBytes.Length + headerBytes;
            wide = total >= 0x7F;           // 从 0x7F 起要用 length2,那多出来的 1 字节也算进总长
            if (wide)
                total++;
        }

        // fpInputHeader:action(低 2 位,0 = FastPath) | numEvents(中 4 位) | flags(高 2 位,MAC/加密)。
        // 走 TLS 时不再有慢路径的 RC4 安全头,flags 恒为 0。
        var writer = new RdpWriter().Byte((byte)(events.Length << 2));
        if (wide)
        {
            writer.Byte((byte)(0x80 | (total >> 8))).Byte((byte)total);
        }
        else
        {
            writer.Byte((byte)total);
        }

        writer.Raw(bodyBytes);
        return writer.ToArray();
    }

    /// <summary>一条 FastPath 键盘事件。</summary>
    public static byte[] BuildFastPathKey(ushort scanCode, bool down, bool extended = false) =>
        BuildFastPathInput(KeyEvent(scanCode, down, extended));

    /// <summary>一条 FastPath 鼠标事件。</summary>
    public static byte[] BuildFastPathMouse(ushort flags, ushort x, ushort y) =>
        BuildFastPathInput(MouseEvent(flags, x, y));

    /// <summary>
    /// 一条 FastPath 鼠标单击。按下和抬起必须是**两条独立事件**:
    /// 拼成一个字节数组传给 <see cref="BuildFastPathInput"/> 时,header 会只数到 1 个事件,
    /// 服务端只读走按下、忽略抬起——画面上看起来就是“点了但没选上”。
    /// </summary>
    public static byte[] BuildFastPathClick(int button, ushort x, ushort y)
    {
        var flags = ButtonFlag(button);
        return BuildFastPathInput(
            MouseEvent((ushort)(flags | RdpPointer.Down), x, y),
            MouseEvent(flags, x, y));
    }

    /// <summary>一条 FastPath 同步事件。</summary>
    public static byte[] BuildFastPathSync(bool numLock = false, bool capsLock = false, bool scrollLock = false) =>
        BuildFastPathInput(SyncEvent(numLock, capsLock, scrollLock));

    /// <summary>
    /// 一条 FastPath 滚轮事件。滚轮量和按键状态挤在同一个 pointerFlags 里:
    /// 低 9 位是格数(1~255),<see cref="RdpPointer.Wheel"/> 表示「这是滚轮」,
    /// <see cref="RdpPointer.WheelNegative"/> 表示向下。notches 为正向上。
    /// </summary>
    public static byte[] BuildFastPathWheel(int notches, ushort x, ushort y)
    {
        var amount = (ushort)Math.Clamp(Math.Abs(notches), 1, 255);
        var flags = (ushort)(RdpPointer.Wheel | amount);
        if (notches < 0)
            flags |= RdpPointer.WheelNegative;

        return BuildFastPathMouse(flags, x, y);
    }

    private static ushort ButtonFlag(int button) => button switch
    {
        1 => RdpPointer.Button1,
        2 => RdpPointer.Button2,
        3 => RdpPointer.Button3,
        _ => throw new RdpException($"鼠标键只能是 1/2/3,收到 {button}"),
    };

    /// <summary>服务端用不到这个时间戳做逻辑,填个单调递增的毫秒数即可。</summary>
    private static uint EventTime() => (uint)Environment.TickCount;
}
