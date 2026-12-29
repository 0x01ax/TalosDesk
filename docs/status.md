# 完成度与缺口

界面上有入口的,页面里如实写了「未实现」的,都在这里列明;不拿假数据充数。

## 功能缺口

主流程没有未实现的入口。代码片段与独立笔记已落地(工作区「代码片段」「笔记」两页,
存 `%APPDATA%\TalosDesk\notes.json`:片段可一键发送到当前终端或复制,笔记只存标题与正文、不绑主机,
均支持筛选与增删改);下列「只做了一层」与「协议层明确不支持」是当前如实边界。

## 只做了一层

- 代理:串口以外都走同一条连路,RDP / VNC / Telnet 已接入;串口是一根物理线,
  没有「连路」这回事
- RDP 静态虚拟通道:通道地基(分块/重组 + CS_NET 声明)已立起来,drdynvc 上的自适应分辨率与
  MS-RDPEGFX(AVC420 / AVC444)已通。对外能力现状:
  · cliprdr(剪贴板):文本、位图(CF_DIB)、HTML 片段双向已通;剪贴板文件双向已通,支持
    目录递归取回、取回进度上报,以及断线/退出后的临时目录清理。拖拽传输还没做。
  · rdpdr(设备重定向):走完门票握手后宣告本地磁盘(固定盘 + 已就绪的可移动盘/U 盘,未就绪的跳过),
    IRP 落地由 RdpRdpdrDrive 转发到本机磁盘;
    默认只读(任何 WRITE/SET 一律回 STATUS_MEDIA_WRITE_PROTECTED),设备对话框里开了可写才允许写;
    设备宣告默认关闭,以免默认把本地盘暴露给远端。
  · rdpdr 串口重定向(MS-RDPESP):设备对话框列出本机串口可点选(也可手填,如 COM3)即随磁盘一起宣告一台串口设备,
    启用时能力应答的 extraFlags1 置 ENABLE_ASYNCIO;CREATE/CLOSE/READ/WRITE/DEVICE_CONTROL
    全接到本机串口。READ 按 SERIAL_TIMEOUTS 挂起等数据(超时回 STATUS_TIMEOUT,取消回
    STATUS_CANCELLED),WAIT_ON_MASK 轮询 RXCHAR/CTS/DSR/RLSD/BREAK 变化,SET_WAIT_MASK 停掉
    挂起的等待;CLOSE 先取消并等挂起请求再关口。已在 Windows 服务端真机复验设备宣告与接收
    (S1:rdpdr 1.13 握手后本端宣告 1 台 COM1,服务端接收设备 id 1 status 0x00000000);双向全字节、
    256KB 大块、参数切换、打开失败、服务端禁用策略与关闭释放(S2–S5、S7–S9)需在服务端打开/操作
    重定向串口,本机仅 COM1 且无本地回环对端、服务端无远程执行通道(DCOM 拒绝访问、WinRM 未启用、
    SMB 管理共享拒绝),这些场景尚未真机复验。
  · rdpsnd(声音重定向,MS-RDPEA):按服务端格式表筛出本端能播的 16bit PCM(1-2 声道,8k~96kHz)
    回给服务端;支持 TRAINING 回显、WAVE_INFO+续片(前 4 字节替换占位)、WAVE2,播完回两条
    WAVECONFIRM(第二条带耗时与延迟推进的时间戳,按 65535 取模),积压超限只丢不播但照常确认。
    Windows 走 winmm waveOut,Linux 走 paplay(优先)或 aplay。默认关闭,在设备对话框里开。
  · 连接取消:建连阶段(DNS/TCP、代理握手、X.224、TLS、CredSSP、MCS)支持 CancellationToken,
    窗格销毁/重连会取消在建任务;诊断落盘(TALOSDESK_RDP_DUMP)失败只记日志,不影响会话。
  · 服务端证书:首次连接按 TOFU 记录 SHA-256 指纹到 `%APPDATA%\TalosDesk\rdp_certs.json`
    (与 SSH 的 known_hosts 分开存);之后一致放行,指纹变化时弹确认框,人工核对确认后才替换记录,
    拒绝或无法确认即断开;显式指定 expectedFingerprint 时严格比对且不落本地记录。
  · 域账户:登录名支持 `DOMAIN\user`(拆出域写进 CredSSP 与 Client Info)与 `user@domain`
    (按 UPN 原样作用户名、域留空);本地账户域为空。
  · 凭据错误识别:CredSSP 收尾 TSRequest 的 errorCode 与 NTSTATUS / SEC_E 翻成中文原因
    (密码错误、账户锁定、禁用、密码过期、要求先改密等);服务端验证后直接断开时给
    「NLA 身份验证失败」提示,不再只报笼统的「提前关闭」。
  · 断开原因:慢路径 Set Error Info(0x2F)按 ERRINFO 码翻译成中文原因(含 0x0 未给原因),
    Shutdown Request 报「服务端正在关机或重启」并按 ERRINFO 0x19 记录,不再只记日志。
  · 断开与重连:主动关闭(关标签页/退出程序)先发 T.125 Disconnect Provider Ultimatum 再关连接;
    服务端 Set Error Info 主动断开(被别处登录挤下线 0x5、注销、空闲超时、关机等)与正常退出
    不再自动重连,只留手动「重新连接」;只有非服务端告知的异常断线才按 1s/2s/4s 最多重连 3 次,
    连接稳定 20 秒才清零计数;重连前先释放旧会话,回调按会话身份过滤,避免同账户双连接互踢;
    会话断开即释放键盘托管(已断开的窗格被点击/聚焦不再接管本地键盘),重连成功且焦点仍在
    窗格时自动补挂。
  · FastPath 更新支持分片(FIRST/NEXT/LAST)重组与压缩更新丢弃保护;键盘补齐大写字母 keysym、
    小键盘数字/导航键与 KP_Enter,并支持 Pause(E1 前缀,慢路径 Extended1 0x0200 / FastPath eventFlags 0x04);
    SendText 覆盖控制字符。鼠标补齐横向滚轮(HWheel 0x0400 + 9 位补码,竖向与横向余量分开累计;
    窗格把触控板 X 分量与 Shift+竖向转成横向);建连后按本机锁键状态发送初始 FastPath SyncEvent。
  · 性能标志:Client Info 的 performanceFlags 默认 0(保留壁纸/主题/动画);设备对话框勾选
    「省带宽(禁用壁纸/主题/动画)」时传 0x0000000F(禁壁纸/整窗拖拽/菜单动画/主题)。
  · 调色板更新(TS_UPDATE_PALETTE,慢路径与 FastPath Palette 载荷相同)解成 256 项 BGRA;
    8bpp 索引位图(未压缩与交错 RLE)按当前调色板查色贴图。当前会话仍按 32bpp 协商,
    正常不会收到 8bpp 位图。尚未真机复验:环境里唯一可达的 Windows 服务端按 32bpp
    协商不会下发 8bpp/调色板位图,触发需改色深协商,暂未为此改产品代码。
  · RDP 6.0 平面位图(慢路径 32bpp 压缩位图与 GFX PLANAR):ARGB/AYCoCg(CLL 1~7 色度
    左移并作有符号扩展)、原始平面与 RLE 平面、色度二次采样(CS,Co/Cg 半尺寸平面
    2x2 最近邻展开,奇数尺寸向上取整)均已解码;alpha 平面丢弃当作不透明。已在一台
    Windows 服务端真机复验:GFX 关闭走慢路径时下发的贴片全部是 32bpp 64x64 压缩平面,
    FormatHeader 全是 0x10(ARGB+RLE+有 alpha 平面),独立调用解码器 1346/1346 成功且
    消费字节等于码流长度(省带宽 performanceFlags=0xF 对照 576/576 同样通过),截图正常;
    该服务端未下发 CS 或 CLL>1 贴片,这两类仍只有单测覆盖。详见 docs/verification.md。
  · RDP-UDP 传输(MS-RDPEMT + MS-RDPEUDP 版本 1/2):握手协商 CS/SC_MULTITRANSPORT(能力位 0x201),
    在可靠的 UDP(仅 UDPFECR,V1/V2)上跑 TLS 并按主连接证书指纹校验,走 Create Request/Response;
    收到 Soft-Sync Request 后把 drdynvc 出站切到隧道(仅服务端也声明 0x200 时回 S_OK、数据改走
    Tunnel Data;未声明则维持 TCP)。默认关闭,需在设备对话框勾「RDP-UDP 传输」或显式调用
    RdpClient.Connect(..., udpTransport: true);只在主连接为 TLS 直连(无代理/跳板机)、服务端声明
    UDPFECR 且回扩展客户端数据时启用;不满足条件或隧道建不起来回 E_ABORT 继续走 TCP,隧道就绪后
    再断则结束会话。已在一台 Windows 服务端真机复验(SC multitransport=0x201,UDP 版本 2/MTU 1232,
    TLS 1.2):完整握手链含 Soft-Sync 切隧道、UDP 流量佐证、Soft-Sync 后缩放布局落地、UDP 不可达
    回 E_ABORT 继续 TCP 与关闭开关的对照均通过;阻断 UDP 后该服务端约 9.5 秒先行 RST 断开会话,
    客户端 peer timeout(65 秒)与隧道中断结束会话的分支未直接触发。同时修掉缩放布局在通道未就绪
    或服务端吞掉首条布局请求时丢失的问题(先记目标等能力集到达补发,2 秒未确认重发最多 2 次)。
    详见 docs/verification.md。
  · 多显示器扩展(MS-RDPBCGR CS_MONITOR + MS-RDPEDISP):设备对话框勾「多显示器」后,连接时
    把窗格桌面并排拆成两台等宽虚拟显示器(每台宽高夹成 200..8192 的偶数,总桌面仍与窗格一致),
    仅当服务端在 RDP_NEG_RSP 声明支持扩展客户端数据(0x01)时才随 GCC userData 发 CS_MONITOR
    (key 0xC005),否则记日志回退单显示器;改尺寸时发多屏显示器布局 PDU,若服务端 CAPS 明确
    只支持 maxNumMonitors<2 则后续退回单屏布局并记一次日志。已在一台 Windows 服务端
    真机复验:CS_MONITOR 两台 512x768 宣告被服务端接受,DisplayControl 能力集显示器数 16/
    区域 8192x8192,Resize(900,600) 发出 96 字节多显示器并排布局 PDU 且服务端确认帧尺寸
    变 900x600(GFX 31 帧解出 31,截图左右两屏);第二次回切 Resize(1024,768) 前服务端以
    0x00000005 挤下线未验,单显示回退分支未在真机触发。详见 docs/verification.md。
  测试:RdpClient 已按职责拆成 partial(core / Graphics / Channels / Clipboard / Rdpdr / Tunnel),
  新增 RdpRdpsndTests、RdpFastPathTests、RdpKeymapTests、RdpConnectionCancelTests(rdpsnd 应答逐字节校验、
  FastPath 分片重组与压缩丢弃、键盘扫描码与扩展位、建连取消),以及 RdpCredentialsTests、
  RdpCertificateVerifierTests、RdpErrorInfoTests、RdpUdpTests(用户名拆分、证书 TOFU、Set Error Info /
  Shutdown / CredSSP 错误翻译;UDP 头 / SYN / ACK 向量 / 隧道 PDU / Multitransport 与 CS/SC_MULTITRANSPORT
  逐字节),以及 RdpSerialRedirTests(COMMPROP/SERIAL_STATUS/串口 IOCTL 逐字节,CREATE、READ 超时与取消、
  WAIT_ON_MASK、CLOSE 五零字节与 ENABLE_ASYNCIO 位),以及 RdpMultiMonitorTests(双屏切分、
  单/多屏 MS-RDPEDISP 布局逐字节、CS_MONITOR 闭区间坐标与 GCC 块摆放),以及 RdpPaletteUpdateTests
  (调色板更新 RGB→BGRA 与异常载荷、8bpp 未压缩/交错 RLE 按调色板贴图),以及 RdpBitmapDecodeTests /
  RdpGfxPlanarTests 的 RDP 6.0 平面解码用例(AYCoCg CLL 色度左移与符号扩展、色度二次采样
  原始平面/奇数尺寸/RLE 半尺寸平面)。全量单测 2496 通过 /
  17 跳过 / 0 失败(共 2513 项),跳过的 17 项是实机与外网用例,需要真机环境才跑。
  设备对话框的 RDP 会话选项:剪贴板、盘符映射、盘符可写、声音重定向、跳过 NLA、RDP-UDP 传输、串口重定向(带本机串口枚举)、多显示器、省带宽(禁用壁纸/主题/动画)、连接超时(秒)。
