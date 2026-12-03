# Talos Desk

Talos Desk 的桌面版,**独立仓库**:WPF / .NET 10。
它和 Talos Web 版(`talos/` + `ui/`)是两个项目,不共享一行代码,各自的提交、构建与发布互不影响。
不引 Electron、不套 WebView、不接 Claude Code / Codex,智能体能力由内置模型直接提供。

## 为什么另起一条线

Netcatty 走的是"终端客户端 + 把外部 CLI 塞进 PTY + 用 MCP 回环把工作区能力喂给它"。那条路要跟着
各家 CLI 的私有协议与权限语义走,升级一次改一次,而且治理权在外。

Talos Desk 走另一条:**终端归人,智能体归自己**。窗口里是真正的本机会话(ConPTY),
右侧面板是内置模型驱动的操作入口,审批、证据、回滚都在自己手里。

## 当前进度

已完成(可运行):

- ConPTY 本机会话:Win10 1809 起的系统能力,P/Invoke 直连,无第三方终端库
- VT 屏幕缓冲:光标定位、清屏清行、插入删除、滚屏、保存恢复光标
- 颜色:16 色 / 256 色 / 真彩、粗体提亮、反显,中文与 emoji 按双格对齐
- 回滚 5000 行:滚轮、Shift+PageUp/PageDown、Ctrl+Home/End,右侧细滚动条
- 渲染按行走:一屏拆成每行一个视觉,只有内容真变了的行才重排版 —— 输出洪水时不再一帧
  重排上千个格子,光标闪烁只重画覆盖层
- 选中复制:鼠标拖选高亮,Ctrl+C 有选区就复制、没选区才是中断
- SSH 会话:自研传输层(版本交换 / 密钥交换 / 加解密 / 重协商)、口令与 keyboard-interactive 认证、
  主机指纹校验、pty 尺寸跟随窗口变化
