using System.Buffers.Binary;

namespace TalosDesk.Rdp;

/// <summary>
/// 串口重定向的协议常量与字节构建(MS-RDPESP / MS-RDPEFS 2.2.2.x serial)。
/// 常量与结构布局照 FreeRDP winpr 的 comm.h / comm_ioctl.h,和 Windows serial.sys 线上对齐:
/// IOCTL 码值、COMMPROP 64 字节、SERIAL_STATUS 20 字节(含 2 字节对齐填充)必须逐字节一致,
/// 服务端才认。
/// </summary>
public static class RdpSerialProtocol
{
    public const int MaxBufferLength = 64 * 1024;

    // ---- IOCTL_SERIAL_* (winpr comm.h 线上取值;GET/SET_CHARS 与文档互换照线上) ----
    public const uint IoctlSetBaudRate = 0x001B0004;
    public const uint IoctlGetBaudRate = 0x001B0050;
    public const uint IoctlSetLineControl = 0x001B000C;
    public const uint IoctlGetLineControl = 0x001B0054;
    public const uint IoctlSetTimeouts = 0x001B001C;
    public const uint IoctlGetTimeouts = 0x001B0020;
    public const uint IoctlGetChars = 0x001B0058;
    public const uint IoctlSetChars = 0x001B005C;
    public const uint IoctlSetDtr = 0x001B0024;
    public const uint IoctlClrDtr = 0x001B0028;
    public const uint IoctlResetDevice = 0x001B002C;
    public const uint IoctlSetRts = 0x001B0030;
    public const uint IoctlClrRts = 0x001B0034;
    public const uint IoctlSetXoff = 0x001B0038;
    public const uint IoctlSetXon = 0x001B003C;
    public const uint IoctlSetBreakOn = 0x001B0010;
    public const uint IoctlSetBreakOff = 0x001B0014;
    public const uint IoctlSetQueueSize = 0x001B0008;
    public const uint IoctlGetWaitMask = 0x001B0040;
    public const uint IoctlSetWaitMask = 0x001B0044;
    public const uint IoctlWaitOnMask = 0x001B0048;
    public const uint IoctlImmediateChar = 0x001B0018;
    public const uint IoctlPurge = 0x001B004C;
    public const uint IoctlGetHandflow = 0x001B0060;
    public const uint IoctlSetHandflow = 0x001B0064;
    public const uint IoctlGetModemStatus = 0x001B0068;
    public const uint IoctlGetCommStatus = 0x001B006C;
    /// <summary>MS-RDPESP 文档写的 GET_COMMSTATUS 码值;服务端实际多发 0x6C,两个都收。</summary>
    public const uint IoctlGetCommStatusDoc = 0x001B0084;
    public const uint IoctlGetProperties = 0x001B0074;
    public const uint IoctlGetDtrRts = 0x001B0078;
    public const uint IoctlConfigSize = 0x001B0080;

    // ---- 结构长度 ----
    public const int CharsLength = 6;
    public const int LineControlLength = 3;
    public const int HandflowLength = 16;
    public const int TimeoutsLength = 20;
    public const int QueueSizeLength = 8;
    public const int StatusLength = 20;
    public const int PropertiesLength = 64;

    // ---- 事件位(EV_*) ----
    public const uint EvRxChar = 0x0001;
    public const uint EvRxFlag = 0x0002;
    public const uint EvTxEmpty = 0x0004;
    public const uint EvCts = 0x0008;
    public const uint EvDsr = 0x0010;
    public const uint EvRlsd = 0x0020;
    public const uint EvBreak = 0x0040;
    public const uint EvErr = 0x0080;
    public const uint EvRing = 0x0100;
    public const uint EvPErr = 0x0200;
    public const uint EvRx80Full = 0x0400;
    public const uint EvEvent1 = 0x0800;
    public const uint EvEvent2 = 0x1000;
    /// <summary>Linux serial.sys 支持的事件位(照 FreeRDP SERIAL_SYS_SUPPORTED_EV_MASK)。</summary>
    public const uint SupportedEvents = EvRxChar | EvRxFlag | EvTxEmpty | EvCts | EvDsr | EvRlsd |
        EvBreak | EvErr | EvRing | EvRx80Full;