- SFTP:已支持改权限(右键「修改权限」,八进制 0000-7777,走 SETSTAT 只带权限位,符号链接拒绝)与
  远端文本编辑(右键「编辑文本」,UTF-8,超过 64 KiB 只读不改以免截断丢内容,写回上限 1 MiB,
  符号链接与目录不提供文本编辑);独立 SFTP 页与终端会话的底部文件面板都可用
- 监控:只能采 SSH 设备且需要已存口令;RDP / VNC / 串口没有采集项,如实写「采不到」
- 密钥:登记路径与指纹外,支持「先试登录」(密钥页对选中设备只拿这把私钥走握手+公钥认证,
  不回落口令、不开 shell、不探 ssh-agent;结果区分服务端接受 / 拒绝 / 未宣告公钥 / 免认证 / 网络或密钥错误)
- 端口转发:终端 SSH 会话与转发链路都有探活(设置「终端探活间隔」秒,默认 30,填 0 关闭;
  连续无回包按心跳判死并断开);重连次数与退避上限可在设置里配(默认 10 次 / 30 秒,范围 1-50 次、
  5-300 秒),用满仍失败就停下等人点「重试」,不做无限重试;`-R` 重连后服务端重新分配的端口会同步回规则
- 终端:查找默认不分大小写的固定子串,查找条可切「正则」「跨行」(正则写错或超时按无命中处理,不崩界面)
- 设置:界面外观(配色主题、界面语言、界面字号、终端配色与自定义前景/背景色、终端字体字号)、快捷键(逐项录制与恢复默认)、模型(厂商/接口/密钥/模型等)、连接与重试(转发重连次数、退避上限、终端探活间隔,保存后对新连接生效)已可配

