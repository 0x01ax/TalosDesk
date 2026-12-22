using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using TalosDesk.Hosts;
using TalosDesk.Platform;
using TalosDesk.Remote;

namespace TalosDesk.Rdp;

// rdpdr 设备重定向握手、IRP 落地与本地盘枚举(由 RdpClient.cs 拆出)。
public sealed partial class RdpClient : IRemoteSession
{
    /// <summary>
    /// 设备重定向通道 rdpdr 的握手(MS-RDPEFS)。这一版只走通"门票"那几步:
    /// 服务端宣告 → 本端回 id 确认 + 计算机名 → 服务端要能力 → 本端答能力。
    ///
    /// 它同时是**静态通道出站方向的对照实验**:规范上服务端是在收到本端的 id 确认之后
    /// 才发能力请求的。所以"我们发完 id 确认、服务端有没有接着发能力请求"这一条,
    /// 直接回答 cliprdr 卡了很久的那个悬案 —— 本端往静态通道发的字节到底到没到服务端。
    /// 到 cliprdr 那边,对端是 rdpclip(不等本端开口就自报就绪);到 rdpdr 这边,对端是 termdd
    /// (严格按握手顺序走)。两条通道各证一头。
    /// </summary>
    private void HandleRdpdr(byte[] payload)
    {
        if (_rdpdrChannel is not { } rdpdr)
            return;

        if (!RdpRdpdr.TryRead(payload, out var msg))
        {
            _log("RDP rdpdr 报文头部读不出,丢弃: " +
                Convert.ToHexString(payload.AsSpan(0, Math.Min(16, payload.Length))));
            return;
        }

        switch (msg.Id)
        {
            case RdpRdpdr.PktServerAnnounce:
            {
                if (!RdpRdpdr.TryReadAnnounce(msg.Data, out var major, out var minor, out var clientId))
                {
                    _log($"RDP rdpdr 服务端宣告正文不够({msg.Data.Length} 字节)");
                    return;
                }

                _log($"RDP rdpdr 服务端宣告(版本 {major}.{minor},客户端 id 0x{clientId:X8})");
                if (_rdpdrState != RdpdrState.WaitingAnnounce)
                {
                    // 会话重激活后服务端会重来一次。回过一次就不必再回,免得两边握手状态错开。
                    _log("RDP rdpdr 已握过手,这条宣告不再重回应答");
                    break;
                }
                SendChannelData(rdpdr, RdpRdpdr.BuildAnnounceReply(major, minor, clientId));
                SendChannelData(rdpdr, RdpRdpdr.BuildNameRequest(Environment.MachineName));
                _rdpdrState = RdpdrState.Announced;
                _log($"RDP rdpdr 本端已回 id 确认 + 计算机名({Environment.MachineName}),等能力请求");
                break;
            }

            case RdpRdpdr.PktServerCapability:
            {
                // 走到这里,说明上面那条 id 确认服务端确实收到了 —— 出站方向的铁证。
                var caps = RdpRdpdr.ReadCapabilities(msg.Data);
                RdpRdpdr.General server = default;
                foreach (var cap in caps)
                    if (cap.Type == RdpRdpdr.CapGeneral && RdpRdpdr.TryReadGeneral(cap, out var g))
                        server = g;

                _log($"RDP rdpdr 服务端能力请求已到(能力集 {caps.Count} 条," +
                    $"通用版本 {server.Version},协议 {server.Major}.{server.Minor})—— 本端 id 确认已被收下");
                SendChannelData(rdpdr, RdpRdpdr.BuildCapabilityResponse(
                    server, asyncIo: _rdpdrSerialPort is not null));
                _rdpdrState = RdpdrState.Capable;

                // 门票过了才轮到设备清单。默认关:打开即把本地盘只读暴露给远端,只在探针里显式开。
                // 串口重定向也一样,配置了端口名才宣告;串口的 READ/WAIT_ON_MASK 要挂起等,
                // 上面能力应答里的 ENABLE_ASYNCIO 位也跟着串口开关走。
                // 宣告同时建好后端,之后服务端逐台回 Device Reply(出站铁证)并下发 IRP,交后端应答。
                var devices = new List<RdpRdpdr.Device>();
                var roots = new Dictionary<uint, string>();
                if (_rdpdrDriveRedir)
                    devices.AddRange(EnumerateLocalDrives(out roots));

                uint serialId = 0;
                if (_rdpdrSerialPort is { } serialPort)
                {
                    foreach (var d in devices)
                        if (d.Id > serialId)
                            serialId = d.Id;
                    serialId++;
                    devices.Add(new RdpRdpdr.Device(RdpRdpdr.DtypSerial, serialId, serialPort,
                        RdpSerialProtocol.BuildDeviceData(serialPort)));
                }

                if (devices.Count == 0)
                {
                    if (_rdpdrDriveRedir)
                        _log("RDP rdpdr 没找到可宣告的本地磁盘,设备清单跳过");
                }
                else
                {
                    // 先按"设备 id→本地根"与串口端口建好后端,再宣告 —— 服务端逐台回接收后
                    // 会立刻下发 CREATE/VOLUME 等 IRP,后端必须在第一条 IRP 到达前就位。
                    _rdpdrDrive?.Dispose();
                    _rdpdrDrive = roots.Count > 0 ? new RdpRdpdrDrive(roots, _rdpdrWritable) : null;
                    _rdpdrSerial?.Dispose();
                    _rdpdrSerial = serialId != 0
                        ? new RdpRdpdrSerial(serialId, _rdpdrSerialPort!, pdu => SendChannelData(rdpdr, pdu), _log)
                        : null;
                    SendChannelData(rdpdr, RdpRdpdr.BuildDeviceListAnnounce(devices));
                    var names = string.Join(",", System.Linq.Enumerable.Select(devices, d => d.Name));
                    _log($"RDP rdpdr 本端已宣告设备清单({devices.Count} 台:{names}),后端已就位,等服务端逐台应答");
                }
                break;
            }

            case RdpRdpdr.PktDeviceReply:
            {
                if (!RdpRdpdr.TryReadDeviceReply(msg.Data, out var reply))
                {
                    _log($"RDP rdpdr 设备应答正文不够({msg.Data.Length} 字节)");
                    break;
                }

                // status 是 NTSTATUS,0 才算这台盘服务端收下了。收到任何应答,都证明本端
                // 发出去的设备清单确实抵达了服务端 —— cliprdr "发了没人收"的通道层嫌疑到此排除。
                _log(reply.Status == 0
                    ? $"RDP rdpdr 服务端已接收设备 id {reply.DeviceId}(status 0x{reply.Status:X8})—— 出站铁证"
                    : $"RDP rdpdr 服务端拒绝设备 id {reply.DeviceId}(status 0x{reply.Status:X8})");
                break;
            }

            case RdpRdpdr.PktClientIdConfirm:
                // 服务端把我们那条 id 确认原样回显回来(pakid 同值 0x4343)。握手已按此推进,这里只记一笔。
                _log("RDP rdpdr 服务端回显本端的客户端 id 确认(握手已收到,无需再动)");
                break;

            case RdpRdpdr.PktIoRequest:
            {
                // 服务端认了盘就同步等完成:不回 IRP,远端点开映射盘会一直转圈。
                // 有只读后端就整条交给它(CREATE/卷信息/目录枚举/读文件…),拿回 (status, output)
                // 包成完成响应发回;没开重定向(后端为 null)时退回统一回 STATUS_UNSUCCESSFUL,
                // 让盘显示但点开给出干净错误,而不是把会话拖死。
                if (!RdpRdpdr.TryReadIoRequest(msg.Data, out var irp))
                {
                    _log($"RDP rdpdr I/O 请求正文不够({msg.Data.Length} 字节),对不上完成 id,不回");
                    break;
                }

                // 串口设备按设备 id 先分派:它的 READ/WAIT_ON_MASK 会挂起,完成包由后端
                // 从后台线程经 SendChannelData 写回。
                if (_rdpdrSerial?.TryHandle(irp) == true)
                    break;

                if (_rdpdrDrive is null)
                {
                    SendChannelData(rdpdr, RdpRdpdr.BuildIoCompletion(
                        irp.DeviceId, irp.CompletionId, RdpRdpdr.StatusUnsuccessful));
                    break;
                }

                if (!_rdpdrDrive.TryHandle(irp, out var ioStatus, out var output))
                {
                    _log($"RDP rdpdr I/O 请求 设备{irp.DeviceId} 完成{irp.CompletionId} " +
                        $"Major 0x{irp.Major:X8} 解析失败,回 STATUS_UNSUCCESSFUL");
                    SendChannelData(rdpdr, RdpRdpdr.BuildIoCompletion(
                        irp.DeviceId, irp.CompletionId, RdpRdpdr.StatusUnsuccessful));
                    break;
                }

                SendChannelData(rdpdr, RdpRdpdr.BuildIoCompletion(
                    irp.DeviceId, irp.CompletionId, ioStatus, 0, output));
                _log($"RDP rdpdr I/O 请求 设备{irp.DeviceId} 文件{irp.FileId} 完成{irp.CompletionId} " +
                    $"Major 0x{irp.Major:X8} Minor 0x{irp.Minor:X8} → 0x{ioStatus:X8}(输出 {output.Length} 字节)");
                break;
            }

            default:
                _log($"RDP rdpdr {RdpRdpdr.Name(msg.Type, msg.Id)},本端这一条还没实现处理");
                break;
        }
    }