    // ---- 调制解调器状态(MSR)位 ----
    public const uint MsrDcts = 0x01;
    public const uint MsrDdsr = 0x02;
    public const uint MsrTeri = 0x04;
    public const uint MsrDdcd = 0x08;
    public const uint MsrCts = 0x10;
    public const uint MsrDsr = 0x20;
    public const uint MsrRi = 0x40;
    public const uint MsrDcd = 0x80;

    // ---- GET_DTRRTS 状态位 ----
    // Windows DDI 文档语义是「置位表示 DTR/RTS 已置起」;FreeRDP Linux 侧写的是取反。
    // 服务端是 Windows,按文档语义回。
    public const uint DtrState = 0x01;
    public const uint RtsState = 0x02;

    // ---- PURGE 位 ----
    public const uint PurgeTxAbort = 0x0001;
    public const uint PurgeRxAbort = 0x0002;
    public const uint PurgeTxClear = 0x0004;
    public const uint PurgeRxClear = 0x0008;
    public const uint PurgeMaskAll = PurgeTxAbort | PurgeRxAbort | PurgeTxClear | PurgeRxClear;

    // ---- HANDFLOW:ControlHandShake / FlowReplace 位 ----
    public const uint DtrMask = 0x00000003;
    public const uint DtrControl = 0x00000001;
    public const uint DtrHandshake = 0x00000002;
    public const uint CtsHandshake = 0x00000008;
    public const uint DsrHandshake = 0x00000010;
    public const uint DcdHandshake = 0x00000020;
    public const uint OutHandshakeMask = 0x00000038;
    public const uint DsrSensitivity = 0x00000040;
    public const uint ErrorAbort = 0x80000000;

    public const uint AutoTransmit = 0x00000001;
    public const uint AutoReceive = 0x00000002;
    public const uint ErrorChar = 0x00000004;
    public const uint NullStripping = 0x00000008;
    public const uint BreakChar = 0x00000010;
    public const uint RtsMask = 0x000000C0;
    public const uint RtsControl = 0x00000040;
    public const uint RtsHandshake = 0x00000080;
    public const uint TransmitToggle = 0x000000C0;
    public const uint XoffContinue = 0x80000000;

    // ---- SERIAL_STATUS.Errors / HoldReasons ----
    public const uint ErrorBreak = 0x00000001;
    public const uint ErrorFraming = 0x00000002;
    public const uint ErrorOverrun = 0x00000004;
    public const uint ErrorQueueOverrun = 0x00000008;
    public const uint ErrorParity = 0x00000010;

    public const uint HoldTxWaitingForCts = 0x00000001;
    public const uint HoldTxWaitingForDsr = 0x00000002;
    public const uint HoldTxWaitingForDcd = 0x00000004;
    public const uint HoldTxWaitingForXon = 0x00000008;
    public const uint HoldTxXoffSent = 0x00000010;
    public const uint HoldTxOnBreak = 0x00000020;
    public const uint HoldRxWaitingForDsr = 0x00000040;

    // ---- 波特率位(COMMPROP) ----
    public const uint Baud075 = 0x00000001;
    public const uint Baud110 = 0x00000002;
    public const uint Baud134_5 = 0x00000004;
    public const uint Baud150 = 0x00000008;
    public const uint Baud300 = 0x00000010;
    public const uint Baud600 = 0x00000020;
    public const uint Baud1200 = 0x00000040;
    public const uint Baud1800 = 0x00000080;
    public const uint Baud2400 = 0x00000100;
    public const uint Baud4800 = 0x00000200;
    public const uint Baud7200 = 0x00000400;
    public const uint Baud9600 = 0x00000800;
    public const uint Baud14400 = 0x00001000;
    public const uint Baud19200 = 0x00002000;
    public const uint Baud38400 = 0x00004000;
    public const uint Baud56K = 0x00008000;
    public const uint Baud128K = 0x00010000;
    public const uint Baud115200 = 0x00020000;
    public const uint Baud57600 = 0x00040000;
    public const uint BaudUser = 0x10000000;

    /// <summary>FreeRDP BAUD_TABLE 中 Linux 可定义的档位,值 0x10066BFB。</summary>
    public const uint SettableBaud = Baud075 | Baud110 | Baud150 | Baud300 | Baud600 | Baud1200 |
        Baud1800 | Baud2400 | Baud4800 | Baud9600 | Baud19200 | Baud38400 | Baud115200 | Baud57600 |
        BaudUser;