## TalosLink 远程协助

当前 v3 连接路径、自动档和外网部署见 [TalosLink 远程协助](taloslink.md)。下文保留早期视频链路的设计和测量记录。

1.2.1 起 TalosLink 控制端画面升级为协议 v2(TLK2 固定帧头 + 能力协商), 视频链路现状:

- 编码: 有运动时走 H.264, 静止或编码不可用时回落无损 BGRA; 静止画面跳过发送。
  每帧带流世代与序号, 切编码、改分辨率、改码率都会进入新世代, 新世代必从完整 BGRA
  或 IDR+SPS+PPS 开始; 接收端校验世代/序号/首帧参数, 不符即断开。
  发送窗口最多 2 幅在途, 只有解码确认才释放信用(呈现确认单独计数)。
- 自适应: TalosPacer 按分数截止时间限速; TalosRateController 档位 120/90/60/30,
  连续 2 窗超预算或拥塞降档, 连续 3 窗低于 0.7 预算升档; 最低档仍拥塞时发送端每 2 窗
  降码率 20%(下限 8 Mbps), 连续 3 窗有余量每次 +2 Mbps(上限 80 Mbps), 初始 24 Mbps。
  MFT/FFmpeg 编码器不可用、编码失败或远端解码失败时回退无损链路并在状态里写明原因。
