# 结构与分层

> 主线壳是 Avalonia 工程(`TalosDesk.Avalonia/`,与 Core 共用 `TalosDesk` 命名空间)。
> 旧的 WPF 兼容壳与根目录 `TalosDesk.csproj` 已移除;根目录下的 `Views/`、`Terminal/`、
> `Hosts/`、`Sys/`、`Net/` 只剩跨工程共享的少量源文件,由各 `.csproj` 以 `<Compile Include>` 链接,
> 新增界面代码一律写在 `TalosDesk.Avalonia/`。

## 目录

```
TalosDesk/
  Core/                  协议与应用核心(net10.0 跨平台,不依赖界面框架)
    Agent/               Agent 会话、模型客户端、工具、知识库等
    Hosts/               设备/代理/密钥/转发/主机指纹等存储与模型
    Net/                 HostLink 等连路抽象
    Rdp/                 RDP 客户端与编解码(见下)
    Ssh/                 SSH/SFTP/端口转发/密钥/Agent
    Tunnel/              QUIC/Hysteria2/REALITY 等隧道
    Quic/                QUIC 传输层
    Terminal/            终端屏幕/查找/渲染缓存等纯逻辑
    Sessions/            会话模型与录制
    Remote/               远程会话接口与键鼠映射
    Localization/         多语言(Loc.cs + en.json)
    Platform/             平台服务接口
    Preferences/          偏好设置
  Platform.Windows/      Windows 专有实现(DPAPI、Media Foundation H264、本机采集/网络/提权等)
  Platform.Linux/        Linux 专有实现(PTY、AES-GCM 密钥保护、本机采集/网络/FFmpeg H264 等)
  PlatformSupport/       平台启动引导与 JPEG 解码辅助
  TalosDesk.Avalonia/    Avalonia 主线壳:窗口、Chrome、主机/会话/远程/终端/工具页、设置
  TalosDesk.Tests/       xunit 测试工程(引用 Avalonia 主线壳;Windows/Linux 均按宿主切 TFM,Headless+Avalonia)
  Assets/                图标
  Views/                 MonitorProbe.cs、SelectionModel.cs(链接进 Avalonia 壳)
  Terminal/              ConPty.cs(链接进 Avalonia Windows 目标)
  Hosts/                 HostImport.cs(链接进 Core)
  Sys/                   LocalFormat/LocalProbe/HostNetwork/ElevatedNet(链接进 Avalonia/Platform)
  Net/                   ShellBridge.cs(链接进 Avalonia 壳)
  tools/                 构建、签名、测试、探针与安装器源码
```

`Core/Rdp/` 主要文件:

```
RdpClient.cs            RDP 客户端:纯 TLS + MCS + FastPath,不用系统自带远程桌面
RdpConnection.cs        TCP → X.224 → TLS 的第一段链路
RdpNegotiation.cs       X.224 Connection Request/Confirm 与安全层选择
RdpMcs.cs               MCS(T.125)连接阶段
RdpCapabilities.cs      Demand Active / Confirm Active 能力协商
RdpSharePdus.cs         Confirm Active 之后的三件套(Synchronize / Control / Font List)
RdpClientInfo.cs        Client Info PDU:把凭据交给服务端
RdpCredSsp.cs           CredSSP(NLA)客户端
RdpCredentials.cs       登录名拆分:DOMAIN\user 拆域,user@domain 按 UPN
RdpKnownHosts.cs        RDP 服务端证书指纹记录(TOFU,%APPDATA%\TalosDesk\rdp_certs.json)
RdpCertificateVerifier.cs  证书指纹校验:首次记录、一致放行、变化须人工确认
RdpErrorInfo.cs         服务端断开原因(ERRINFO)码到中文
RdpNtlm.cs              NTLMv2
RdpFastPath.cs          FastPath 输出/输入封装
RdpBitmapUpdate.cs      位图更新解析 + 整屏帧缓冲(含 8bpp 调色板索引贴图)
RdpPaletteUpdate.cs     调色板更新(TS_UPDATE_PALETTE)解析:RGB 项转 256 项 BGRA
RdpGfxWire.cs           GFX 通道信封:拆 RDP_SEGMENTED_DATA、解 RDP8、认命令号
RdpGfxRenderer.cs       GFX 绘图命令分派:surface/缓存/成帧,输出直接写帧缓冲
RdpGfxSurface.cs        一块 GFX surface:CA_PROGRESSIVE 的系数基准、脏区、上屏
RdpGfxProgressive.cs    CA_PROGRESSIVE 容器(REGION/TILE 头)
RdpProgressivePixel.cs  RLGR1 熵解码、逆量化、逆 DWT、YCbCr→RGB
RdpProgressiveUpgrade.cs  UPGRADE 遍:Simplified-RL + 位平面精化
RdpClearCodec.cs        CLEARCODEC 解压(残差/条带/子编码三层 + vBar/字形缓存)
RdpPlanarDecoder.cs     RDP 6.0 位图压缩(MS-RDPEGDI)解码:ARGB/AYCoCg、CLL、RLE、色度二次采样;GFX 的 PLANAR 也走它
RdpRleDecoder.cs        交错 RLE 位图解码
RdpPointer.cs           FastPath 指针更新 + 光标形状(Color/New/Large)解析
RdpAvc444Session.cs     常驻 AVC444/AVC444v2 解码会话:跨块参考帧、LC=0/1/2 配对
RdpAvc444Decoder.cs     AVC444 线格式拆分 + YUV444→BGRA(16.16 定点查表)
RdpGfxProbe.cs          GFX 能力集(默认 8.0 + 10.4 / AVC_THINCLIENT)与命令速读
RdpInput.cs / RdpKeymap.cs  键鼠事件编码与扫描码换算
RdpChannelChunker.cs    静态虚拟通道的分块/重组(MS-RDPBCGR 2.2.6.1)
RdpDynamicChannel.cs    动态虚拟通道(MS-RDPEDYC)与显示器布局(MS-RDPEDISP,单/多显示器切分)
RdpUdpWire.cs           RDP-UDP(MS-RDPEUDP V1/V2)线格式
RdpUdpConnection.cs     可靠 UDP 字节流:握手、重传、窗口、保活、停顿检测
RdpTunnel.cs            MS-RDPEMT 隧道 PDU 与客户端隧道
RdpMultitransport.cs    Multitransport 协商报文与 Soft-Sync 请求/响应字节布局
RdpClient.Tunnel.cs     RdpClient 的隧道接线
RdpCliprdr.cs           剪贴板通道 cliprdr 报文(MS-RDPECLIP)
RdpClipFiles.cs         文件剪贴板的 FILEGROUPDESCRIPTORW 与 FILECONTENTS 编解码
RdpRdpdr.cs             设备重定向通道 rdpdr 报文(MS-RDPEFS)
RdpRdpdrDrive.cs        rdpdr 只读文件系统后端
RdpSerialProtocol.cs    串口重定向协议常量与结构构建(MS-RDPESP)
RdpRdpdrSerial.cs       rdpdr 串口后端
RdpAsn1.cs / RdpWire.cs / RdpFrameReader.cs  DER 编解码与报文读写
RdpTap.cs               诊断:把 TLS 记录按类型/长度成帧打出来
RdpDiagnostics.cs       诊断开关总闸
```

`TalosDesk.Tests/` 是 xunit 测试工程,通过 `InternalsVisibleTo` 访问内部类型;
协议取证与性能探针源码在 `tools/` 下(抓包与产物不入库)。

## 分层原则

管道只吐字节(`ConPtySession` / `LinuxPtySession`),字节只解释成屏幕(`VtScreen`),
屏幕只负责画(`TerminalView` / `TerminalControl`),窗格和标签只负责摆放。加颜色改 `VtScreen`,
不要动渲染控件。

连路同为一条:`HostLink` 出一条款式统一的流,SSH / RDP / VNC / Telnet / SFTP / 监控 /
端口转发都从同一个出口拿流;串口是一根物理线,不经过它。