    // ---- 数据位/停止位/校验位位图(COMMPROP) ----
    public const ushort DataBits5 = 0x0001;
    public const ushort DataBits6 = 0x0002;
    public const ushort DataBits7 = 0x0004;
    public const ushort DataBits8 = 0x0008;
    public const ushort SettableData = DataBits5 | DataBits6 | DataBits7 | DataBits8;

    public const ushort StopBits10 = 0x0001;
    public const ushort StopBits15 = 0x0002;
    public const ushort StopBits20 = 0x0004;

    public const ushort ParityNone = 0x0100;
    public const ushort ParityOdd = 0x0200;
    public const ushort ParityEven = 0x0400;
    public const ushort ParityMark = 0x0800;
    public const ushort ParitySpace = 0x1000;

    /// <summary>STOPBITS_10|STOPBITS_20|PARITY_NONE|ODD|EVEN|MARK|SPACE = 0x1F05。</summary>
    public const ushort SettableStopParity = StopBits10 | StopBits20 | ParityNone | ParityOdd |
        ParityEven | ParityMark | ParitySpace;

    // ---- COMMPROP 的其它字段 ----
    public const uint SpSerialComm = 0x00000001;
    public const uint PcfDtrDsr = 0x01;
    public const uint PcfRtsCts = 0x02;
    public const uint PcfRlsd = 0x04;
    public const uint PcfParityCheck = 0x08;
    public const uint PcfXonXoff = 0x10;
    public const uint PcfSetXchar = 0x20;
    public const uint PcfTotalTimeouts = 0x40;
    public const uint PcfIntTimeouts = 0x80;

    /// <summary>DTR/DSR + RTS/CTS + 校验 + XON/XOFF + SETXCHAR + 总/间隔超时 = 0xFB。</summary>
    public const uint ProvCapabilities = PcfDtrDsr | PcfRtsCts | PcfParityCheck | PcfSetXchar |
        PcfTotalTimeouts | PcfIntTimeouts | PcfXonXoff;

    public const uint SpParity = 0x01;
    public const uint SpBaud = 0x02;
    public const uint SpDataBits = 0x04;
    public const uint SpStopBits = 0x08;
    public const uint SpHandshaking = 0x10;
    public const uint SpParityCheck = 0x20;
    public const uint SpRlsd = 0x40;

    /// <summary>奇偶/波特率/数据位/停止位/握手/校验检查 = 0x3F。</summary>
    public const uint SettableParams = SpParity | SpBaud | SpDataBits | SpStopBits |
        SpHandshaking | SpParityCheck;

    public const uint DefaultQueueSize = 4096;
    public const uint MaxBaud = BaudUser;
    public const uint DefaultXonLimit = 128;
    public const uint DefaultXoffLimit = 128;
    public const byte DefaultXonChar = 0x11;
    public const byte DefaultXoffChar = 0x13;

    /// <summary>
    /// 设备宣告时随设备类型 DtypSerial 一起发出去的 Data:端口名 ASCII 逐字节,
    /// 非可打印字节换成 '_',以 NUL 结尾(照 FreeRDP serial_main.c)。
    /// </summary>
    public static byte[] BuildDeviceData(string portName)
    {
        var raw = new byte[portName.Length + 1];
        for (var i = 0; i < portName.Length; i++)
        {
            var c = portName[i];
            raw[i] = c < 0x20 || c > 0x7E ? (byte)'_' : (byte)c;
        }
        return raw;   // 末字节已是 0
    }

    public static byte[] BuildUInt32(uint value) => new RdpWriter().UInt32(value).ToArray();

    public static byte[] BuildBaudRate(uint baudRate) => BuildUInt32(baudRate);

    /// <summary>SERIAL_LINE_CONTROL:StopBits(0=1/1=1.5/2=2)+Parity(0=N/1=O/2=E/3=M/4=S)+WordLength。</summary>
    public static byte[] BuildLineControl(byte stopBits, byte parity, byte wordLength) =>
        new RdpWriter().Byte(stopBits).Byte(parity).Byte(wordLength).ToArray();

    /// <summary>SERIAL_CHARS:Eof, Error, Break, Event, Xon, Xoff 各 1 字节。</summary>
    public static byte[] BuildChars(byte eof, byte error, byte brk, byte eventChar, byte xon, byte xoff) =>
        new RdpWriter().Byte(eof).Byte(error).Byte(brk).Byte(eventChar).Byte(xon).Byte(xoff).ToArray();