    /// <summary>把本地磁盘(固定盘 + 已就绪的可移动盘/U 盘)列成待宣告的设备表:
    /// 一台文件系统设备,盘符当 8 字节 DOS 名,设备数据留空。
    /// 同时产出"设备 id→本地根路径"映射,交给只读后端 <see cref="RdpRdpdrDrive"/> 做 IRP 落地。</summary>
    private static List<RdpRdpdr.Device> EnumerateLocalDrives(out Dictionary<uint, string> roots)
    {
        var list = new List<RdpRdpdr.Device>();
        roots = new Dictionary<uint, string>();
        uint id = 1;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                    continue;
                // 读卡器空槽/介质没插时盘符存在但没就绪,映出去远端一读就报错,跳过。
                if (!drive.IsReady)
                    continue;
                // 盘符取根路径首字母("C:\" → "C"),这是服务端认设备的 DOS 名。
                var letter = drive.Name.Length > 0 ? drive.Name[..1] : drive.Name;
                list.Add(new RdpRdpdr.Device(RdpRdpdr.DtypFilesystem, id, letter, System.Array.Empty<byte>()));
                roots[id] = drive.Name;   // 根路径(如 "C:\")交给后端做路径映射
                id++;
            }
            catch
            {
                // 光驱拔介质/网络盘掉线时枚举会偶发抛异常,跳过这一台就是,不影响其余设备。
            }
        }
        return list;
    }

    /// <summary>把 SC_NET 回来的通道号与 CS_NET 的声明顺序对上号。</summary>
    private void BindChannelNames(RdpMcs.McsConnectInfo info)
    {
        for (var i = 0; i < info.VirtualChannels.Length && i < RdpMcs.StaticChannels.Length; i++)
        {
            var name = RdpMcs.StaticChannels[i].Name;
            _channelNames[info.VirtualChannels[i]] = name;
            if ((RdpMcs.DeclaredChannelOptions(name) & RdpMcs.ChannelOptionShowProtocol) != 0)
                _showProtocolChannels.Add(info.VirtualChannels[i]);
        }

        foreach (var (id, name) in _channelNames)
        {
            if (name == RdpMcs.DrdynvcChannelName)
                _drdynvcChannel = id;
            else if (name == RdpMcs.CliprdrChannelName)
                _cliprdrChannel = id;
            else if (name == RdpMcs.RdpdrChannelName)
                _rdpdrChannel = id;
            else if (name == RdpMcs.RdpSndChannelName)
                _rdpsndChannel = id;
        }

        // 收发都按这张表走,但它必须看得见:通道号绑错时「 inbound 能读懂、outbound 对端不认」
        // 这种半通状态只能靠这行和真机对得上号。
        _log("RDP 静态通道号绑定: " + string.Join(" ",
            _channelNames.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value}={kv.Key}")));
    }
}