- Windows: 受控端优先 DXGI Desktop Duplication, 不可用回退 GDI DIBSection;
  非 RDP 会话下 DXGI 失败每 300 帧重试探测。持久 Media Foundation 编解码会话(异步 MFT);
  NV12 转换(TalosYuv)走 SSE2/SSSE3 向量化, 直接写入 MFT 持久输入缓冲, 每帧省去一次
  紧凑 NV12 中转复制(1080p 约 3.1 MB); 仍是 CPU 转换, 不是 GPU 零拷贝。宽度不足 8 的
  尾列走标量, 有与标量参考逐字节一致的用例及非法输入后持久会话仍可使用的编解码回归。
- Linux: 受控端 X11 共享内存捕获(XShmGetImage, 回退 XGetImage); 编码只用系统 FFmpeg 的
  libavcodec(openh264), 解码用系统 libavcodec 软解, 不捆绑也不自动安装依赖; NV12 的 UV
  拆分/交错走 SSE2。系统没有 FFmpeg 运行库时回到无损 BGRA。
- 观看端呈现: TalosLink 走 RequestAnimationFrame + TalosPresentationClock 按 120Hz 限速, 不再走 RDP 的固定帧定时器。
- 诊断: 有界阶段采样(capture / conversion / encoding / send / decoding / receive-copy 的
  P50/P95/P99), 独立画面计数, 不把刷新请求或 InvalidateVisual 计成上屏帧。

实测结论(如实, 1920x1080, 120s, Windows 192.168.176.59 受控 → Linux 192.168.180.50 观看,
Windows 靶机经 RDP 会话操作):

- **1080p120 未达标**(探针 sustained1080p120=false, 独立画面 fps 19.2, 窗口最小 17.3)。
- 瓶颈是捕获: RDP 会话下 DXGI 不可用, 捕获后端为 GDI DIBSection, capture P50 32.6ms/
  P95 63.1ms; 单帧 8.3ms 的 120Hz 预算在捕获一步就超了。