    /// <summary>SERIAL_HANDFLOW:ControlHandShake/FlowReplace/XonLimit/XoffLimit 各 4 字节。</summary>
    public static byte[] BuildHandflow(uint controlHandShake, uint flowReplace, uint xonLimit, uint xoffLimit) =>
        new RdpWriter().UInt32(controlHandShake).UInt32(flowReplace)
            .UInt32(xonLimit).UInt32(xoffLimit).ToArray();

    /// <summary>SERIAL_TIMEOUTS:读间隔/读总乘/读总常/写总乘/写总常 各 4 字节。</summary>
    public static byte[] BuildTimeouts(uint readInterval, uint readTotalMultiplier, uint readTotalConstant,
        uint writeTotalMultiplier, uint writeTotalConstant) =>
        new RdpWriter().UInt32(readInterval).UInt32(readTotalMultiplier).UInt32(readTotalConstant)
            .UInt32(writeTotalMultiplier).UInt32(writeTotalConstant).ToArray();

    /// <summary>SERIAL_QUEUE_SIZE:InSize/OutSize 各 4 字节。</summary>
    public static byte[] BuildQueueSize(uint inSize, uint outSize) =>
        new RdpWriter().UInt32(inSize).UInt32(outSize).ToArray();

    /// <summary>
    /// SERIAL_STATUS:Errors/HoldReasons/AmountInInQueue/AmountInOutQueue 各 4 字节,
    /// EofReceived/WaitForImmediate 各 1 字节,末尾 2 字节对齐填充,共 20 字节。
    /// </summary>
    public static byte[] BuildCommStatus(uint errors, uint holdReasons, uint amountInInQueue,
        uint amountInOutQueue, bool eofReceived, bool waitForImmediate) =>
        new RdpWriter()
            .UInt32(errors).UInt32(holdReasons)
            .UInt32(amountInInQueue).UInt32(amountInOutQueue)
            .Byte(eofReceived ? 1 : 0).Byte(waitForImmediate ? 1 : 0)
            .Raw(new byte[2])
            .ToArray();

    /// <summary>COMMPROP 64 字节,取值照 FreeRDP get_properties(见各字段注释)。</summary>
    public static byte[] BuildProperties() =>
        new RdpWriter()
            .UInt16(PropertiesLength)       // 0  wPacketLength
            .UInt16(2)                      // 2  wPacketVersion
            .UInt32(SpSerialComm)           // 4  dwServiceMask
            .UInt32(0)                      // 8  dwReserved1
            .UInt32(DefaultQueueSize)       // 12 dwMaxTxQueue
            .UInt32(DefaultQueueSize)       // 16 dwMaxRxQueue
            .UInt32(MaxBaud)                // 20 dwMaxBaud
            .UInt32(0)                      // 24 dwProvSubType: PST_UNSPECIFIED
            .UInt32(ProvCapabilities)       // 28 dwProvCapabilities
            .UInt32(SettableParams)         // 32 dwSettableParams
            .UInt32(SettableBaud)           // 36 dwSettableBaud
            .UInt16(SettableData)           // 40 wSettableData
            .UInt16(SettableStopParity)     // 42 wSettableStopParity
            .UInt32(DefaultQueueSize)       // 44 dwCurrentTxQueue
            .UInt32(DefaultQueueSize)       // 48 dwCurrentRxQueue
            .UInt32(0)                      // 52 dwProvSpec1
            .UInt32(0)                      // 56 dwProvSpec2
            .UInt16(0)                      // 60 wcProvChar[0]
            .UInt16(0)                      // 62 4 字节对齐填充
            .ToArray();

    /// <summary>MSR 位图:当前置位的调制解调器信号同时带上对应的 delta 位(照 FreeRDP)。</summary>
    public static byte[] BuildModemStatus(bool cts, bool dsr, bool dcd)
    {
        uint msr = 0;
        if (cts) msr |= MsrCts | MsrDcts;
        if (dsr) msr |= MsrDsr | MsrDdsr;
        if (dcd) msr |= MsrDcd | MsrDdcd;
        return BuildUInt32(msr);
    }

    public static uint ReadUInt32(ReadOnlySpan<byte> data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
}
