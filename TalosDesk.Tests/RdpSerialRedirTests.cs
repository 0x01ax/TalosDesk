using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO.Ports;
using System.Text;
using System.Threading;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 串口重定向(MS-RDPESP):协议结构字节与 <see cref="RdpRdpdrSerial"/> 的 IRP 落地。
/// 底层串口用 FakePort 注入,不碰真实 COM 口;完成包按字节解析,断言看的是服务端会看到的东西。
/// </summary>
public class RdpSerialRedirTests
{
    // ---- 协议字节 (RdpSerialProtocol) ----

    [Fact]
    public void PropertiesLayoutMatchesWinpr()
    {
        var p = RdpSerialProtocol.BuildProperties();

        Assert.Equal(64, p.Length);
        uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(o));
        ushort U16(int o) => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(o));

        Assert.Equal((ushort)64, U16(0));          // wPacketLength
        Assert.Equal((ushort)2, U16(2));           // wPacketVersion
        Assert.Equal(1u, U32(4));                  // dwServiceMask = SERIAL
        Assert.Equal(0u, U32(8));                  // dwReserved1
        Assert.Equal(4096u, U32(12));              // dwMaxTxQueue
        Assert.Equal(4096u, U32(16));              // dwMaxRxQueue
        Assert.Equal(0x10000000u, U32(20));        // dwMaxBaud = BAUD_USER
        Assert.Equal(0u, U32(24));                 // dwProvSubType = PST_UNSPECIFIED
        Assert.Equal(0xFBu, U32(28));              // dwProvCapabilities
        Assert.Equal(0x3Fu, U32(32));              // dwSettableParams
        Assert.Equal(0x10066BFBu, U32(36));        // dwSettableBaud
        Assert.Equal((ushort)0x000F, U16(40));     // wSettableData = 5..8 位
        Assert.Equal((ushort)0x1F05, U16(42));     // wSettableStopParity
        Assert.Equal(4096u, U32(44));              // dwCurrentTxQueue
        Assert.Equal(4096u, U32(48));              // dwCurrentRxQueue
        Assert.Equal(0u, U32(52));                 // dwProvSpec1
        Assert.Equal(0u, U32(56));                 // dwProvSpec2
        Assert.Equal(0u, U32(60));                 // wcProvChar[0] + 填充
    }

    [Fact]
    public void SettableBaudMatchesWinprBaudTable()
    {
        // BAUD_TABLE 里 Linux 能定义的档位:75/110/150/300/600/1200/1800/2400/4800/9600/19200/38400/57600/115200/USER。
        Assert.Equal(0x10066BFBu, RdpSerialProtocol.SettableBaud);
        Assert.Equal((ushort)0x000F, RdpSerialProtocol.SettableData);
        Assert.Equal((ushort)0x1F05, RdpSerialProtocol.SettableStopParity);
    }

    [Fact]
    public void CommStatusIs20BytesWithTrailingPadding()
    {
        var s = RdpSerialProtocol.BuildCommStatus(1, 2, 3, 4, true, false);

        Assert.Equal(20, s.Length);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(s));
        Assert.Equal(2u, BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(4)));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(8)));
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(s.AsSpan(12)));
        Assert.Equal(1, s[16]);
        Assert.Equal(0, s[17]);
        Assert.Equal(0, s[18]);
        Assert.Equal(0, s[19]);
    }

    [Fact]
    public void DeviceDataNullTerminatesAndSanitizes()
    {
        Assert.Equal(new byte[] { (byte)'C', (byte)'O', (byte)'M', (byte)'3', 0 },
            RdpSerialProtocol.BuildDeviceData("COM3"));
        Assert.Equal(new byte[] { (byte)'A', (byte)'_', (byte)'B', 0 },
            RdpSerialProtocol.BuildDeviceData("A\u0001B"));
    }

    [Fact]
    public void ModemStatusSetsDeltaBits()
    {
        // CTS(0x10)+DCTS(0x01) + DCD(0x80)+DDCD(0x08) = 0x99。
        var msr = RdpSerialProtocol.BuildModemStatus(cts: true, dsr: false, dcd: true);
        Assert.Equal(0x99u, BinaryPrimitives.ReadUInt32LittleEndian(msr));
    }

    [Fact]
    public void DeviceControlResponsePrefixesLength()
    {
        var r = RdpRdpdr.BuildDeviceControlResponse(new byte[] { 1, 2, 3 });
        Assert.Equal(new byte[] { 3, 0, 0, 0, 1, 2, 3 }, r);

        var empty = RdpRdpdr.BuildDeviceControlResponse(ReadOnlySpan<byte>.Empty);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, empty);
    }

    [Fact]
    public void DeviceControlRequestReadsInput()
    {
        var extra = DeviceControlExtra(8, RdpSerialProtocol.IoctlSetBaudRate, new byte[] { 0x78, 0x56, 0x34, 0x12 });

        Assert.True(RdpRdpdr.TryReadDeviceControl(extra, out var req));
        Assert.Equal(8u, req.OutputBufferLength);
        Assert.Equal(4u, req.InputBufferLength);
        Assert.Equal(RdpSerialProtocol.IoctlSetBaudRate, req.IoControlCode);
        Assert.Equal(new byte[] { 0x78, 0x56, 0x34, 0x12 }, req.Input);

        // 头部不足 32 字节要拒
        Assert.False(RdpRdpdr.TryReadDeviceControl(extra[..30], out _));

        // 声明的输入长度超过实际带的字节也要拒
        var bad = (byte[])extra.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(4), 16);
        Assert.False(RdpRdpdr.TryReadDeviceControl(bad, out _));
    }

    [Fact]
    public void CapabilityResponseOnlySetsAsyncIoWhenRequested()
    {
        var server = new RdpRdpdr.General(1, 0x000C, 0xFFFF, 0, 7, 1, 2);

        var off = RdpRdpdr.BuildCapabilityResponse(server);
        var on = RdpRdpdr.BuildCapabilityResponse(server, asyncIo: true);

        // extraFlags1 在通用正文偏移 24,加头 4+4+8 = 16,落在 pdu[40..44]。
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, off[40..44]);
        Assert.Equal(new byte[] { 1, 0, 0, 0 }, on[40..44]);
        Assert.Equal(off.Length, on.Length);
        for (var i = 0; i < off.Length; i++)
            if (i is < 40 or >= 44)
                Assert.Equal(off[i], on[i]);
    }

    // ---- CREATE / CLOSE ----

    [Fact]
    public void CreateOpensPortAndRepliesFileId()
    {
        using var h = new Harness();

        var c = h.Open();

        // 输出 = FileId(4)=1 + Information(1)=FILE_OPENED。
        Assert.Equal(new byte[] { 1, 0, 0, 0, 1 }, c.Output);
        Assert.True(h.Port.IsOpen);
        Assert.Equal(Handshake.None, h.Port.Handshake);
        Assert.True(h.Port.DtrEnable);
        Assert.True(h.Port.RtsEnable);
    }

    [Fact]
    public void CreateRejectsEmptyPathAndDuplicate()
    {
        using var h = new Harness();

        var empty = h.SendAndWait(RdpRdpdr.MjCreate, new byte[32]);
        Assert.Equal(RdpRdpdr.StatusInvalidParameter, empty.Status);
        Assert.False(h.Port.IsOpen);

        Assert.Equal(RdpRdpdr.StatusSuccess, h.Open().Status);

        var again = h.SendAndWait(RdpRdpdr.MjCreate, CreateExtra("COM3"));
        Assert.Equal(RdpRdpdr.StatusInvalidDeviceRequest, again.Status);
    }

    [Fact]
    public void CloseBeforeOpenRepliesInvalidDeviceRequest()
    {
        using var h = new Harness();

        var c = h.SendAndWait(RdpRdpdr.MjClose, new byte[32]);

        Assert.Equal(RdpRdpdr.StatusInvalidDeviceRequest, c.Status);
        Assert.Equal(new byte[5], c.Output);
    }

    [Fact]
    public void CloseCancelsPendingReadAndRepliesFiveZeros()
    {
        using var h = new Harness();
        h.Open();

        var readId = h.Send(RdpRdpdr.MjRead, ReadExtra(8));
        Thread.Sleep(30);

        var closeId = h.Send(RdpRdpdr.MjClose, new byte[32]);

        // 照 FreeRDP:先中止挂起的 READ(它回 STATUS_CANCELLED),再回 CLOSE。
        var read = h.WaitCompletion(readId);
        Assert.Equal(RdpRdpdr.StatusCancelled, read.Status);
        Assert.Equal(new byte[4], read.Output);

        var close = h.WaitCompletion(closeId);
        Assert.Equal(RdpRdpdr.StatusSuccess, close.Status);
        Assert.Equal(new byte[5], close.Output);
        Assert.False(h.Port.IsOpen);
    }

    // ---- READ / WRITE ----

    [Fact]
    public void ReadNeedsFullExtraHeader()
    {
        using var h = new Harness();
        h.Open();

        // READ 的 ExtraInfo 定长 32 字节,只带 Length+Offset 的 12 字节不算数。
        var extra = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(extra, 4);
        var c = h.SendAndWait(RdpRdpdr.MjRead, extra);

        Assert.Equal(RdpRdpdr.StatusInvalidParameter, c.Status);
    }

    [Fact]
    public void ReadReturnsAvailableData()
    {
        using var h = new Harness();
        h.Open();
        h.Port.Feed(0x41, 0x42, 0x43);

        var c = h.SendAndWait(RdpRdpdr.MjRead, ReadExtra(16));

        Assert.Equal(RdpRdpdr.StatusSuccess, c.Status);
        // 有多少读多少(3 < 16),应答 = Length(4)+数据。
        Assert.Equal(new byte[] { 3, 0, 0, 0, 0x41, 0x42, 0x43 }, c.Output);
    }

    [Fact]
    public void ReadImmediateTimeoutWhenNoData()
    {
        using var h = new Harness();
        h.Open();

        // 间隔 MAX、乘 0、常 0:不阻塞,没数据立即回 TIMEOUT。
        var set = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetTimeouts,
            RdpSerialProtocol.BuildTimeouts(uint.MaxValue, 0, 0, 0, 0)));
        Assert.Equal(RdpRdpdr.StatusSuccess, set.Status);

        var c = h.SendAndWait(RdpRdpdr.MjRead, ReadExtra(4));

        Assert.Equal(RdpRdpdr.StatusTimeout, c.Status);
        Assert.Equal(new byte[4], c.Output);
    }

    [Fact]
    public void ReadTimesOutAfterConstantTimeout()
    {
        using var h = new Harness();
        h.Open();

        var set = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetTimeouts,
            RdpSerialProtocol.BuildTimeouts(0, 0, 40, 0, 0)));
        Assert.Equal(RdpRdpdr.StatusSuccess, set.Status);

        var c = h.SendAndWait(RdpRdpdr.MjRead, ReadExtra(4));

        Assert.Equal(RdpRdpdr.StatusTimeout, c.Status);
    }

    [Fact]
    public void PurgeRxAbortCancelsPendingRead()
    {
        using var h = new Harness();
        h.Open();

        var readId = h.Send(RdpRdpdr.MjRead, ReadExtra(8));
        Thread.Sleep(30);
        var purgeId = h.Send(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlPurge, RdpSerialProtocol.BuildUInt32(RdpSerialProtocol.PurgeRxAbort)));

        var read = h.WaitCompletion(readId);
        Assert.Equal(RdpRdpdr.StatusCancelled, read.Status);

        var purge = h.WaitCompletion(purgeId);
        Assert.Equal(RdpRdpdr.StatusSuccess, purge.Status);
        Assert.Equal(new byte[4], purge.Output);
    }

    [Fact]
    public void WritePassesBytesAndRepliesCount()
    {
        using var h = new Harness();
        h.Open();

        var c = h.SendAndWait(RdpRdpdr.MjWrite, WriteExtra(new byte[] { 0x41, 0x42 }));

        Assert.Equal(RdpRdpdr.StatusSuccess, c.Status);
        Assert.Equal(new byte[] { 2, 0, 0, 0, 0 }, c.Output);
        Assert.Equal(new byte[] { 0x41, 0x42 }, h.Port.Written);
    }

    // ---- DEVICE_CONTROL ----

    [Fact]
    public void SetAndGetBaudRate()
    {
        using var h = new Harness();
        h.Open();

        var set = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetBaudRate, RdpSerialProtocol.BuildUInt32(115200)));
        Assert.Equal(RdpRdpdr.StatusSuccess, set.Status);
        Assert.Equal(115200, h.Port.BaudRate);

        var get = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(4, RdpSerialProtocol.IoctlGetBaudRate));
        Assert.Equal(RdpRdpdr.StatusSuccess, get.Status);
        Assert.Equal(115200u, BinaryPrimitives.ReadUInt32LittleEndian(DcPayload(get.Output)));

        var small = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(2, RdpSerialProtocol.IoctlGetBaudRate));
        Assert.Equal(RdpRdpdr.StatusBufferTooSmall, small.Status);
    }

    [Fact]
    public void GetPropertiesReturns64Bytes()
    {
        using var h = new Harness();
        h.Open();

        var get = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(64, RdpSerialProtocol.IoctlGetProperties));
        Assert.Equal(RdpRdpdr.StatusSuccess, get.Status);
        Assert.Equal(RdpSerialProtocol.BuildProperties(), DcPayload(get.Output));

        var small = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(32, RdpSerialProtocol.IoctlGetProperties));
        Assert.Equal(RdpRdpdr.StatusBufferTooSmall, small.Status);
    }

    [Fact]
    public void SetLineControlAndGetLineControl()
    {
        using var h = new Harness();
        h.Open();

        // 8 位 + 1 停止位 + 偶校验
        var set = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetLineControl, RdpSerialProtocol.BuildLineControl(0, 2, 8)));
        Assert.Equal(RdpRdpdr.StatusSuccess, set.Status);
        Assert.Equal(8, h.Port.DataBits);
        Assert.Equal(Parity.Even, h.Port.Parity);
        Assert.Equal(StopBits.One, h.Port.StopBits);

        var get = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(3, RdpSerialProtocol.IoctlGetLineControl));
        Assert.Equal(new byte[] { 0, 2, 8 }, DcPayload(get.Output));

        // 5 位 + 2 停止位非法
        var bad1 = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetLineControl, RdpSerialProtocol.BuildLineControl(2, 0, 5)));
        Assert.Equal(RdpRdpdr.StatusInvalidParameter, bad1.Status);

        // 8 位 + 1.5 停止位非法
        var bad2 = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetLineControl, RdpSerialProtocol.BuildLineControl(1, 0, 8)));
        Assert.Equal(RdpRdpdr.StatusInvalidParameter, bad2.Status);
    }

    [Fact]
    public void SetHandflowRejectsUnsupportedAndMapsRtsCts()
    {
        using var h = new Harness();
        h.Open();

        var unsupported = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetHandflow,
            RdpSerialProtocol.BuildHandflow(RdpSerialProtocol.DsrSensitivity, 0, 128, 128)));
        Assert.Equal(RdpRdpdr.StatusNotSupported, unsupported.Status);

        var rtsCts = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetHandflow,
            RdpSerialProtocol.BuildHandflow(RdpSerialProtocol.CtsHandshake, 0, 128, 128)));
        Assert.Equal(RdpRdpdr.StatusSuccess, rtsCts.Status);
        Assert.Equal(Handshake.RequestToSend, h.Port.Handshake);

        var xon = RdpSerialProtocol.BuildHandflow(0,
            RdpSerialProtocol.AutoTransmit | RdpSerialProtocol.AutoReceive, 128, 128);
        var xonSet = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetHandflow, xon));
        Assert.Equal(RdpRdpdr.StatusSuccess, xonSet.Status);
        Assert.Equal(Handshake.XOnXOff, h.Port.Handshake);

        var get = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(16,
            RdpSerialProtocol.IoctlGetHandflow));
        Assert.Equal(xon, DcPayload(get.Output));
    }

    [Fact]
    public void WaitOnMaskCompletesOnRxChar()
    {
        using var h = new Harness();
        h.Open();

        var set = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetWaitMask, RdpSerialProtocol.BuildUInt32(RdpSerialProtocol.EvRxChar)));
        Assert.Equal(RdpRdpdr.StatusSuccess, set.Status);

        var waitId = h.Send(RdpRdpdr.MjDeviceControl,
            DeviceControlExtra(4, RdpSerialProtocol.IoctlWaitOnMask));
        Thread.Sleep(30);
        h.Port.Feed(0x41);

        var c = h.WaitCompletion(waitId);
        Assert.Equal(RdpRdpdr.StatusSuccess, c.Status);
        Assert.Equal(RdpSerialProtocol.EvRxChar, BinaryPrimitives.ReadUInt32LittleEndian(DcPayload(c.Output)));
    }

    [Fact]
    public void CtsChangeCompletesWaitOnMask()
    {
        using var h = new Harness();
        h.Open();

        var set = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetWaitMask, RdpSerialProtocol.BuildUInt32(RdpSerialProtocol.EvCts)));
        Assert.Equal(RdpRdpdr.StatusSuccess, set.Status);

        var waitId = h.Send(RdpRdpdr.MjDeviceControl,
            DeviceControlExtra(4, RdpSerialProtocol.IoctlWaitOnMask));
        Thread.Sleep(30);
        h.Port.CtsHolding = true;

        var c = h.WaitCompletion(waitId);
        Assert.Equal(RdpRdpdr.StatusSuccess, c.Status);
        Assert.Equal(RdpSerialProtocol.EvCts, BinaryPrimitives.ReadUInt32LittleEndian(DcPayload(c.Output)));
    }

    [Fact]
    public void SetWaitMaskStopsPendingWaitWithZeroMask()
    {
        using var h = new Harness();
        h.Open();

        var waitId = h.Send(RdpRdpdr.MjDeviceControl,
            DeviceControlExtra(4, RdpSerialProtocol.IoctlWaitOnMask));
        Thread.Sleep(30);

        var stop = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetWaitMask, RdpSerialProtocol.BuildUInt32(RdpSerialProtocol.EvCts)));
        Assert.Equal(RdpRdpdr.StatusSuccess, stop.Status);

        // 被停止的等待按成功回掩码 0。
        var wait = h.WaitCompletion(waitId);
        Assert.Equal(RdpRdpdr.StatusSuccess, wait.Status);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, DcPayload(wait.Output));
    }

    [Fact]
    public void SecondPendingWaitRejected()
    {
        using var h = new Harness();
        h.Open();

        var firstId = h.Send(RdpRdpdr.MjDeviceControl,
            DeviceControlExtra(4, RdpSerialProtocol.IoctlWaitOnMask));

        var second = h.SendAndWait(RdpRdpdr.MjDeviceControl,
            DeviceControlExtra(4, RdpSerialProtocol.IoctlWaitOnMask));
        Assert.Equal(RdpRdpdr.StatusInvalidParameter, second.Status);

        // 停掉第一条,别让后台任务挂到 Dispose。
        h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0,
            RdpSerialProtocol.IoctlSetWaitMask, RdpSerialProtocol.BuildUInt32(0)));
        Assert.Equal(RdpRdpdr.StatusSuccess, h.WaitCompletion(firstId).Status);
    }

    [Fact]
    public void DtrRtsAndModemStatusIoctls()
    {
        using var h = new Harness();
        h.Open();

        var both = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(4, RdpSerialProtocol.IoctlGetDtrRts));
        Assert.Equal(0x3u, BinaryPrimitives.ReadUInt32LittleEndian(DcPayload(both.Output)));

        var clrRts = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0, RdpSerialProtocol.IoctlClrRts));
        Assert.Equal(RdpRdpdr.StatusSuccess, clrRts.Status);
        Assert.False(h.Port.RtsEnable);

        var dtrOnly = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(4, RdpSerialProtocol.IoctlGetDtrRts));
        Assert.Equal(0x1u, BinaryPrimitives.ReadUInt32LittleEndian(DcPayload(dtrOnly.Output)));

        var breakOn = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(0, RdpSerialProtocol.IoctlSetBreakOn));
        Assert.Equal(RdpRdpdr.StatusSuccess, breakOn.Status);
        Assert.True(h.Port.BreakState);

        h.Port.CtsHolding = true;
        var modem = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(4, RdpSerialProtocol.IoctlGetModemStatus));
        Assert.Equal(0x11u, BinaryPrimitives.ReadUInt32LittleEndian(DcPayload(modem.Output)));
    }

    [Fact]
    public void GetCommStatusAcceptsBothCodes()
    {
        using var h = new Harness();
        h.Open();
        h.Port.Feed(1, 2, 3);
        h.Port.BytesToWrite = 0;

        foreach (var ioctl in new[] { RdpSerialProtocol.IoctlGetCommStatus, RdpSerialProtocol.IoctlGetCommStatusDoc })
        {
            var c = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(20, ioctl));
            Assert.Equal(RdpRdpdr.StatusSuccess, c.Status);
            var payload = DcPayload(c.Output);
            Assert.Equal(20, payload.Length);
            Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(8)));   // AmountInInQueue
            Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(12)));  // AmountInOutQueue
        }

        var small = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(8, RdpSerialProtocol.IoctlGetCommStatus));
        Assert.Equal(RdpRdpdr.StatusBufferTooSmall, small.Status);
    }

    [Fact]
    public void UnknownIoctlReturnsNotImplemented()
    {
        using var h = new Harness();
        h.Open();

        var c = h.SendAndWait(RdpRdpdr.MjDeviceControl, DeviceControlExtra(4, 0x001B0000));

        Assert.Equal(RdpRdpdr.StatusNotImplemented, c.Status);
    }

    [Fact]
    public void IrpForOtherDeviceIsIgnored()
    {
        using var h = new Harness();

        var handled = h.Backend.TryHandle(new RdpRdpdr.IoRequest(2, 1, 1,
            RdpRdpdr.MjCreate, 0, CreateExtra("COM3")));

        Assert.False(handled);
        Assert.False(h.Port.IsOpen);
        Assert.Empty(h.Sent);
    }

    [Fact]
    public void DisposeClosesPort()
    {
        var h = new Harness();
        h.Open();
        h.Backend.Dispose();

        Assert.False(h.Port.IsOpen);
        Assert.True(h.Port.ClosedCalled);
    }

    // ---- 测试夹具 ----

    private sealed class Harness : IDisposable
    {
        private uint _next = 100;

        public FakePort Port { get; } = new();
        public ConcurrentQueue<byte[]> Sent { get; } = new();
        public RdpRdpdrSerial Backend { get; }

        public Harness()
        {
            Backend = new RdpRdpdrSerial(1, "COM3", pdu => Sent.Enqueue(pdu), null, _ => Port);
        }

        public Completion Open()
        {
            var c = SendAndWait(RdpRdpdr.MjCreate, CreateExtra("COM3"));
            Assert.Equal(RdpRdpdr.StatusSuccess, c.Status);
            return c;
        }

        public uint Send(uint major, byte[] extra)
        {
            var id = _next++;
            Assert.True(Backend.TryHandle(new RdpRdpdr.IoRequest(1, 1, id, major, 0, extra)));
            return id;
        }

        public Completion SendAndWait(uint major, byte[] extra) => WaitCompletion(Send(major, extra));

        public Completion WaitCompletion(uint completionId)
        {
            var deadline = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < deadline)
            {
                while (Sent.TryDequeue(out var pdu))
                {
                    var c = ParseCompletion(pdu);
                    if (c.CompletionId == completionId)
                        return c;
                    lock (_pending)
                        _pending.Add(c);
                }

                lock (_pending)
                {
                    for (var i = 0; i < _pending.Count; i++)
                    {
                        if (_pending[i].CompletionId != completionId)
                            continue;
                        var hit = _pending[i];
                        _pending.RemoveAt(i);
                        return hit;
                    }
                }

                Thread.Sleep(2);
            }

            throw new Xunit.Sdk.XunitException($"等不到完成 id {completionId}");
        }

        private readonly List<Completion> _pending = new();

        public void Dispose() => Backend.Dispose();
    }

    private readonly record struct Completion(uint DeviceId, uint CompletionId, uint Status,
        uint Information, byte[] Output);

    private static Completion ParseCompletion(byte[] pdu)
    {
        Assert.True(pdu.Length >= 20, $"完成包太短:{pdu.Length}");
        Assert.Equal(RdpRdpdr.TypeCore, (ushort)(pdu[0] | (pdu[1] << 8)));
        Assert.Equal(RdpRdpdr.PktIoCompletion, (ushort)(pdu[2] | (pdu[3] << 8)));

        var span = pdu.AsSpan();
        return new Completion(
            BinaryPrimitives.ReadUInt32LittleEndian(span[4..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[12..]),
            BinaryPrimitives.ReadUInt32LittleEndian(span[16..]),
            pdu[20..]);
    }

    private static byte[] DcPayload(byte[] completionOutput)
    {
        Assert.True(completionOutput.Length >= 4, "DEVICE_CONTROL 应答缺长度前缀");
        var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(completionOutput);
        Assert.Equal(len, completionOutput.Length - 4);
        return completionOutput[4..];
    }

    private static byte[] CreateExtra(string path)
    {
        var pathBytes = Encoding.Unicode.GetBytes(path);
        var extra = new byte[32 + pathBytes.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(20), 1);            // FILE_OPEN
        BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(28), (uint)pathBytes.Length);
        Buffer.BlockCopy(pathBytes, 0, extra, 32, pathBytes.Length);
        return extra;
    }

    private static byte[] ReadExtra(uint length)
    {
        var extra = new byte[32];
        BinaryPrimitives.WriteUInt32LittleEndian(extra, length);
        return extra;
    }

    private static byte[] WriteExtra(byte[] data)
    {
        var extra = new byte[32 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(extra, (uint)data.Length);
        Buffer.BlockCopy(data, 0, extra, 32, data.Length);
        return extra;
    }

    private static byte[] DeviceControlExtra(uint outputBufferLength, uint ioctl, byte[]? input = null)
    {
        var data = input ?? Array.Empty<byte>();
        var extra = new byte[32 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(extra, outputBufferLength);
        BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(4), (uint)data.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(extra.AsSpan(8), ioctl);
        if (data.Length > 0)
            Buffer.BlockCopy(data, 0, extra, 32, data.Length);
        return extra;
    }

    private sealed class FakePort : IRdpSerialPort
    {
        private readonly List<byte> _in = new();

        public List<byte> Written { get; } = new();
        public bool ClosedCalled { get; private set; }
        public bool IsOpen { get; private set; }
        public int BaudRate { get; set; } = 9600;
        public int DataBits { get; set; } = 8;
        public Parity Parity { get; set; } = Parity.None;
        public StopBits StopBits { get; set; } = StopBits.One;
        public Handshake Handshake { get; set; } = Handshake.None;
        public bool DtrEnable { get; set; }
        public bool RtsEnable { get; set; }
        public bool BreakState { get; set; }
        public bool CtsHolding { get; set; }
        public bool DsrHolding { get; set; }
        public bool CDHolding { get; set; }
        public int BytesToWrite { get; set; }
        public int ReadTimeout { get; set; }
        public int WriteTimeout { get; set; }

        public int BytesToRead
        {
            get
            {
                lock (_in)
                    return _in.Count;
            }
        }

        public void Feed(params byte[] data)
        {
            lock (_in)
                _in.AddRange(data);
        }

        public void Open() => IsOpen = true;

        public void Close()
        {
            ClosedCalled = true;
            IsOpen = false;
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            lock (_in)
            {
                var n = Math.Min(count, _in.Count);
                for (var i = 0; i < n; i++)
                    buffer[offset + i] = _in[i];
                _in.RemoveRange(0, n);
                return n;
            }
        }

        public void Write(byte[] buffer, int offset, int count)
        {
            for (var i = 0; i < count; i++)
                Written.Add(buffer[offset + i]);
        }

        public void DiscardInBuffer()
        {
            lock (_in)
                _in.Clear();
        }

        public void DiscardOutBuffer()
        {
        }

        public void Dispose() => IsOpen = false;
    }
}
