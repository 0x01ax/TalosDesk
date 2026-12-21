# 完成度与缺口

界面上有入口的,页面里如实写了「未实现」的,都在这里列明;不拿假数据充数。

## 功能缺口

- 代码片段、独立笔记(设备笔记现在靠详情面板的「备注」顶着)

## 只做了一层

- 代理:串口以外都走同一条连路,RDP / VNC / Telnet 已接入;串口是一根物理线,
  没有「连路」这回事
- RDP 静态虚拟通道:通道地基(分块/重组 + CS_NET 声明)已立起来,drdynvc 上的自适应分辨率与
  MS-RDPEGFX(AVC420 / AVC444)已通。对外能力现状:
  · cliprdr(剪贴板):文本、位图(CF_DIB)、HTML 片段双向已通;剪贴板文件双向已通,支持
    目录递归取回、取回进度上报,以及断线/退出后的临时目录清理。拖拽传输还没做。
  · rdpdr(设备重定向):走完门票握手后宣告本地固定盘,IRP 落地由 RdpRdpdrDrive 转发到本机磁盘;
    默认只读(任何 WRITE/SET 一律回 STATUS_MEDIA_WRITE_PROTECTED),设备对话框里开了可写才允许写;
    设备宣告默认关闭,以免默认把本地盘暴露给远端。
  · rdpsnd(声音重定向,MS-RDPEA):按服务端格式表筛出本端能播的 16bit PCM(1-2 声道,8k~96kHz)
    回给服务端;支持 TRAINING 回显、WAVE_INFO+续片(前 4 字节替换占位)、WAVE2,播完回两条
    WAVECONFIRM(第二条带耗时与延迟推进的时间戳,按 65535 取模),积压超限只丢不播但照常确认。
    Windows 走 winmm waveOut,Linux 走 paplay(优先)或 aplay。默认关闭,在设备对话框里开。
  · 连接取消:建连阶段(DNS/TCP、代理握手、X.224、TLS、CredSSP、MCS)支持 CancellationToken,
    窗格销毁/重连会取消在建任务;诊断落盘(TALOSDESK_RDP_DUMP)失败只记日志,不影响会话。
  · FastPath 更新支持分片(FIRST/NEXT/LAST)重组与压缩更新丢弃保护;键盘补齐大写字母 keysym、
    小键盘数字/导航键与 KP_Enter;SendText 覆盖控制字符。
  测试:RdpClient 已按职责拆成 partial(core / Graphics / Channels / Clipboard / Rdpdr),
  新增 RdpRdpsndTests、RdpFastPathTests、RdpKeymapTests、RdpConnectionCancelTests(rdpsnd 应答逐字节校验、
  FastPath 分片重组与压缩丢弃、键盘扫描码与扩展位、建连取消)。全量单测 2179 通过 / 17 跳过 / 0 失败(共 2196 项),
  跳过的 17 项是实机与外网用例,需要真机环境才跑。
  设备对话框的 RDP 会话选项:剪贴板、盘符映射、盘符可写、声音重定向、跳过 NLA、连接超时(秒)。
- SFTP:改权限、远端文本编辑还没做
- 监控:只能采 SSH 设备且需要已存口令;RDP / VNC / 串口没有采集项,如实写「采不到」
- 密钥:只登记路径与指纹,不能「先试一下这把钥匙能不能登录这台」
- 端口转发:探活只做在转发连接上(终端会话靠人在敲,没加);重连十次仍失败就停下等人点「重试」,
  不做无限重试;`-R` 重连后端口若被服务端重新分配,规则里存的老端口不会自动改
- 终端:查找是固定子串(不分大小写),不跨行、不支持正则
- 设置:只有接口地址 / 密钥 / 模型 / 工具往返次数四项,终端字体字号、主题、快捷键还不能配

## 协议层明确不支持

- RDP 的 RDSTLS / RDS-AAD 认证(纯 TLS 的 RDP 不受影响)
- RDP 位图的色度二次采样(AYCoCg + CS)与部分 FastPath 更新类型(调色板)
- RDP 巨型协议项未做:打印机、智能卡、USB、串口、摄像头重定向;RC4 标准安全层;
  RD Gateway;UDP 传输(RDP-UDP);RemoteApp(RAIL);多显示器扩展
- rdpsnd 只播未压缩 16bit PCM(1-2 声道),ADPCM/GSM/AAC 等编码协商阶段即筛掉;
  不做远端音量/音质控制(SETVOLUME/SETPITCH 读掉忽略),不加密、不走 UDP

## RDP 诊断与逃生开关(探针遗留,产品默认全关)

以下开关只用于 A/B 对照与排障,产品路径不设;`RdpDiagnostics` 里的布尔探针默认全为 false
(由 `RdpDiagnosticsTests` 钉住;`ClipOfferDropEffect` 是既定行为,默认 true):

- `TALOS_GFX_OFF=1`:不声明/不接受 MS-RDPEGFX,退回 RDPEGDI 位图慢路径
- `TALOS_RDP_NO_HEAL=1`:关闭「一波密集帧后画面静止补发全屏重绘」的自愈刷新(`RdpIdleHealPolicy`)
- `TALOS_GFX_TRACE=1` / `TALOS_GFX_NOACK=1`:打印 GFX 入站命令与回执 / 不回 FRAME_ACKNOWLEDGE
- `TALOS_INPUT_FLAGS` / `TALOS_CS_EARLY_FLAGS`(十六进制)/ `TALOS_FP_LEN=excl`:能力位与
  FastPath 长度口径的单变量覆盖
- `RDP_TAP=1`:裸流 TLS 记录旁路打印;`TALOSDESK_RDP_DUMP=<路径>`:原始位图码流落盘
  (初始化与写入均 try/catch,失败只记日志,不影响会话)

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
  该后端与其余 RDP 会话一样未在 Linux 真机上逐个复验
- 托盘图标依赖桌面环境的 StatusNotifier 宿主,没有时仅记日志降级,不影响主窗口启动
- Linux 下不跑 xUnit(测试工程仍为 Windows 目标);未做 deb / rpm / AppImage 与签名
- 发布包的 runtimeconfig 关闭了 .NET 10 的 W^X(`System.Runtime.EnableWriteXorExecute=false`):
  Ubuntu 24.04 上开着它启动约 1 秒即在 libclrjit 段 SEGV(访问被 mprotect 的保护页),
  关掉后稳定;Windows 目标不受影响

## 工程欠账

- CI 只有本地脚本(`tools/test.ps1`),不接云端流水线
- 安装包未做代码签名;终端行内超链接未识别
- Linux 版在 Windows 端交叉发布(x64 / arm64 均做产物清单校验);1.1.78 已在 Ubuntu 24.04
  (GNOME X11,1920x1080)上完成运行时冒烟:tar.gz 解压、install.sh 安装与桌面入口、
  主窗口渲染、本机终端(POSIX PTY)启动;同版在真机上复验了 SSH 与 SFTP 会话:经「快速连接」
  连本机 sshd(127.0.0.1:22,test 用户,密码认证,curve25519-sha256 / rsa-sha2-512,
  aes128-ctr + zlib 压缩),终端命令输入与输出回显、提示符正常;SFTP 自动探测并挂载底部
  文件面板(SFTP 版本 3,扩展 11),上传与下载各 1 个文件且远端 / 本机落盘内容逐字节一致
  (状态栏回显「已上传 / 已下载」)。其余协议会话(Telnet / 串口 / VNC / RDP 等)未在 Linux
  真机逐个复验