- SSH 认证补充:私钥(OpenSSH 新格式 / PKCS#1 / SEC1 / PKCS#8)、带口令的 PEM 私钥、
  带口令的 OpenSSH 新格式私钥(bcrypt_pbkdf + aes256-ctr/cbc,自研移植 OpenBSD 实现)、ssh-agent;
  MAC 支持 umac-128。口令错/缺口令当场报人话,不留到连接时伪装成认证失败
- SSH 端口转发:自研 `tcpip-forward` / `cancel-tcpip-forward` 与 `direct-tcpip` / `forwarded-tcpip` 通道,
  本地 `-L` 与远端 `-R`、动态端口、撤销后服务端端口确实回收
- Telnet 与串口会话:与 SSH 共用同一套窗格 / 标签生命周期
- 远程图形会话:VNC(RFB 3.8)与 RDP(纯 TLS + 自研 MCS + FastPath)各自实现同一套
  `IRemoteSession`,画面进独立标签页,键鼠按远端坐标换算后回送
- RDP 画面编解码:GFX 通道一条龙,自己解的不依赖系统解码器
  - CA_PROGRESSIVE(RemoteFX 渐进):容器解析 → RLGR1 熵解码 → 逆量化 → 逆 DWT → YCbCr→RGB,
    含 UPGRADE 遍的位平面精化
  - CLEARCODEC:残差 / 条带 / 子编码三层解压,带 vBar 与字形缓存
  - PLANAR(RDP 6.0 平面编码)、裸像素、交错 RLE
  - H.264:AVC420(4:2:0)、AVC444、AVC444v2(YUV444 / YUV444v2)
    走 Media Foundation 的 H.264 硬解,常驻会话跨块保留参考帧,
    低延迟模式关掉解码器内部的重排序缓冲(否则前 25 帧不出画面)
  - 解码输出的**行距**和**画幅**都问 Media Foundation 要(`MF_MT_DEFAULT_STRIDE` /
    `MF_MT_FRAME_SIZE`),不自己按 16 对齐算 —— 两者差十几像素时,
    色度平面会整体错位,每行色度取自错误位置,表现为横向条纹
  - MF 的 H.264 输出是 **NV12**(色度 U/V 交错),不是 I420 的两张平面;
    按 I420 读会满屏彩色噪点
  - 能力集默认报 8.0 + 10.4 并置 `AVC_THINCLIENT`(0x40)—— 服务端于是直接发 H.264,
    不再退回到 CA_PROGRESSIVE 那条慢路径
  - YUV444→BGRA 用 16.16 定点查表,不用浮点;平面缓冲跨帧复用,不每帧重新分配
  - **RDP 这一条线已于 1.0.19 结项**。结项判据(全部实机验过,数据见下面的验收表):
    画面正确(噪点归因清楚)、跟手感达标(端到端延迟中位 8~9ms)、首屏整屏一次呈现、
    解码管线有余量(占用 3~6%)。剩下的两件事**不是客户端能修的**:
    ① 198.51.100.59 的满屏噪点 = 远端渲染本身(微软自己的 mstsc 同款噪点,
       我们与 mstsc 逐像素相关 0.977),要治得去查那台机器的显示驱动/混合显卡;
    ② 「和 mstsc 一样流畅」缺同口径对照 —— 远端 DCOM 被拒(远程 UAC token 过滤),
       没法在远端拉确定性动画源,只能在远端人工开个自绘动画窗口后补测
- RDP 光标形状:Color / New / Large 三种都解,支持指针缓存(0xB 装填、0xA 引用)与
  形状内反色像素(棋盘黑白),远端换光标形状时实时跟上
- RDP 剪贴板共享:文本与文件都是双向(MS-RDPECLIP,长格式名模式)。文件走
  FileGroupDescriptorW 清单 + FILECONTENTS 分块:远端按 lindex 要、本端回一段,
  取回方向落临时目录后写回本机剪贴板。真机(198.51.100.59)往返验过 ——
  本机文件贴进远端下载目录(45 字节逐字节一致),远端复制再把同一个文件取回来也逐字节相同
- 外壳:顶栏三个视图(工作区 / 终端 / SFTP)、终端视图带标签条(含 `+` 新建)、底部状态栏
- 终端查找:Ctrl+F 在回滚缓冲(5000 行)里找子串,命中全部点亮、当前那处另用一种颜色,
  Enter / Shift+Enter 前后翻,计数如实显示。选中一行文本再按 Ctrl+F 会把它带进查找框;
  输出还在往下刷时会重算命中,但尽量停在原来那一行附近
- 会话日志录制:标签右键一键开录/停录,默认名「标题-时间.log」落
  %LOCALAPPDATA%\TalosDesk\session-logs,不弹框;「录制到指定文件…」才弹「另存为」
  (预填默认名,可改名换路径,取消就不录),指定已存在的文件是追加不是覆盖。
  可打印文本(VT 序列不进日志)逐段落盘,每写必刷;录制中状态栏明示文件名
  (悬停看全路径),重连不中断同一份文件
- 工作区(Vault):左侧九个分区导航(208px,可折叠到 56px)、主机区分格/列表/树三种看法、
  搜索、排序、新建主机、本机终端;选中主机从右侧升起 380px 详情面板(删除/编辑/连接)
- 主机清单:名称/地址/端口/用户/口令(DPAPI)/私钥/分组/备注,支持分组归并与“最近连接”排序
- 密钥管理:只登记私钥的路径与指纹,密钥本体留在原处不复制;文件不在了就标红并说明会发生什么,
  新增主机时直接从密钥库选,不必再手打路径
- 监控:逐台采 TCP 延迟(不用登录)+ /proc 负载、内存、根分区;采不到的项写原因,不填假数据
- 网络诊断:工具页提供独立的 DNS 测试、TCP 测试和 UDP 探测;全部为本机直连、不读凭据。
  UDP 无连接握手,结果明确区分「有回复」与「无回复(不确定)」,不把无回复误报成端口关闭
- 端口转发页:规则增删改(方向、监听端口、目标),保存时不占连接,点「启动」才建隧道;
  运行态(本机监听地址、端口占用)由后台的 `ForwardRunner` 回报后重画
- 转发链路自己会告状:每 30 秒发一次 `keepalive@openssh.com`,90 秒收不到任何回包就判定
  链路已死并主动断开(读循环卡在死连接上时连异常都没有,不自己探就等于永远显示运行中)。
  断开后卡片变「重连中」并按 1/2/4/8/16/30 秒退避重连,最多十次;重连沿用断线前的实际端口,
  `-R` 的固定端口被临时占用时退回让服务端重新分配
- 连路代理:设备可以选一条代理档 —— 跳板机、SOCKS5、HTTP CONNECT。跳板机复用 SSH 的
  `direct-tcpip` 通道,把它包成一条普通流交给上层;跳板机本身是主机清单里的设备,那台设备
  自己也能挂代理档,于是多跳是递归出来的。成环与悬空引用在建连之前就拒掉,不白等超时。
  这条连路(`HostLink`)不分协议:SSH 会话、SFTP、端口转发、监控、RDP、VNC、Telnet 都从
  同一个出口拿流,只是串口是一根物理线,不经过它
- SFTP:自研 SFTP v3(独立连接 + sftp 子系统),本机/远端双栏、可拖分隔、上传/下载、
  传输进度与历史;两侧都能新建目录,右键可重命名与删除。Ctrl/Shift 多选,按钮与拖拽
  都作用于整个选区;目录递归上传/下载;失败行亮出「续传」按钮,重连后从已有长度接着传
  (STAT 比对两边长度:相等即完成,对面更长则从头重来)
- 智能体:OpenAI 兼容接口直连,三个工具(run_command / read_terminal / list_sessions),
  run_command 必须人点「执行」才发到终端;面板在终端视图右侧可开合(368px)。
  接口密钥只在内存里是明文,`settings.json` 里存的是 DPAPI 密文(跟设备口令同一套),
  老版本留下的明文会在读入时自动换成密文
- 深色主题集中在 `Themes/Dark.xaml`,XAML 里不写十六进制;标题栏跟随深色
- 测试:`TalosDesk.Tests` 是 xunit 工程,1203 项盖住屏幕网格、终端查找的列号映射、SSH 报文逐字节、
  私钥解析(含 bcrypt_pbkdf 标准向量与 ssh-keygen 现生成加密钥的端到端)、DPAPI、代理握手与跳板链路(含 RDP/VNC/Telnet 走的那个协议无关入口)、
  连路的拆解顺序、转发探活与退避、RDP 诊断开关的默认值与通道声明位、
  以及三层位图解码(更新解析、未压缩行序与 5/5/5~5/6/5 展开、交错 RLE、RDP 6.0 平面编码)、
  GFX 能力集与绘图命令(CA_PROGRESSIVE、CLEARCODEC、PLANAR、AVC420/AVC444/AVC444v2
  的线格式解析与跨块配对)、光标形状(Color/New/Large 三种与反色像素)、
  日志队列的并发不丢行与后台自落盘、终端逐行重绘的比对边界、模型密钥的落盘形态、
  会话录制的落盘与重连追加、SFTP 续传的七种长度组合(对着 paramiko 假服务端);
  `tools/test.ps1` 一条命令跑完。
  其中 8 项实机验证(203.0.113.27),靠环境变量开关
- 打包:`tools/build.ps1` 出免安装目录 + zip,加 `-Setup` 再出安装包 exe

未做。界面上有入口的,页面里如实写了「未实现」,不拿假数据充数:

**功能缺口**

- 代码片段、独立笔记(设备笔记现在靠详情面板的“备注”顶着)

**只做了一层**

- 代理:串口以外都走同一条连路,RDP / VNC / Telnet 已接入;串口是一根物理线,
  没有"连路"这回事
- RDP 静态虚拟通道:通道地基(分块/重组 + CS_NET 声明)已立起来,drdynvc 上的自适应分辨率通了。
  cliprdr(剪贴板)的文本与文件双向已通(见上),拖拽传输、目录递归复制还没做 ——
  协议清单里只报一层,目录条目取回时也只建那一层。
  rdpdr(设备重定向)走通了门票握手(服务端宣告→本端回 id 确认+计算机名→服务端要能力→本端答能力),
  并在此之上补了设备清单宣告:真机上本端报上本地磁盘 C、D,服务端逐台回了接收(status 0)并随即主动
  下发 I/O 请求 —— 这条与 cliprdr 同用一套 SendChannelData,由此把出站送达坐实为铁证,也反过来排除了
  cliprdr"发了没人收"的通道层嫌疑。I/O 请求(IRP)也已接上:本端解析请求头并按 CompletionID 逐条回完成
  响应;真机(17763)上服务端一连开 C、D 根目录发来十余条 IRP_MJ_CREATE,本端全部回应答、会话 25 秒稳定
  存活 —— 不再出现"收了 IRP 不回、远端点开映射盘卡死"。内容服务现已实现为**只读**文件系统后端
  (RdpRdpdrDrive):CREATE 开根/子路径、QUERY_VOLUME 报真实盘量、QUERY_INFORMATION 回文件基本信息、
  QUERY_DIRECTORY 逐条枚举(先 `.``..` 再真实条目,取完回 STATUS_NO_MORE_FILES)、READ 按偏移读字节;
  路径解析把设备根钉死为前缀挡 `..` 越界,任何 WRITE/SET 一律回 STATUS_MEDIA_WRITE_PROTECTED。
  279/279 单测绿(含逐字节应答校验与喂 IRP 序列的目录/读集成测试)。设备宣告默认仍关闭(Connect 的
  driveRedirection 参数,只在探针里开),以免默认把本地盘暴露给远端。
- SFTP:改权限、远端文本编辑还没做
- 监控:只能采 SSH 设备且需要已存口令;RDP / VNC / 串口没有采集项,如实写“采不到”
- 密钥:只登记路径与指纹,不能“先试一下这把钥匙能不能登录这台”
- 端口转发:探活只做在转发连接上(终端会话靠人在敲,没加);重连十次仍失败就停下等人点「重试」,
  不做无限重试;`-R` 重连后端口若被服务端重新分配,规则里存的老端口不会自动改
- 终端:查找是固定子串(不分大小写),不跨行、不支持正则
- 设置:只有接口地址 / 密钥 / 模型 / 工具往返次数四项,终端字体字号、主题、快捷键还不能配

**协议层明确不支持**

- RDP 的 RDSTLS / RDS-AAD 认证(纯 TLS 的 RDP 不受影响)
- RDP 位图的色度二次采样(AYCoCg + CS)与部分 FastPath 更新类型(调色板)

**工程欠账**

- CI 只有本地脚本(`tools/test.ps1`),不接云端流水线
- 安装包未做代码签名;终端行内超链接未识别

## 结构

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
    SshPrivateKey.cs     私钥装载(OpenSSH / PEM 格式,含带口令新格式的解密)
    BCryptPbkdf.cs(.Constants.cs)  bcrypt_pbkdf 与 Blowfish 常量表(移植自 OpenBSD)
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
    RdpClient.cs         自研 RDP 客户端:纯 TLS + 自研 MCS + FastPath,不用系统 mstsc
    RdpConnection.cs     TCP → X.224 → TLS 的第一段链路
    RdpNegotiation.cs    X.224 Connection Request/Confirm 与安全层选择
    RdpMcs.cs            MCS(T.125)连接阶段
    RdpCapabilities.cs   Demand Active / Confirm Active 能力协商
    RdpSharePdus.cs      Confirm Active 之后的三件套(Synchronize / Control / Font List)
    RdpClientInfo.cs     Client Info PDU:把凭据交给服务端
    RdpCredSsp.cs        CredSSP(NLA)客户端
    RdpNtlm.cs           NTLMv2
    RdpFastPath.cs       FastPath 输出/输入封装
    RdpBitmapUpdate.cs   位图更新解析 + 整屏帧缓冲
    RdpGfxWire.cs        GFX 通道信封:拆 RDP_SEGMENTED_DATA、解 RDP8、认命令号
    RdpGfxRenderer.cs    GFX 绘图命令分派:surface/缓存/成帧,输出直接写帧缓冲
    RdpGfxSurface.cs     一块 GFX surface:CA_PROGRESSIVE 的系数基准、脏区、上屏
    RdpGfxProgressive.cs CA_PROGRESSIVE 容器(REGION/TILE 头)
    RdpProgressivePixel.cs  RLGR1 熵解码、逆量化、逆 DWT、YCbCr→RGB
    RdpProgressiveUpgrade.cs  UPGRADE 遍:Simplified-RL + 位平面精化
    RdpClearCodec.cs     CLEARCODEC 解压(残差/条带/子编码三层 + vBar/字形缓存)
    RdpPlanarDecoder.cs  RDP 6.0 位图压缩(MS-RDPEGDI)解码;GFX 的 PLANAR 也走它
    RdpRleDecoder.cs     交错 RLE 位图解码
    RdpPointer.cs        FastPath 指针更新 + 光标形状(Color/New/Large)解析
    RdpAvc444Session.cs  常驻 AVC444/AVC444v2 解码会话:跨块参考帧、LC=0/1/2 配对
    RdpAvc444Decoder.cs  AVC444 线格式拆分 + YUV444→BGRA(16.16 定点查表)
    MediaFoundationH264.cs / MediaFoundationH264Session.cs
                         Media Foundation H.264 硬解封装;低延迟模式关掉内部重排序缓冲
    RdpGfxProbe.cs       GFX 能力集(默认 8.0 + 10.4 / AVC_THINCLIENT)与命令速读
    RdpInput.cs / RdpKeymap.cs  键鼠事件编码与扫描码换算
    RdpChannelChunker.cs 静态虚拟通道的分块/重组(MS-RDPBCGR 2.2.6.1)
    RdpDynamicChannel.cs 动态虚拟通道(MS-RDPEDYC)
    RdpCliprdr.cs        剪贴板通道 cliprdr 报文(MS-RDPECLIP)
    RdpClipFiles.cs      文件剪贴板的 FILEGROUPDESCRIPTORW 与 FILECONTENTS 编解码
    RdpRdpdr.cs          设备重定向通道 rdpdr 报文(MS-RDPEFS)
    RdpRdpdrDrive.cs     rdpdr 只读文件系统后端:IRP→本地盘映射、目录枚举、读文件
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
    LlmClient.cs         OpenAI 兼容 /chat/completions,只用 System.Text.Json + HttpClient
    TerminalTools.cs     工具定义与执行
    AgentPanel.xaml(.cs) 右栏对话与命令审批卡片
    SettingsWindow.xaml(.cs)  模型设置窗口
  tools/
    capture-window.ps1   只截应用窗口的截图工具,用于验证 UI 改动
    shot-page.ps1        点开某个工作区分区(可再点一个按钮)再截图,UI 冒烟用
    shot-term-search.ps1 开本机会话、打几行字、按 Ctrl+F 查找,截终端查找的图
    shot-terminal-rows.ps1  开本机会话、敲一行算式、截两张图,核对逐行重绘后的首帧与增量更新
    shot-forward-reconnect.ps1  起假 SSH 服务端 → 启动转发 → 杀掉服务端 → 再拉起,截断线与恢复三张图
    shot-forward-live.ps1 同上,但真机在 relay 后面:杀掉 relay 就是真断线,截真机的断线与恢复
    stub_ssh.py          本机假 SSH 服务端(paramiko),网关可冻结/掐断,给探活和重连做验证
    relay.py             本机 TCP 直通转发,真机演练里那个"能杀掉的中间盒"
    test.ps1             跑单元测试(可选 -Filter / -NoBuild)
    build.ps1            发布 + 组装免安装目录 + 压缩
    build-single.ps1     单文件加固版(自包含 + Obfuscar 混淆)
    obfuscar.xml         混淆白名单:UI/序列化命名空间保留原名
    make-setup.ps1       打安装包 exe
    installer/           安装器源码与卸载脚本
  TalosDesk.Tests/        xunit 测试工程:主工程以 InternalsVisibleTo 暴露内部类型
```

分层原则:管道只吐字节(`ConPtySession`),字节只解释成屏幕(`VtScreen`),
屏幕只负责画(`TerminalControl`),窗格和标签只负责摆放。加颜色改 `VtScreen`,
不要动渲染控件。

## 运行

开发阶段一律跑免安装目录里的那一份,不用 `dotnet run`,也不看 `bin\Debug`:

```powershell
.\tools\build.ps1 -NoZip                            # 刷新免安装目录(不压缩)
artifacts\TalosDesk-1.0.0-win-x64\TalosDesk.exe      # 双击或直接调,开发就开这个
```

理由:发给别人的和自己在看的必须是同一份布局。`bin\Debug` 依赖本机装好的 .NET 运行时,
一旦出现“我这儿好的、别人那儿打不开”,排查的永远不是当时看的那一份,先走一轮弯路。

编译本身仍是 `dotnet build`;纯逻辑验证看 `bin\` 的产物,看界面一律看免安装目录。
需要 .NET SDK 10 与 Windows 10 1809 以上(ConPTY)。

## 测试

```powershell
.\tools\test.ps1                  # 全量
.\tools\test.ps1 -Filter Proxy    # 只跑名字里带 Proxy 的
.\tools\test.ps1 -NoBuild         # 改的只是测试本身,不重编
```

单元测试不碰外网、也不读写 `%APPDATA%`:假 SOCKS5 / 假 HTTP 代理在本进程里起 TcpListener,
临时设备和代理档通过反射塞进单例、用完拿掉,免得验一次就往真实清单里留垃圾。

转发那三项要一个能冻结、能掐断的对端,靠 `tools/stub_ssh.py` 在本机起假 SSH 服务端起;
需要 python + paramiko,没装就空转算过(和实机测试一个路子),不把整套测试拖成红的。

实机验证默认空转 —— 那几项要真的连一台跳板机,设了开关才跑:

```powershell
$env:TALOS_LIVE='1'; $env:TALOS_PW='<口令>'
dotnet test TalosDesk.Tests\TalosDesk.Tests.csproj --filter FullyQualifiedName~LiveProxyTests
```

口令只从环境变量读,不进代码、不进日志;不设 `TALOS_PW` 就回落到主机清单里那台机器已存的
那份(DPAPI 解开,只读不改),这样跑一次实机验证不必在命令行里带口令。

真机那边验到的是:跳板机扛整条 SSH 与 SFTP、SOCKS5 / HTTP CONNECT 各扛一条、通道空闲 1.5 秒
不僵死、`-L` 读回服务端 sshd 的横幅、`-R` 由服务端侧 `/dev/tcp` 回连到本机目标、以及链路被
冻结后心跳能不能判死。

## 打包

```powershell
.\tools\build.ps1 -NoZip       # 只刷新免安装目录(开发阶段)
.\tools\build.ps1             # 免安装目录 + 同名 zip(分发用)
.\tools\build.ps1 -Setup       # 再加一个 TalosDesk-<版本>-setup.exe
.\tools\build-single.ps1      # 单文件加固版 TalosDesk-<版本>-single.exe
```

打包前会查进程占用:程序开着会直接报“先关掉再打包”,不会留下删一半的目录。

版本号统一为 `主版本.次版本.修订号` 三段,每段 1-2 位数字,最大 `99.99.99`;例如 `1.1.0`。`1.0.100` 这类某一段超过两位数的版本号会被构建脚本拒绝。

免安装目录是真自包含发布(`dotnet publish -r win-x64 --self-contained true`):
运行时、WPF 框架程序集、`hostfxr` 连同 `TalosDesk.deps.json` 一起进目录,目标机不需要
预装 .NET 10。

早先为了免下 runtime pack,做过「框架依赖发布 + 拷本机 shared 运行时 + 把 runtimeconfig
写成 includedFrameworks + 删 deps.json」的取巧布局。那套布局的 exe 仍是框架依赖版
apphost:工作目录正好等于程序目录时(双击就是这种)宿主会判断错模式,打印一段宿主用法
就退出,外面看就是「双击没反应」;换个工作目录启动才正常。已改为真自包含,不再走
那条路。

安装包是本工程自带的迷你安装器(`tools/installer/Setup.cs`,用系统里的 .NET Framework
编译器编译),载荷 zip 拼在 exe 末尾。装到 `%LOCALAPPDATA%\Programs\TalosDesk`,建桌面与
开始菜单快捷方式,写卸载项;卸载跑安装目录里的 `uninstall.cmd`。

要出压缩单文件,用 `-SingleFile`;第一次要能访问 NuGet 拉 runtime pack,之后走本地缓存。

**单文件加固版**(`tools/build-single.ps1`):自包含单文件 + Obfuscar 改名混淆,
一个 exe 双击即用,目标机不用装 .NET。流程是测试门禁 → 编译 → 混淆 bin 里的
TalosDesk.dll → `publish --no-build` 把混淆后的 dll 打进单文件(顺序不能反)。
混淆规则在 `tools/obfuscar.xml`:只改纯逻辑命名空间(Ssh/Rdp/Terminal/Sessions/
Net/Remote/Vnc,918 个类型);UI 胶水层与 JSON 序列化类保留原名 —— BAML 按原名
引用 code-behind/x:Name/事件处理器,System.Text.Json 反射属性名读写磁盘,
这两类改名即坏。混淆映射落 `artifacts/obf-out/Mapping.txt`,排错留档不随包分发。
防护边界实话:改名抬高反编译阅读成本、单文件 bundle 抬高静态分析成本,
但不防决心破解(无反调试/防篡改/字符串加密,解包后 IL 仍可读);
要更强得上商业壳(.NET Reactor / VMProtect 一类)。单文件混淆版同样跑
`verify-t4.ps1 -Exe artifacts\single\TalosDesk.exe` 全量 44 项验收。

## 验证记录

| 项 | 方法 | 结果 |
|---|---|---|
| 窗口与布局渲染 | `tools/capture-window.ps1` 截图 | `artifacts/desk-01-terminal.png` |
| ConPTY 起 shell | 检查子进程 | 5/5 次启动均有 powershell.exe 子进程 |
| 写入链路闭环 | 写入 `echo TALOS_DESK_OK\r` | `artifacts/desk-09-write.png` 显示回显与输出 |
| 网格自适应 | 状态栏读数 | 112 × 48(1460×920 窗口) |
| 关窗回收子进程 | `CloseMainWindow()` 后查进程 | 应用与 shell 均已退出 |
| 编译 | `dotnet build` | 0 警告 0 错误 |
| 颜色与 SGR | demo 输出 16 色 / 256 色 / 真彩 / 中文 | `artifacts/desk-11-sgr.png` |
| 回滚 | 40 行输出后滚 12 行 | `artifacts/desk-12-scroll.png`,历史行颜色保留 |
| 选区文本 | 日志打印提取结果 | 首行从第 2 列起,跨 5 行,行尾空白裁掉 |
| 标签与分屏 | 两个标签 + 左右分屏 | `artifacts/desk-15-tabs2.png`,状态栏 54 × 48 |
| 模型工具闭环 | 本地假 OpenAI 服务 | `artifacts/desk-17-approval.png` / `desk-18-loop.png` |
| 免安装运行 | `DOTNET_ROOT` 指向空目录后启动 | 会话正常,`artifacts/desk-19-portable.png` |
| 安装包 | 跑 setup.exe 后核对目录/快捷方式/注册表 | 257 个文件、版本 1.0.0、卸载项齐全,`artifacts/desk-20-setup.png` |
| 卸载 | 跑 uninstall.cmd | 目录、快捷方式、注册表项全部清掉 |
| 端口转发 -L | 建规则 → 启动 → 用 TcpClient 连本机监听端口 | 读到 `SSH-2.0-OpenSSH_9.9`;点停止后该端口立即 refused |
| 端口转发 -R | 启动后在服务器侧 `bash /dev/tcp` 连监听端口 | 收到本机目标服务返回的 `TALOS-R-OK`;停止后 `ss` 无监听、连接 refused |
| 端口转发 -R 动态端口 | 监听端口填 0 | 服务端分配 37459,运行态显示的是实际端口,同样连通 |
| 端口转发 -R 失败 | 请求服务端已被占用的 22 端口 | 卡片转「启动失败」并写明原因与处置方向,按钮变「重试」,不卡在启动中 |
| 密钥登记 | 登记的私钥文件在位 / 挪走后重开页面 | 在位是绿点,缺失是红点并写明“用到它的主机会退回口令认证” |
| SFTP 列目录 | REALPATH 之后 OPENDIR + READDIR 循环 | `/root` 22 项,目录在前、大小按字节 |
| SFTP 新建目录 + 重命名 | 页内新建 → 右键重命名 | 计数 22 → 23,重命名后列表即时刷新 |
| 跳板机 | 203.0.113.27 当跳板,经 `direct-tcpip` 连它自己的 22 | exec 命令与 SFTP 都通;通道空闲 1.5 秒后再发请求仍正常 |
| SOCKS5 / HTTP 代理 | 本机起会真转发的 SOCKS5 与 HTTP CONNECT,目标 203.0.113.27:22 | SSH 完整握手并执行命令;代理侧收到的目标就是原样地址 |
| 跳板链成环 | A 经 B、B 经 A(纯数据,不建连) | 建连前就报“跳板链成环了:又回到了「乙」” |
| 单元测试 | `tools/test.ps1` | 1203 项全过,16 秒;开 `TALOS_LIVE=1` 连真机时 22 秒。其中 3 项起本机假 SSH 服务端,8 项连 203.0.113.27 |
| 会话录制 / SFTP 多选续传 / 带口令私钥 | `tools/verify-t4.ps1`:免安装版 + paramiko 假服务端(--require-key) | 44 项全过:默认开录不弹框、落盘「标题-时间.log」;「录制到指定文件…」才弹框,改名 t4-custom.log 落盘无误;状态栏明示文件名;Ctrl/Shift 多选、目录递归、多选拖拽都通;杀服务端断在 6.2MB/12MB → 重连点续传 → SHA256 逐字节一致(`artifacts/t4-verify/`) |
| 代理档页面 | 启动免安装目录里的 exe → 点「代理档」→ 新建 | 空状态文案与计数正确(`artifacts/ui-proxy-page.png`);类型切到 SOCKS5 时端口自动变 1080(`ui-proxy-socks.png`) |
| 终端查找 | `tools/shot-term-search.ps1`:开会话、echo 三行、Ctrl+F 找 hello | 计数 1/6(`artifacts/ui-term-search.png`);按两次 Enter 变 3/12,当前高亮跟着走(`ui-term-search-next.png`) |
| 转发探活 | 假 SSH 服务端 + 冻结网关(两端不报错、字节不再流动) | 心跳判定成立:3 秒后上报「心跳超时:N 秒没有收到任何数据」 |
| 断线重连 | `tools/shot-forward-reconnect.ps1`:启动 → 杀服务端 → 再拉起 | 卡片「运行中 本机:62118」→「重连中 第 2 次重连 2 秒后重试 · 目标计算机积极拒绝」→ 回到「运行中」且端口仍是 62118(`artifacts/ui-forward-reconnect-{running,reconnecting,recovered}.png`) |
| 实机 -L 过字节 | 真机 + `LocalForwardCarriesRealBytes`:本机监听端口连服务端的 22 | 读回 `SSH-2.0-OpenSSH_9.9`,不是本机编出来的字符串 |
| 实机 -R 过字节 | 真机 + `RemoteForwardReachesLocalTarget`:动态端口 + 服务端侧 `/dev/tcp` 回连本机 echo | 12 字节 `talos-r-mark` 原样带回,走另一条 exec 连接也成立 |
| 实机心跳 | 真机 + `SilentLinkIsCaughtByHeartbeat`:本机 SOCKS5 冻结(字节不再流动) | 3 秒后上报「心跳超时:N 秒没有收到任何数据」 |
| 实机断线重连 | `tools/shot-forward-live.ps1`:真机在 relay 后面,杀 relay → 再拉起 | 卡片「运行中 本机:63340」→「重连中 第 2 次重连 2 秒后重试 · 连不上 127.0.0.1:63339」→ 恢复「运行中」,同一个 63340 上重新读到 `SSH-2.0-OpenSSH_9.9`(`artifacts/ui-forward-live-{running,reconnecting,recovered}.png`) |
| AVC444v2 协商 | `rdpcheck --framerate <host> … default`(能力集 8.0 + 10.4 / `AVC_THINCLIENT`) | 服务端确认 `version=0x000A0400 flags=0x00000040`,随后全部走 `codec=AVC444v2`,统计里 `H264=N(失败 0)`、`未知命令=0`、`坏报文=0` |
| AVC444v2 离线解码 | `rdpcheck -c Release run -- --avcbench <码流目录>` | 21 块全解出(失败 0),整条 `TryDecode` **11.3ms/帧**(1472×864,Release),理论上限 88 fps。分环节:MF 解码 7.0ms、NV12→YUV444 1.0ms、YUV444→BGRA 4.3ms |
| AVC444v2 实机帧率 | `rdpcheck -c Release run -- --framerate … default`(远端画面持续变化时) | 逐秒帧数随画面变化实时波动;**解码耗时平均 11.5ms/帧 → 管线占用 3~6%**,客户端侧上限 87 fps。判定:管线有余裕,帧率受限于服务端发帧节奏,不是我们解得慢 |
| 两台物理机解码耗时对照 | 同上,分别对 192.0.2.10 与 198.51.100.59 跑 | **11.6ms vs 11.5ms,几乎完全一致** → 解码在本机进行,远端 CPU 不参与,两台机器的解码能力相同。176.59 曾出现的「占用 77%」是用 **Debug 构建**测出来的假象 |
| 噪点归因(两台物理机) | `rdpcheck --avcshot …` + `--pngstats` + `--avcmatch` | 192.0.2.10 干净(相邻差 3.36、高梯度 2.8%);198.51.100.59 噪点(11.77、26.9%),但**微软自己的 mstsc 在同一台机上也一样**(13.09、30.5%),我们与 mstsc 的逐像素相关 0.977、噪点图案相关 0.980 → 判定:176.59 的噪点是**远端内容/渲染本身**的,不是我们解码器的锅。关掉 H.264 走 CA_PROGRESSIVE 位图路径,噪点依旧(12.49) |
| 端到端延迟(跟手感) | `rdpcheck -c Release run -- --present <host> …`(鼠标持续画圆,量「发指令→画面有响应」) | 192.0.2.10 与 198.51.100.59 一致:**最小 0ms、中位 8~9ms、P90 15~16ms、最大 18ms**。参考:ToDesk/UU 那种是 30~60ms |
| 首屏是否整屏呈现 | 同上(看「第一次上屏时的覆盖率」) | 第一次上屏时覆盖 **100.0%** → 画面是**整块一次呈现**,和 mstsc 一样,不是「黑屏上东一块西一块慢慢长满」 |

## 踩过的坑

- **★ 性能数字必须用 Release 测**:`dotnet run` **默认就是 Debug**,而 Debug 下 .NET 的 JIT
  几乎不优化(不内联、不展开循环、变量全落栈)。实测同一段 YUV444→BGRA:
  Debug **24.2ms/帧**、Release **4.4ms/帧**,差 5.5 倍。
  曾用 Debug 数字得出「YUV444→BGRA 占 84% 耗时、要做脏矩形优化」,结论完全是假的 ——
  Release 下那一步只占 4.3ms,整条 `TryDecode` 11.3ms,管线占用 4%,**根本不是瓶颈**。
  现在 `rdpcheck` 的测量类工具开头会打印当前构建配置(Debug 会警告),并支持
  `--convbench` 把「分配」和「像素算术」分开计时。

- **★ 探针的判据可能对某条路径根本不适用**:H.264 整帧路径**不产生 tile**,
  而 `--present` 的覆盖率统计只订阅 `TileReceived` —— 于是量出「贴片到达 0 次、
  覆盖 0.0%」,看着像首屏残缺,其实是**判据失效**。H.264 路径下一帧就是整幅画面,
  该看 `Frame` 事件。现在探针两个都订阅,并按实际路径选分母,
  首屏覆盖率随即变成 **100%**(整屏一次呈现,和 mstsc 一致)。
  教训:看到「0」先问「这个计数器在这条路径上会被触发吗」。

- **帧率是实时指标,不能拿它当固定值判对错**:服务端按「画面有没有变」决定发不发帧,
  画面一动帧率就飙、屏幕一静就掉到个位数。判定瓶颈在谁身上要看**解码耗时占掉了多少时间**
  (累加耗时 / 窗口时长),而不是看 fps 的绝对值。
- **量帧率之前得先让远端画面真的在动**:光标移动走的是指针流,根本不产生 GFX 帧;
  实机静止桌面上量到的是「屏幕有多静」,不是「管线能跑多快」。
  可行的办法是让远端起一个不停打行的控制台(`--gfxmotion`),或按住左键在桌面拖选。

- **`CreatePipe` 偶发返回错误 5**:从受限进程环境(沙箱、安全软件钩子)里拉起时会遇到。
  现在做了 4 次退避重试。从普通桌面会话直接启动不会触发。
- **抓图抓错窗口**:`SetForegroundWindow` 会被前台锁定挡掉,必须用
  `PrintWindow(..., PW_RENDERFULLCONTENT)` 抓窗口自身内容。
- **WPF 按钮默认是浅色系统底色**:样式里不显式 `Background=Transparent`,深色界面里每个按钮都会亮一块。
- **`FrameworkElement` 不自动抢键盘焦点**:需要 `Focusable`、窗口激活时重新 `Focus()`,
  以及 `FocusManager.FocusedElement` 兜底。
- **PowerShell 脚本必须存成 UTF-8 带 BOM**:PS 5.1 会把无 BOM 的 UTF-8 当 ANSI 读,
  中文注释能把多行续行符以后的内容吃掉,编译命令静默失败。
- **IExpress 在本机用不了**:`/N` 连只含两个文件的最小包都产不出来,自解压安装器只能自己写。
- **`%~dp0` 结尾带反斜杠**:直接拼进 `rmdir /S /Q "..."` 会把引号转义掉,
  卸载时目录删不掉,要先 `%DEST:~0,-1%` 去掉尾巴。
- **UTF-8 无 BOM 的 ps1 会被 PS 5.1 按 GBK 解码**:验证脚本里写中文注释会把引号吃掉,
  报 `The string is missing the terminator`。交给 `powershell -File` 的脚本正文保持全英文,
  中文只从命令行参数传(命令行本身是 Unicode)。
- **`MenuItem.Header` 是字符串时下划线是助记符**:`id_ed25519` 会显示成 `ided25519`。
  要原样显示就 `Header = new TextBlock { Text = ... }`。
- **SftpClient 的 READDIR 用 `STATUS(SSH_FX_EOF)` 收尾**:把非 0 的 STATUS 一律当错误抛,
  列目录会在最后一批炸「文件结束」。读目录要允许 STATUS 原样返回,由调用方判断。
- **`REALPATH` 回来的是绝对路径**:再和入参 `.` 拼一次就成了 `.//root`,服务端直接 No such file。
- **owned 对话框(MessageBox、文件选择器)不在 UIA 根节点下**:`RootElement.Children` 里找不到,
  得用 Win32 `EnumWindows` 拿 HWND 再 `AutomationElement.FromHandle`。
- **`NetworkStream.ReadTimeout = 0` 会直接抛**:它只认 `Timeout.Infinite(-1)` 或正数。
  握手时挂上去、握手结束想"撤掉超时"的正确写法是 `Timeout.Infinite`,写 0 会让走代理的
  连接在握手刚成功那一刻失败。调用方用 `TimeSpan.Zero` 表示"不设超时",得自己翻译过来。
- **通道泵不能"没数据就收工"**:下行泵原本等 250ms 没数据就 `return`,线程一走就没人再
  从队列取字节、也不补窗口,长连接只要空闲一次就永久僵住(跳板机上表现为"连上就卡死")。
  空转的正确写法是继续等,只有通道真关了才退出。
- **`SendKeys` 打的字会进输入法**:验证终端时用 SendKeys 发 `echo hello`,屏幕上是中文候选
  词("合理""荷兰"之类)。按键是键盘事件、绕不过输入法;要往终端或输入框里塞文本就走剪贴板
  (`Set-Clipboard` + `^v`),Ctrl 组合键不会被输入法改写。
- **找按钮不能只认 ControlType.Button**:顶栏那几个视图标签把文字包在 `StackPanel` 里,
  UIA 树上是 `Text` 而不是 `Button`。按 Name 找元素再点它的矩形中心,一样能点中真正的按钮。
- **PS 5.1 的 `ConvertTo-Json` 会把单元素数组写成裸对象**:`@($x) | ConvertTo-Json` 出的是
  `{...}` 而不是 `[{...}]`,`JsonSerializer.Deserialize<List<T>>` 直接抛,而加载路径把异常
  catch 掉只往日志写一行 —— 界面上看到的是「还没有规则」,UIA 脚本报的是 `not found: 启动`,
  离真正的原因隔了两层。造这种种子文件要自己拼 `[` `]`,别指望 `ConvertTo-Json` 保留数组形状。
- **转发页点「启动」即使设备挂了 KeyPath 也会问口令**:`StartForward` 只看
  `DeviceStore.ReadPassword` 回来是不是空,不认认证方式。UI 演练要么去驱动那个模态框,
  要么自己造 DPAPI 密文写进 `devices.json` —— `ProtectedData.Protect(bytes, $null, 'CurrentUser')`
  和 `SecretProtector.Protect` 是可以互通的,DPAPI 的 description 只做提示,不进密钥派生。
- **真机不能"顺手杀一下"来验重连**:总不能为了看卡片变色去重启对方的 sshd。把真机挡在一个
  本机 relay 后面,杀 relay 就是一次真实断线(客户端收 RST、服务端收断开),而链路另一头
  始终是真 sshd —— 重连要真的重新握手、重新认证、重新要转发,不是对着假服务端自说自话。
  它测的是"连接真断了";"链路静默、字节不流动"那种半死状态得另造(冻结网关 / 冻结代理),
  两者不能互相代替。
- **Media Foundation 的 H.264 解码器默认会攒够约 25 帧才吐第一帧**:不配
  `CODECAPI_AVLowLatencyMode`(`{9C27891A-ED7A-40E1-88E8-B22727A024EE}`,`VT_UI4` 值 1,
  设在 `IMFTransform.GetAttributes()` 上)的话,前面二十几块全解不出画面,
  症状是「解码器暂时没有可用的画面」。配成低延迟后 43 块全出。
- **每帧重新分配 YUV444 平面缓冲会被 GC 打死**:2560×1440 的 Y/U/V 三个平面合计 10.5MB,
  30fps 就是 300MB/s 的垃圾,Gen0 GC 连续触发。平面缓冲改成跨帧复用之后没有了。
- **YUV444→BGRA 别用浮点**:2560×1440 每帧 368 万像素,`yy + 1.5748 * vv` 配 `Math.Clamp`
  要 24.9ms/帧。换成 16.16 定点查表(`rTable` / `gTableU` / `gTableV` / `bTable`,
  按原始色度值直接索引)之后降到 12ms/帧,浮点运算全部消失。
- **TLS 1.3 的 Derive-Secret 里 `""` 是「空转录」而不是「空上下文」**:RFC 8446 写成
  `Derive-Secret(., "derived", "")`,上下文实际是 `Hash("")`(SHA256 是 e3b0c442… 那个
  32 字节常量)。传零长度上下文会算出另一把钥匙,症状只有「服务端握手记录解不开」——
  和「共享密钥算错」「密钥长度取错」长得一模一样。REALITY 的 6 条节点曾全卡在这里,
  最后靠「本地起一个 Go TLS 服务端,让它把握手交通密钥写进 keylog,两边逐字节对账」定位。
- **ML-KEM 解封装失败不会报错**:FIPS 203 规定密文非法时走「隐式拒绝」,照样吐一个
  (由密文哈希算出的)伪随机密钥。于是实现不一致的表现永远是「记录解不开」。判断办法只有
  交叉验算:同一个 ek 让 Go 的 `crypto/mlkem` 封装、我方解封装,两侧密钥逐字节比。
  顺带:Go 的 `Encapsulate()` 返回 **(共享密钥, 密文)**,顺序和别的实现相反。
- **.NET 10 的 `MLKem` 绑在系统 CNG 上**:Windows 10 / Server 2022 直接
  `PlatformNotSupportedException`。用随机字节冒充公钥能过长度检查,但过不了 FIPS 203 的
  模数检查 —— Go 写的 REALITY 服务端回 `illegal_parameter`,而 BoringSSL 的伪装站点
  直接忽略那个混合组、照样回 ServerHello,两端表现相反。纯托管的 BouncyCastle 哪台机器都一样。
- **TLS 1.3 的 ECDSA 签名是 ASN.1 DER,而 .NET 的 `ECDsa.VerifyData` 默认按 IEEE P1363
  (r‖s 定长拼接)解**:不显式传 `DSASignatureFormat.Rfc3279DerSequence`,P-256 证书的
  CertificateVerify 永远验不过,报错只有一句「签名校验失败」,看不出是格式问题。
  这个坑只在 ECDSA 证书上出现 —— REALITY 那些站点的证书是 RSA,所以一直没暴露;
  换到自签 ECDSA 的 hysteria2 节点才露头。SSH 那边恰好相反(签名就是 r‖s),两处不能照抄。
- **Clash 的 `fingerprint` 与 hysteria2 的 `pinSHA256` 是同一个值**:叶子证书 **DER 字节**
  的 SHA-256(openssl x509 -fingerprint -sha256),不是公钥指纹。两条订阅里的 hy2 节点
  全都带 `fingerprint`,以前没解析它,于是「证书链不受信任」成了所有 hy2 节点的共同结局 ——
  以为要等用户补 `insecure`,其实是现成的指纹没用上。语义上两套参考实现不一样:
  hysteria 把 pin 叠加在 `InsecureSkipVerify` 上(必须同时写 insecure=1),mihomo 的
  `fingerprint` 则是「叶子证书命中即放行、不做额外校验」。订阅主要是 Clash 格式,这里取后者:
  pin 命中就不再查 CA 链,安全性不降(钉扎比 CA 链更强)。
- **对端 key update 可能只换载荷密钥、不换包头保护密钥**:RFC 9001 §6 写的是
  `quic ku` 重派 secret 之后 key/iv/hp 三件套一起换,真机上的 Hysteria2 节点却不是 ——
  它换相位的包用旧 `hp` 解掩码能**精确解出期望的下一个包号**,而载荷只有用
  `ku(secret)` 的 key/iv 才解得开。只按标准实现去试,对端一换密钥就再也读不出一个包:
  症状是「正文读到几十 KB 后彻底停住,直到读超时」,而错误消息只会说「AEAD 校验失败」。
  定位靠把两个假设拆开:先只解包头保护(HP 只用 hp 钥,与密文切片无关)看包号能不能
  对上期望值,再接上「AEAD 用新钥 / HP 用旧钥」的混合组合 —— 一命中就定案。
  修法是把候选列成矩阵(标准 / 仅载荷)让包自己选,发送侧跟着对端的选择走。
- **握手层的在途包要在第一个 1-RTT 包到达时作废**:服务端握手完成后几乎不再回
  Initial/Handshake 空间的 ACK,而我们的定时器不知道这件事,到点重传几次就把一条
  活着的连接判死 —— 真机上表现成「读到一半连接关闭:包 6 重传 5 次仍未确认」。
- **重传次数不是判死的理由**:按 RFC 9002 §6.2,丢包就该按 PTO 退避一直重;判死应该看
  「对端是不是彻底没声音」(RFC 9000 §10.1 的 idle timeout)。旧实现 5 次重传就 `Fail`,
  把一次短暂丢包直接变成硬错误(「认证没有回音」),改成「还有在途包且连续 30 秒
  没有任何数据报进来」才判死之后,GET 40/40、HEAD 40/40。
- **`AesGcm` / `Aes` 的实例方法不是线程安全的**:发送侧有三路并发(接收线程回 ACK、
  定时器重传、用户写数据),共用一个 `Aes` 实例算包头保护、再共用一块 `_mask` 缓冲时,
  掩码会被踩成随机值 —— 对端解不开就丢包,而「相位位」被掩码盖着,解错还会让对端
  以为我们在做 key update。现在加锁并改用一次性 `EncryptEcb`(自带输出缓冲),
  同一把密钥的加解密与掩码计算互斥。

## 许可

Apache License 2.0,全文见 [LICENSE](LICENSE);版权与第三方声明见 [NOTICE](NOTICE)。
Copyright 2026 送你一朵小红花。

- 可以自由使用、修改、再分发,包括闭源商用与收费分发。
- 再分发时附一份 LICENSE 副本;改过的文件要标注改动(Apache-2.0 §4)。
- 专利授权随许可一并给出(Apache-2.0 §3);不提供担保。
- 第三方组件(BouncyCastle、PdfPig、CsWin32 等)按各自 MIT / Apache-2.0 使用,
  清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