- 编码 P50 14.5ms / P95 18.4ms(P99 23.5ms), encoderBackend 报告为 Media Foundation 硬件 MFT;
  自适应帧率首窗 120 之后 90→60→30, 全程稳定在 30。服务端 Sent 3004 帧 / 121.1s(约 24.8fps),
  96.2 MB(目标码率 8 Mbps); 客户端解码 P50 6.9ms / P95 10.0ms, 接收 25.0fps, 帧间隔 P50 33.4ms,
  首帧 1.26s, 标记失效帧 689/2998(约 23%, 每个窗口的独立画面仍只认 32 位标记校验通过的帧),
  duplicate 0; 服务端 CPU 64.7%(单核当量)、客户端 28.5%; noDisconnect / upgrade / downgrade /
  pinnedTls 均通过, 无意外输入。
- 本机(开发机 i5-12400F / GT 730 / 16GB)基准: NV12 转换向量化后 P50 从 3.04ms 降到约 1ms;
  进程内 timeBeginPeriod(1) 后 1ms 轮询/定时真正落到 1ms(默认 15.6ms 粒度), 编码 P50 从约 27ms
  降到 18~19.5ms; 跨机实测编码 P50 20.8→14.5ms, 解码 P50 7.9→6.9ms, 服务端 CPU 79.6%→64.7%。
- 未验证/限制: 只在经 RDP 会话的 Windows 靶机上测过(没有物理控制台 DXGI 路径的真机数据);
  没有支持硬件编码的显卡真机数据; 观看端上屏只在探针的像素读取层验证, 未验证真实显示器 120Hz 输出
  (physical120HzVerified=false)。1080p120 仍为设计目标而非承诺。

### PiuLink 技术研究与后续方向

