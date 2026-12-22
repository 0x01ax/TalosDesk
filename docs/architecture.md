# 结构与分层

> 主线壳是 Avalonia 工程(`TalosDesk.Avalonia/`,与 Core 共用 `TalosDesk` 命名空间)。
> 根目录 `TalosDesk.csproj` 与 WPF 界面源码(WPF 兼容壳)已停用,仅留存源码,
> 不参与构建、测试与出包;下面的目录清单是协议层与旧 WPF 壳的历史结构,
> 新增界面代码一律写在 `TalosDesk.Avalonia/`。

## 目录

```
TalosDesk/
  App.xaml(.cs)          应用入口
  MainWindow.xaml(.cs)   外壳:顶栏视图切换 + 三块视图宿主 + 状态栏 + 会话/标签管理
  AppLog.cs              运行日志(%LOCALAPPDATA%\TalosDesk\desktop.log)
  Themes/Dark.xaml       颜色与控件样式(唯一允许写色值的地方)
  Views/
    VaultView.xaml(.cs)          工作区:分区导航 + 工具栏 + 页面 + 详情面板
    VaultView.Hosts.cs           主机页:网格/列表/树 + 详情 + 增删改连
    VaultView.Monitor.cs         监控页:采样表
    VaultView.Forwards.cs        端口转发页:规则卡片 + 启动/停止 + 运行态
    VaultView.Keys.cs            密钥页:登记/移除私钥,文件丢失时标红
    VaultView.Proxies.cs         代理页:代理档卡片、增删改、被哪些设备用着
    MonitorProbe.cs              采样实现(TCP 延迟 + /proc)
    SftpView.xaml(.cs)           SFTP 双栏 + 多选/拖拽 + 传输队列(失败续传) + 新建目录/重命名/删除
    ForwardDialog.xaml(.cs)      新建/编辑转发规则(不在这里建连)
    ProxyDialog.xaml(.cs)        新建/编辑代理档(跳板机选设备,或填代理地址)
    PromptDialog.xaml(.cs)       单值输入框:重命名、新建目录共用
  Hosts/
    DeviceStore.cs       主机清单 + DPAPI 口令(%APPDATA%\TalosDesk\devices.json)
    ProxyStore.cs        代理档(跳板机 / SOCKS5 / HTTP,%APPDATA%\TalosDesk\proxies.json)
    KeyStore.cs          私钥登记表(路径 + 解析出的算法与指纹,%APPDATA%\TalosDesk\keys.json)
    ForwardStore.cs      转发规则 + `ForwardRunner`(建连、断开回报、退避重连,%APPDATA%\TalosDesk\forwards.json)
    ForwardBackoff.cs    重连节奏(1/2/4/8/16/30 秒,十次封顶) —— 纯函数,单测钉住
    KnownHosts.cs        主机指纹记录
    DeviceDialog.xaml(.cs)  新建/编辑主机
    PasswordPrompt.xaml(.cs) 临时问口令,不落盘
  Net/
    HostLink.cs          连路:一条流 + 要拆的东西(按反序拆)—— SSH / RDP / VNC / Telnet 共用
  Ssh/
    SshTransport.cs      传输层:版本交换、密钥交换、包层加解密、重协商
    SshKex.cs / SshCrypto.cs / SshHostKey.cs / SshWire.cs  算法与报文
    SshConnection.cs     一条连接 = 一个 session 通道 + 远端 shell
    SshCommand.cs        exec 通道:跑一条命令拿输出(监控用)
    SftpClient.cs        SFTP v3:另开一条连接,开 session 通道 + sftp 子系统
    SshPortForward.cs    端口转发:global request + direct-tcpip / forwarded-tcpip 通道
    HeartbeatWatch.cs    探活的判定规则(一个周期探一次,三个周期没回音就判死) —— 纯函数
    ProxyConnector.cs    连路:直连 / SOCKS5 / HTTP CONNECT / 跳板隧道,统一交回一条 HostLink
    SshPrivateKey.cs     私钥装载(SSH / PEM 格式,含带口令新格式的解密)
    BCryptPbkdf.cs(.Constants.cs)  bcrypt_pbkdf 与 Blowfish 常量表(移植自公开实现)
    SshAgent.cs          ssh-agent 客户端(命名管道)
    Umac.cs              UMAC-128(RFC 4418)
  Terminal/
    ConPty.cs            ConPTY 会话:CreatePipe → CreatePseudoConsole → CreateProcess
    VtScreen.cs          VT 屏幕缓冲(字符网格 + 控制序列 + 回滚历史)
    TerminalSearch.cs    在格子上找子串,顺带记下字符来自哪一列(宽字符占两格)
    RowRenderCache.cs    逐行重绘的比对表:内容没变的行不重画(行视觉逐个 RenderOpen)
    TerminalControl.cs   自绘渲染、选区、滚动、查找高亮、键盘映射
  Sessions/
    TerminalPane.cs      一个窗格 = 一个终端 + 一个会话,自己管生命周期
    SessionRecorder.cs   会话日志录制:可打印文本落盘,每写必刷;默认名/指定文件(追加)
    SessionTab.cs        一个标签 = 1~2 个窗格,分屏用三列 + GridSplitter
    SshSession.cs / TelnetSession.cs / SerialSession.cs  具体协议会话
  Remote/
    IRemoteSession.cs    VNC / RDP 共用的接口:BGRA 帧 + 状态文本 + 退出码
    RemotePane.cs        图形会话窗格:贴帧、把键鼠转成远端事件
    KeyMap.cs            WPF Key → X11 keysym
  Rdp/
    RdpClient.cs         RDP 客户端:纯 TLS + MCS + FastPath,不用系统自带远程桌面
    RdpConnection.cs     TCP → X.224 → TLS 的第一段链路
    RdpNegotiation.cs    X.224 Connection Request/Confirm 与安全层选择
    RdpMcs.cs            MCS(T.125)连接阶段
    RdpCapabilities.cs   Demand Active / Confirm Active 能力协商
    RdpSharePdus.cs      Confirm Active 之后的三件套(Synchronize / Control / Font List)
    RdpClientInfo.cs     Client Info PDU:把凭据交给服务端
    RdpCredSsp.cs        CredSSP(NLA)客户端
    RdpCredentials.cs    登录名拆分:DOMAIN\user 拆域,user@domain 按 UPN
    RdpKnownHosts.cs     RDP 服务端证书指纹记录(TOFU,%APPDATA%\TalosDesk\rdp_certs.json)
    RdpCertificateVerifier.cs  证书指纹校验:首次记录、一致放行、变化须人工确认
    RdpErrorInfo.cs      服务端断开原因(ERRINFO)码到中文
    RdpNtlm.cs           NTLMv2
    RdpFastPath.cs       FastPath 输出/输入封装
    RdpBitmapUpdate.cs   位图更新解析 + 整屏帧缓冲(含 8bpp 调色板索引贴图)
    RdpPaletteUpdate.cs  调色板更新(TS_UPDATE_PALETTE)解析:RGB 项转 256 项 BGRA
    RdpGfxWire.cs        GFX 通道信封:拆 RDP_SEGMENTED_DATA、解 RDP8、认命令号
    RdpGfxRenderer.cs    GFX 绘图命令分派:surface/缓存/成帧,输出直接写帧缓冲
    RdpGfxSurface.cs     一块 GFX surface:CA_PROGRESSIVE 的系数基准、脏区、上屏
    RdpGfxProgressive.cs CA_PROGRESSIVE 容器(REGION/TILE 头)
    RdpProgressivePixel.cs  RLGR1 熵解码、逆量化、逆 DWT、YCbCr→RGB
    RdpProgressiveUpgrade.cs  UPGRADE 遍:Simplified-RL + 位平面精化
    RdpClearCodec.cs     CLEARCODEC 解压(残差/条带/子编码三层 + vBar/字形缓存)
    RdpPlanarDecoder.cs  RDP 6.0 位图压缩(MS-RDPEGDI)解码:ARGB/AYCoCg、CLL、RLE、色度二次采样;GFX 的 PLANAR 也走它
    RdpRleDecoder.cs     交错 RLE 位图解码
    RdpPointer.cs        FastPath 指针更新 + 光标形状(Color/New/Large)解析
    RdpAvc444Session.cs  常驻 AVC444/AVC444v2 解码会话:跨块参考帧、LC=0/1/2 配对
    RdpAvc444Decoder.cs  AVC444 线格式拆分 + YUV444→BGRA(16.16 定点查表)
    MediaFoundationH264.cs / MediaFoundationH264Session.cs
                         Media Foundation H.264 硬解封装;低延迟模式关掉内部重排序缓冲
    RdpGfxProbe.cs       GFX 能力集(默认 8.0 + 10.4 / AVC_THINCLIENT)与命令速读
    RdpInput.cs / RdpKeymap.cs  键鼠事件编码与扫描码换算
    RdpChannelChunker.cs 静态虚拟通道的分块/重组(MS-RDPBCGR 2.2.6.1)
    RdpDynamicChannel.cs 动态虚拟通道(MS-RDPEDYC)与显示器布局(MS-RDPEDISP,单/多显示器切分)
    RdpUdpWire.cs        RDP-UDP(MS-RDPEUDP V1/V2)线格式:大端头、SYN/SYN+ACK、ACK 向量 RLE、数据报拼装
    RdpUdpConnection.cs  可靠 UDP 字节流:握手、重传、窗口、保活、停顿检测(SslStream 的底层流)
    RdpTunnel.cs         MS-RDPEMT 隧道 PDU 与客户端隧道(UDP → TLS 指纹比对 → Create Request/Response)
    RdpMultitransport.cs Multitransport 协商报文与 Soft-Sync 请求/响应字节布局
    RdpClient.Tunnel.cs  RdpClient 的隧道接线:Multitransport 协商、隧道线程、Soft-Sync 出站切换
    RdpCliprdr.cs        剪贴板通道 cliprdr 报文(MS-RDPECLIP)
    RdpClipFiles.cs      文件剪贴板的 FILEGROUPDESCRIPTORW 与 FILECONTENTS 编解码
    RdpRdpdr.cs          设备重定向通道 rdpdr 报文(MS-RDPEFS)
    RdpRdpdrDrive.cs     rdpdr 只读文件系统后端:IRP→本地盘映射、目录枚举、读文件
    RdpSerialProtocol.cs 串口重定向协议常量与结构构建(MS-RDPESP:IOCTL 码、COMMPROP、SERIAL_STATUS)
    RdpRdpdrSerial.cs    rdpdr 串口后端:IRP→本机串口,挂起 READ/WAIT_ON_MASK、事件采样
    RdpAsn1.cs / RdpWire.cs / RdpFrameReader.cs  DER 编解码与报文读写
    RdpTap.cs            诊断:把 TLS 记录按类型/长度成帧打出来
    RdpDiagnostics.cs    诊断开关总闸:cliprdr 报文摆法、CS_NET 通道声明位、FastPath 长度口径
  Vnc/
    VncClient.cs         RFB 3.8 客户端:握手、安全类型、帧缓冲更新
    VncAuth.cs           VNC 认证
    VncWire.cs           报文读写
  Theming/
    DarkTitleBar.cs      标题栏跟随深色(DWM 属性)
  Agent/
    Settings.cs          模型配置(%APPDATA%\TalosDesk\settings.json);接口密钥只存 DPAPI 密文
    LlmClient.cs         主流模型兼容 /chat/completions,只用 System.Text.Json + HttpClient
    TerminalTools.cs     工具定义与执行
    AgentPanel.xaml(.cs) 右栏对话与命令审批卡片
    SettingsWindow.xaml(.cs)  模型设置窗口
  tools/
    build.ps1            发布 + 组装免安装目录 + 压缩
    build-single.ps1     单文件加固版(自包含 + Obfuscar 混淆)
    make-setup.ps1       打安装包 exe
    test.ps1             跑单元测试(可选 -Filter / -NoBuild)
    capture-window.ps1   只截应用窗口的截图工具,用于验证 UI 改动
    check-release-clean.ps1  发行物清洁断言(build.ps1 调用)
    obfuscar.xml         混淆白名单:UI/序列化命名空间保留原名
    installer/           安装器源码与卸载脚本
    stub_ssh.py          本机假 SSH 服务端(第三方 SSH 库),网关可冻结/掐断
    stub_sftp_server.py  本机假 SFTP 服务端
    relay.py             本机 TCP 直通转发,真机演练里那个"能杀掉的中间盒"
    rdp-check/ 等探针工程  协议取证与性能测量(源码随仓库,抓包与产物不入库)
  TalosDesk.Tests/        xunit 测试工程:主工程以 InternalsVisibleTo 暴露内部类型
```

其余 `shot-*.ps1`、`verify-t4.ps1` 等是本机一次性验证脚本,依赖本机环境与取证产物,
随 `.gitignore` 不入库。

## 分层原则

管道只吐字节(`ConPtySession`),字节只解释成屏幕(`VtScreen`),
屏幕只负责画(`TerminalControl`),窗格和标签只负责摆放。加颜色改 `VtScreen`,
不要动渲染控件。

连路同为一条:`HostLink` 出一条款式统一的流,SSH / RDP / VNC / Telnet / SFTP / 监控 /
端口转发都从同一个出口拿流;串口是一根物理线,不经过它。