对照 [PiuLink GPLv3 串流引擎](https://github.com/ATIpiu/PiuLink-Community/tree/main/engines/rust)
的公开实现进行技术研究, 没有复制、链接或分发其源码。该仓库并非统一宽松许可证:
引擎为 GPLv3, 自有独立组件为带额外限制的 PolyForm Noncommercial; 不能直接并入本项目 Apache-2.0 代码。

- 捕获与编码: `host/src/dxgi_sdr/capture.rs` 支持 DXGI/WGC 纹理捕获;
  `gpu.rs` 用 GPU shader 色彩转换, `nvenc.rs` 注册编码纹理并设置 ultra-low-latency、
  零 lookahead/零重排序。TalosLink 目前的 DXGI staging→CPU BGRA→NV12→MFT 路径仍有回读,
  下一阶段重点应是 D3D11 纹理→GPU NV12→硬编, 而不是只把调度频率改成 120。
- 观看端: `integration/windows-player/src/d3d_video.rs` 保留 NV12/P010 GPU 帧及生命周期令牌,
  避免 CPU 回读并防止呈现时解码纹理被覆盖。TalosLink 目前使用 CPU 解码像素和 Avalonia
  WriteableBitmap, GPU 呈现需要单独的平台接口及资源释放、重连、尺寸变化验证。
- 丢帧: `host/src/capture_queue.rs` 在丢弃编码访问单元后等待关键帧, 不能直接跳过 P 帧后
  继续解码。TalosLink 已在编码前替换旧采集帧, 已编码帧通过两幅信用窗口保序发送; 后续改为
  异步硬编或媒体数据报时必须维持参考帧依赖, 不能直接对 H.264 码流套用 DropOldest。
- 当前落地: MFT 输入缓冲直写已通过 28 项视频回归。开发机短时基准编码 P50 9.91→9.69ms,
  P95 11.66→11.82ms, 差异很小且尾延迟未改善, 只确认复制消减, 不作为显著吞吐提升证据。
  上述跨机 run8 数据采集在此项修改前; 修改后未重新进行跨机持续吞吐测试。
- GPU 全链路、WGC 备用采集及真正 120Hz 上屏均未实现/未验收; 必须有物理控制台、支持硬编的
  显卡和 120Hz 显示器才能验证, 不能以 RDP 会话下 GDI 的结果外推达标。

### 发布门禁回归

Linux CI 的终端菜单线程异常已确定性复现: 工作区焦点测试在后台线程构造 TabGroup,
首次解析共享 LineBrush 后, 终端菜单在 UI 线程渲染访问了错误线程所属的画刷。
四项工作区焦点测试现统一派发至 AvaloniaUi.Run, 保留原断言并增加工作区→菜单连续回归;
修复后 Linux 靶机重复 60 轮均通过。此修复仅改变测试, 不改变发行包的产品代码。

## 协议层明确不支持

- RDP 的 RDSTLS / RDS-AAD 认证(纯 TLS 的 RDP 不受影响)
- RDP CredSSP 仅为裸 NTLMv2:不支持 Kerberos、完整 SPNEGO MIC 与智能卡
- RDP FastPath 压缩更新只丢弃不解压(能力协商 compressionTypes=0;服务端若无视仍发压缩更新,
  丢弃并限频记日志,画面不误解码。10s 拖动实测四组会话丢弃累计均 0,服务端遵守协商;慢路径
  流量约为 GFX 的 12.5 倍(333.5KB vs 26.6KB),但 10s 绝对量仅 0.3~0.4MB,首帧约 2.1s vs
  1.9s,暂不做 RDP8 bulk 解压)
- RDP FastPath Orders(0x0)更新只记日志不渲染
- RDP 巨型协议项未做:打印机、智能卡、USB、摄像头重定向;RC4 标准安全层;
  RD Gateway;RemoteApp(RAIL)
- RDP-UDP 传输只实现可靠 UDP(MS-RDPEUDP 版本 1/2 的 UDPFECR),没有尽力而为 UDPFECL
  与版本 3;经代理/跳板机不启用;已在 Windows 服务端真机复验(含 Soft-Sync 切隧道与 UDP 不可达
  回退 TCP;阻断 UDP 后服务端先于客户端 peer timeout 断开,该分支未直接触发)
- 串口重定向只支持单台串口(设备对话框列出本机串口可点选,也可手填);不支持 DTR/DSR、DCD 握手与 ERROR_ABORT /
  BREAK_CHAR / XOFF_CONTINUE(回 STATUS_NOT_SUPPORTED);串口队列固定上限 4096;
  仅 S1(设备宣告与被服务端接收)已在真机复验,收发、参数切换、打开失败与关闭释放待补齐环境后复验
- 多显示器扩展只做逻辑并排切分:固定宣告两台显示器,窗格内 1:1 显示整幅虚拟桌面,不能把每台
  显示器拖到独立窗口或对应到本机物理屏;不逐屏声明不同 DPI/方向;服务端不声明扩展客户端数据时
  不启用;已在一台 Windows 服务端真机复验(两台宣告与 900x600 多屏布局确认通过,回切与
  单显示回退未验)
- 8bpp 位图只按最近一次调色板更新查色,不做调色板缓存;调色板缺项时按黑贴图;当前会话按 32bpp
  协商,正常不会走这条路径;环境里唯一可达的 Windows 服务端按 32bpp 协商不会下发 8bpp,
  尚未真机复验
- rdpsnd 只播未压缩 16bit PCM(1-2 声道),ADPCM/GSM/AAC 等编码协商阶段即筛掉;
  不做远端音量/音质控制(SETVOLUME/SETPITCH 读掉忽略),不加密、不走 UDP

## RDP 诊断与逃生开关(探针遗留,产品默认全关)

以下开关只用于 A/B 对照与排障,产品路径不设;`RdpDiagnostics` 里的布尔探针默认全为 false
(由 `RdpDiagnosticsTests` 钉住;`ClipOfferDropEffect` 是既定行为,默认 true):

- `TALOS_GFX_OFF=1`:不声明/不接受 MS-RDPEGFX,退回 RDPEGDI 位图慢路径
- `TALOS_GFX_NO_AVC=1`:默认 GFX 能力集置 AVC_DISABLED(10.4 档 0x20),让服务端走
  CA_PROGRESSIVE 位图;默认不设,10.4 档置 AVC_THINCLIENT(0x40) 优先 H.264(AVC444v2)
- `TALOS_RDP_NO_HEAL=1`:关闭「画面更新后静止按脏区补发重绘请求」的自愈刷新(`RdpIdleHealPolicy`)
- `TALOS_GFX_TRACE=1` / `TALOS_GFX_NOACK=1`:打印 GFX 入站命令与回执 / 不回 FRAME_ACKNOWLEDGE
- `TALOS_INPUT_FLAGS` / `TALOS_CS_EARLY_FLAGS` / `TALOS_CS_MT_FLAGS` / `TALOS_CS_VERSION`(十六进制)/
  `TALOS_FP_LEN=excl`:输入标志、早能力位、CS_MULTITRANSPORT 能力位、客户端版本号与 FastPath
  长度口径的单变量覆盖
- `RDP_TAP=1`:裸流 TLS 记录旁路打印;`TALOSDESK_RDP_DUMP=<路径>`:原始位图码流落盘
  (初始化与写入均 try/catch,失败只记日志,不影响会话)
- `TALOS_DUMP_MCS=1`:把 MCS Connect Response 以十六进制打进日志(核对服务端多传输与虚拟通道声明时用)

## Linux 桌面版

可用:主窗口与设置窗口、本机终端(POSIX PTY + 登录 shell)、SSH / SFTP / Telnet / 串口 / VNC /
RDP(含 H.264 的 AVC420 / AVC444)、隧道与代理、主机清单、监控、助手面板。数据目录
`$XDG_DATA_HOME/TalosDesk`(缺省 `~/.local/share/TalosDesk`),口令与接口密钥用本机
AES-256-GCM 密钥保护。

Linux 平台能力与边界(与 Windows 实现路径不同,限制如实列明):

- RDP H.264 解码:动态加载系统 FFmpeg 的 libavcodec / libavutil(运行时按 soname 探测,
  不捆绑也不在编译期依赖),软解按 `threads=1` 控延迟;AVC420 一次性解码与 AVC444 常驻会话都接通。
  系统没装 FFmpeg 运行库时后端不可用,协议层自动不宣告 AVC,走非 H264 渲染
- 系统网络写操作:路由与网卡启停走 `ip`,静态地址 / DHCP / DNS 走 `nmcli`
  (需要 NetworkManager),统一经 `pkexec` 一次性提权(需要 polkit 认证代理,弹系统授权框,
  拒绝授权时如实回「已取消或未授权」)。路由的「持久」在 Linux 上无法落地,只在本次开机内有效,
  成功回显里已注明重启失效;IPv6 与 OnLink 路由同 Windows 一样拒绝。系统代理写当前用户的
  GNOME(`gsettings org.gnome.system.proxy`)或 KDE(`kioslaverc`)设置,其他桌面环境或缺少
  相应工具时只读代理环境变量,写操作回「找不到可写的系统代理设置」。只读的路由 / 网卡 /
  回环监听 / 代理环境变量仍照旧(路由优先解析 `ip route`,无此命令时 IPv4 退回 `/proc/net/route`)
- 远程桌面键盘抓取:X11(含 Wayland 下的 XWayland)用动态加载的 `libX11.so.6` 调
  `XGrabKeyboard`,在远程窗格可见、焦点在窗格且所在窗口活动时接管键盘,修饰键延迟转发、
  单按修饰键补发、物理键位对账等与 Windows 钩子同一套状态机。纯 Wayland 无 XWayland、
  窗口没有 X11 句柄(Wayland 原生后端)或 `XOpenDisplay` 失败时退回框架层按键事件转发
  (不登记托管目标,框架兜底完整可用)。
  Wayland 合成器的系统快捷键(GNOME 概览 / Super 等)仍可能被合成器先截走;
  抓取期间本地输入法不参与(组合键由远端输入法处理);VNC 字符烘进(`ToUnicodeEx`)仍只在
  Windows 做,Linux 走 keysym 路径由远端按修饰键算字符
- 系统级提权助手与 PowerShell 启动脚本注入:Linux 不向 shell 注入任何脚本,
  不提供 `ssh` / `telnet` 等内建 shell 函数;提权助手只用于上述网络写操作的一次性提权
- RDP 声音重定向:后端把 PCM 喂给 `paplay`(PulseAudio/PipeWire)或回退 `aplay`(ALSA)子进程播放;
  两者都没装时后端不可用,能力协商照常但不宣告声音、入站声音报文静默丢弃。
  1.1.84 已在 Ubuntu 24.04 真机(无 paplay、有 aplay)上复验播放链路:连 Windows Server 的 RDP
  会话里远端播放 WAV 时 rdpsnd 通道启用,服务端 26 种格式筛成本端 1 种(44100Hz/2ch/16bit)
  并开始播放;靶机无声卡,实际出声未验证(aplay 打不开声卡时静默失败,不影响会话)
- 托盘图标依赖桌面环境的 StatusNotifier 宿主,没有时仅记日志降级,不影响主窗口启动
- 测试工程按目标 RID/宿主切换 TFM,可在 Linux 上构建并运行 headless 单测(Windows 专有用例按
  `TALOS_WINDOWS` 编译期排除);本地已验证 `-r linux-x64` 交叉构建主工程与测试工程均 0 警告 0 错误,
  CI 的 ubuntu-latest 任务在 Linux 上跑全量单测;未做 deb / rpm / AppImage 与 Linux 包签名
- 发布包的 runtimeconfig 关闭了 .NET 10 的 W^X(`System.Runtime.EnableWriteXorExecute=false`):
  Ubuntu 24.04 上开着它启动约 1 秒即在 libclrjit 段 SEGV(访问被 mprotect 的保护页),
  关掉后稳定;Windows 目标不受影响

## 工程欠账

- CI 已接 GitHub Actions(`.github/workflows/ci.yml`):windows-latest 构建并跑全量单元测试,
  ubuntu-latest 交叉构建并在 Linux 上跑全量单元测试;SSH/SFTP 桩测试依赖 Python paramiko,
  装不上只跳过相关用例、不阻断流水线
- 安装包与主程序已接签名钩子(`tools/sign.ps1`,配 `TALOS_SIGN_*` 凭据即签,未配凭据只提示跳过);
  终端行内链接已支持 Ctrl+悬停画下划线、Ctrl+点击用系统默认浏览器打开
- Linux 侧未做 deb / rpm / AppImage 打包;Linux 真机逐协议(Telnet / 串口 / VNC)尚未逐个复验
- Linux 版在 Windows 端交叉发布(x64 / arm64 均做产物清单校验);1.1.78 已在 Ubuntu 24.04
  (GNOME X11,1920x1080)上完成运行时冒烟:tar.gz 解压、install.sh 安装与桌面入口、
  主窗口渲染、本机终端(POSIX PTY)启动;同版在真机上复验了 SSH 与 SFTP 会话:经「快速连接」
  连本机 sshd(127.0.0.1:22,test 用户,密码认证,curve25519-sha256 / rsa-sha2-512,
  aes128-ctr + zlib 压缩),终端命令输入与输出回显、提示符正常;SFTP 自动探测并挂载底部
  文件面板(SFTP 版本 3,扩展 11),上传与下载各 1 个文件且远端 / 本机落盘内容逐字节一致
  (状态栏回显「已上传 / 已下载」)。1.1.84 在同机复验了 RDP 会话:连一台 Windows Server
  (3389,NLA 裸 NTLMv2),首次连接记录 TLS 证书 SHA-256 指纹到 `~/.config/TalosDesk/rdp_certs.json`,
  二次连接指纹一致静默放行;系统无 FFmpeg 运行库时自动不宣告 AVC,走 GFX ClearCodec 渲染出
  1280x800 首帧,鼠标双击与键盘输入均在远端生效,rdpdr / cliprdr 通道就绪;声音重定向在远端
  播放 WAV 时触发并通过格式协商(见上节)。其余协议会话(Telnet / 串口 / VNC)未在 Linux
  真机逐个复验

## 剩余协议大项与真机复验缺口

以下为当前尚未做或被环境挡住、需单列跟进的项(细节见上文各节与 `docs/verification.md`):

- 协议大项(RDP):打印机 / 智能卡 / USB / 摄像头重定向、RC4 标准安全层、RD Gateway、RemoteApp(RAIL)、
  RDSTLS 与 RDS-AAD 认证、CredSSP 的 Kerberos / 完整 SPNEGO MIC / 智能卡、FastPath Orders(0x0) 渲染、
  FastPath 压缩更新解压(RDP8 bulk,实测服务端遵守协商未下发,暂不立项)、RDP-UDP 的尽力而为 UDPFECL 与版本 3
- 已实现但缺真机复验的 RDP 分支:
  · 8bpp/调色板位图:当前按 32bpp 协商,需改色深协商才能触发,只有单测覆盖
  · RDP 6.0 平面的 CS(色度二次采样)与 CLL>1 贴片:服务端未下发,只有单测覆盖
  · 串口重定向 S2–S5、S7–S9:需服务端打开/操作重定向串口,本机无回环对端且服务端无远程执行通道
  · RDP-UDP peer timeout(65 秒)与「隧道中断结束会话」分支:服务端约 9.5 秒先 RST,未直接触发
  · 多显示器回切 Resize(1024,768) 与单显示回退分支:被服务端 0x5 挤下线或未触发
- Linux 真机:Telnet / 串口 / VNC 未逐个复验;rdpsnd 靶机无声卡,实际出声未验证;deb / rpm / AppImage 未做
- 新增功能(SFTP 改权限/远端文本编辑、密钥先试登录、终端查找正则/跨行、端口转发重试配置与终端探活、
  代码片段与笔记、终端行内链接)目前由单元测试与 headless UI 测试覆盖,尚未逐项做真机演练
