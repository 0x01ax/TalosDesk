# 验证记录

实机地址按文档惯例脱敏:203.0.113.27 为公网跳板机,198.51.100.59 与 192.0.2.10 为两台测试机。
表中的截图与产物落在本机 `artifacts/`,验证脚本(如 `verify-t4.ps1`、`shot-*.ps1`)依赖本机环境,
均不随仓库发布;随仓库的只有 `tools/test.ps1` 与各探针工程源码。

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
| 模型工具闭环 | 本地假模型服务 | `artifacts/desk-17-approval.png` / `desk-18-loop.png` |
| 免安装运行 | `DOTNET_ROOT` 指向空目录后启动 | 会话正常,`artifacts/desk-19-portable.png` |
| 安装包 | 跑 setup.exe 后核对目录/快捷方式/注册表 | 257 个文件、版本 1.0.0、卸载项齐全,`artifacts/desk-20-setup.png` |
| 卸载 | 跑 uninstall.cmd | 目录、快捷方式、注册表项全部清掉 |
| 端口转发 -L | 建规则 → 启动 → 用 TcpClient 连本机监听端口 | 读到 `SSH-2.0-<服务端标识>`;点停止后该端口立即 refused |
| 端口转发 -R | 启动后在服务器侧 `bash /dev/tcp` 连监听端口 | 收到本机目标服务返回的 `TALOS-R-OK`;停止后 `ss` 无监听、连接 refused |
| 端口转发 -R 动态端口 | 监听端口填 0 | 服务端分配 37459,运行态显示的是实际端口,同样连通 |
| 端口转发 -R 失败 | 请求服务端已被占用的 22 端口 | 卡片转「启动失败」并写明原因与处置方向,按钮变「重试」,不卡在启动中 |
| 密钥登记 | 登记的私钥文件在位 / 挪走后重开页面 | 在位是绿点,缺失是红点并写明「用到它的主机会退回口令认证」 |
| SFTP 列目录 | REALPATH 之后 OPENDIR + READDIR 循环 | `/root` 22 项,目录在前、大小按字节 |
| SFTP 新建目录 + 重命名 | 页内新建 → 右键重命名 | 计数 22 → 23,重命名后列表即时刷新 |
| 跳板机 | 203.0.113.27 当跳板,经 `direct-tcpip` 连它自己的 22 | exec 命令与 SFTP 都通;通道空闲 1.5 秒后再发请求仍正常 |
| SOCKS5 / HTTP 代理 | 本机起会真转发的 SOCKS5 与 HTTP CONNECT,目标 203.0.113.27:22 | SSH 完整握手并执行命令;代理侧收到的目标就是原样地址 |
| 跳板链成环 | A 经 B、B 经 A(纯数据,不建连) | 建连前就报「跳板链成环了:又回到了「乙」」 |
| 单元测试 | `tools/test.ps1`(Windows Release,Headless+Avalonia) | 全量 **2496 通过 / 17 跳过 / 0 失败(共 2513 项)**,约 50 秒。跳过的 17 项是实机与外网用例(`LiveProxyTests` / `RealHostFact` 等),需真机环境才跑 |
| 会话录制 / SFTP 多选续传 / 带口令私钥 | `tools/verify-t4.ps1`:免安装版 + 第三方 SSH 库假服务端(--require-key) | 44 项全过:默认开录不弹框、落盘「标题-时间.log」;「录制到指定文件…」才弹框,改名 t4-custom.log 落盘无误;状态栏明示文件名;Ctrl/Shift 多选、目录递归、多选拖拽都通;杀服务端断在 6.2MB/12MB → 重连点续传 → SHA256 逐字节一致(`artifacts/t4-verify/`) |
| 代理档页面 | 启动免安装目录里的 exe → 点「代理档」→ 新建 | 空状态文案与计数正确(`artifacts/ui-proxy-page.png`);类型切到 SOCKS5 时端口自动变 1080(`ui-proxy-socks.png`) |
| 终端查找 | `tools/shot-term-search.ps1`:开会话、echo 三行、Ctrl+F 找 hello | 计数 1/6(`artifacts/ui-term-search.png`);按两次 Enter 变 3/12,当前高亮跟着走(`ui-term-search-next.png`) |
| 转发探活 | 假 SSH 服务端 + 冻结网关(两端不报错、字节不再流动) | 心跳判定成立:3 秒后上报「心跳超时:N 秒没有收到任何数据」 |
| 断线重连 | `tools/shot-forward-reconnect.ps1`:启动 → 杀服务端 → 再拉起 | 卡片「运行中 本机:62118」→「重连中 第 2 次重连 2 秒后重试 · 目标计算机积极拒绝」→ 回到「运行中」且端口仍是 62118(`artifacts/ui-forward-reconnect-{running,reconnecting,recovered}.png`) |
| 实机 -L 过字节 | 真机 + `LocalForwardCarriesRealBytes`:本机监听端口连服务端的 22 | 读回 `SSH-2.0-<服务端标识>`,不是本机编出来的字符串 |
| 实机 -R 过字节 | 真机 + `RemoteForwardReachesLocalTarget`:动态端口 + 服务端侧 `/dev/tcp` 回连本机 echo | 12 字节 `talos-r-mark` 原样带回,走另一条 exec 连接也成立 |
| 实机心跳 | 真机 + `SilentLinkIsCaughtByHeartbeat`:本机 SOCKS5 冻结(字节不再流动) | 3 秒后上报「心跳超时:N 秒没有收到任何数据」 |
| 实机断线重连 | `tools/shot-forward-live.ps1`:真机在 relay 后面,杀 relay → 再拉起 | 卡片「运行中 本机:63340」→「重连中 第 2 次重连 2 秒后重试 · 连不上 127.0.0.1:63339」→ 恢复「运行中」,同一个 63340 上重新读到 `SSH-2.0-<服务端标识>`(`artifacts/ui-forward-live-{running,reconnecting,recovered}.png`) |
| AVC444v2 协商 | `rdpcheck --framerate <host> … default`(能力集 8.0 + 10.4 / `AVC_THINCLIENT`) | 服务端确认 `version=0x000A0400 flags=0x00000040`,随后全部走 `codec=AVC444v2`,统计里 `H264=N(失败 0)`、`未知命令=0`、`坏报文=0` |
| AVC444v2 离线解码 | `rdpcheck -c Release run -- --avcbench <码流目录>` | 21 块全解出(失败 0),整条 `TryDecode` **11.3ms/帧**(1472×864,Release),理论上限 88 fps。分环节:MF 解码 7.0ms、NV12→YUV444 1.0ms、YUV444→BGRA 4.3ms |
| AVC444v2 实机帧率 | `rdpcheck -c Release run -- --framerate … default`(远端画面持续变化时) | 逐秒帧数随画面变化实时波动;**解码耗时平均 11.5ms/帧 → 管线占用 3~6%**,客户端侧上限 87 fps。判定:管线有余裕,帧率受限于服务端发帧节奏,不是我们解得慢 |
| 两台物理机解码耗时对照 | 同上,分别对 192.0.2.10 与 198.51.100.59 跑 | **11.6ms vs 11.5ms,几乎完全一致** → 解码在本机进行,远端 CPU 不参与,两台机器的解码能力相同。198.51.100.59 曾出现的「占用 77%」是用 **Debug 构建**测出来的假象 |
| 噪点归因(两台物理机) | `rdpcheck --avcshot …` + `--pngstats` + `--avcmatch` | 192.0.2.10 干净(相邻差 3.36、高梯度 2.8%);198.51.100.59 噪点(11.77、26.9%),但**系统原厂的远程桌面在同一台机上也一样**(13.09、30.5%),我们与它的逐像素相关 0.977、噪点图案相关 0.980 → 判定:198.51.100.59 的噪点是**远端内容/渲染本身**的,不是我们解码器的锅。关掉 H.264 走 CA_PROGRESSIVE 位图路径,噪点依旧(12.49) |
| 端到端延迟(跟手感) | `rdpcheck -c Release run -- --present <host> …`(鼠标持续画圆,量「发指令→画面有响应」) | 192.0.2.10 与 198.51.100.59 一致:**最小 0ms、中位 8~9ms、P90 15~16ms、最大 18ms**。参考:同类远控产品那种是 30~60ms |
| 首屏是否整屏呈现 | 同上(看「第一次上屏时的覆盖率」) | 第一次上屏时覆盖 **100.0%** → 画面是**整块一次呈现**,和系统自带远程桌面一样,不是「黑屏上东一块西一块慢慢长满」 |
| RDP-UDP 传输真机复验 | `rdpcheck --udpcheck 192.168.176.59 3389 administrator - <秒> - (udp/noudp) [resize]`(Windows 服务端 CN=26004NK1,NLA HybridEx,TLS 1.2;客户端 192.168.185.131) | 服务端 `SC multitransport=0x201`,UDP 版本 2、MTU 1232。**U1 全链**:MCS `multitransport=0x201` → Server Initiate Multitransport → SYN #1 → 已建立 → 隧道 TLS(12) → 已就绪 → Response `hr=0x00000000` → 就绪回 S_OK → `Soft-Sync Request(flags=0x3,7 个通道)` → drdynvc 出站切隧道;15 秒会话帧 26、未断开且无失败行。**U2**:pktmon 抓到客户端 60490→服务端 UDP 3389 共 15 包(TLS app data,含两条 143B 布局数据报),TCP 3389 双向并存(客户端→服务端 27 包、服务端→客户端 60 包),客户端 `snAck` 由 0x30B99146 递增到 0x30B99299;本机 pktmon 抓不到 UDP 入站。**U3**:Soft-Sync 后 Resize(900,600) 经 1 次重发落地,Resize(1024,768) 直接落地;修复「布局通道未就绪先记目标、能力集到达补发,2 秒未确认重发最多 2 次」后 6 次短跑 5 次落地,另 1 次为服务端全程未建 DisplayControl 通道。**U5**:临时开启防火墙 profile 并阻断客户端出站 UDP 3389 → SYN #1/#2/#3 → `RDP-UDP 连接失败:no SYN+ACK from the server` → `E_ABORT(0x80004004)` 回退 TCP,会话继续 15.4 秒/25 帧,测后已恢复防火墙。**U6**:阻断 UDP 后该服务端约 9.5 秒先行 RST 断开会话(日志 `RDP 读循环结束: ... 远程主机强迫关闭了一个现有的连接` → `[已关闭] code=1`),早于客户端 65 秒 peer timeout,`隧道中断结束会话` 未触发(双向/仅入站阻断均如此);无卡死。**U7 对照**:`udp=False` 时 MCS `multitransport=0x0`,全程无 RDP-UDP/Soft-Sync 日志。U4 由 `RdpUdpTests` 与探针覆盖。证据 `artifacts/u3-verified.log`、`u2cap.log`、`u2cap-stats.txt`、`u2cap-udpdec.txt`、`u3-trials-v2.txt`、`u5-blockudp.log`、`u6-peer-timeout*.log`、`u6-timing.txt`、`u7-noudp.log` |
| 串口重定向真机复验(仅 S1) | `rdpcheck --udpcheck 192.168.176.59 3389 administrator - 10 COM1 noudp`(本机仅 COM1,无 com0com/本地回环对端) | **S1 通过**:`rdpdr 服务端宣告(版本 1.13,客户端 id 0x00000006)` → 本端 id 确认 + 计算机名 → 服务端能力请求(能力集 5 条,通用版本 2,协议 1.13) → 本端已宣告设备清单(1 台:COM1) → `服务端已接收设备 id 1(status 0x00000000)`;会话 10.5 秒/15 帧,无拒绝设备。**未覆盖**:S2–S5、S7–S9(需在服务端打开/操作重定向串口或改 `fDisableCOM`):本机无本地对端,且服务端无远程执行通道(DCOM CIM 返回 0x80070005 拒绝访问、WinRM 5985 未启用、SMB 管理共享拒绝访问),无法驱动服务端。证据 `artifacts/s1-serial.log`、`s1-key.txt`、`local-ports.txt`、`srv-ports.txt` |
| RDP 6.0 平面位图真机复验 | `rdpcheck --planarcheck 192.168.176.59 3389 administrator - 15 1024 768 artifacts\planarcheck-176.59`(GfxOff=True 强制走 RDPEGDI 慢路径;另跑 `performanceFlags=0xF` 10s 对照 `artifacts/planarcheck-176.59-perf0f`) | 帧=465,贴片 1346 块全部 32bpp/64x64/压缩平面(未压缩 0、交错 RLE 0);平面 FormatHeader 全部 `0x10`(CLL=0、CS=0、RLE=1、NA=0,即 ARGB+RLE+有 alpha 平面);独立调用 `RdpPlanarDecoder.TryDecompress` 1346/1346 成功且消费字节==码流长度;截图桌面、任务栏、图标正常(`artifacts/planarcheck-176.59/screenshot.png`)。perf0f 对照 24 帧/576 块同样全 `0x10`、576/576 成功(`planarcheck-176.59-perf0f/001-hdr-64x64-0x10.bin/.png`)。**CS 与 CLL>1 在该 Windows 服务端未下发,仍只有单测覆盖**;两次会话均在采齐数据后被服务端以 0x00000005(同一账户在别处登录)挤下线。证据 `artifacts/planarcheck-176.59.txt`、`planarcheck-176.59-perf0f.txt` |
| 断开后键盘托管释放（回归） | 日志复盘（2026-12-22）：被 0x5 挤下线后点击已断开窗格，日志出现「键盘托管接管」 | 已断开的窗格没有会话可转发键盘，挂上托管会吞掉本地击键。修复：焦点处理要求会话存活（`ShouldGrabKeyboard`）、断开即 `KeyboardGrab.Detach`、重连成功且仍聚焦时补挂、钩子闸门校验 `IsAlive`；新增 `RemoteReconnectTests` 3 项覆盖 |
| 多显示器扩展真机复验 | `rdpcheck --multimoncheck 192.168.176.59 3389 administrator - 8 1024 768 artifacts\multimon-176.59`(multiMonitor=true,Resize 在 1s/3s) | 服务端接受扩展客户端数据并认可 `CS_MONITOR`(日志「宣告 2 台并排显示器(每台 512x768,虚拟桌面 1024x768)」);MCS 建立后服务端 DisplayControl 能力集「显示器数 16 / 区域 8192x8192」;GFX 首帧 1024x768;t=1s `Resize(900,600)` 发出多显示器并排布局 PDU(96 字节:`02 00 00 00 60 00 00 00 28 00 00 00 02 00 00 00`),服务端确认后帧尺寸变 900x600、GFX 31 帧解出 31;整屏截图 `artifacts/multimon-176.59/screenshot.png` 为左右两屏(左 450x600 蓝底「请稍候」、右 450x600 黑)。**未覆盖**:t=3s 的 `Resize(1024,768)` 回切在被服务端 0x00000005 挤下线后发出,服务端未确认;单显示回退分支未在真机触发。证据 `artifacts/multimon-176.59.txt` |
| 带宽与首屏实测(GFX 开/关) | `rdpcheck --bwcheck 192.168.176.59 3389 administrator - gfx或gfxoff 10 1024 768 [tap]`(持续拖动鼠标 10s,无 tap 与开 `RDP_TAP=1` 各一组) | **无 tap**:GFX 开 握手 1271ms/首帧 1892ms/帧 43/GFX H264 43(失败 0);GFX 关 握手 1260ms/首帧 2130ms/帧 58/位图 58 批 441018 字节(0.42MB)/贴片 656 全平面。**tap 对照**:GFX 开 RX 27213 字节/66 条(26.6KB)、TX 8007 字节,首帧 3127ms(旁路日志拖慢);GFX 关 RX 341536 字节/73 条(333.5KB,位图载荷 332301 字节占 97%+)、TX 5818 字节,首帧 2057ms、帧 29。四组 FastPath 压缩更新丢弃累计均 **0**(服务端遵守 compressionTypes=0 协商)。结论:慢路径流量约为 GFX 的 **12.5 倍**(333.5KB vs 26.6KB),但 10s 绝对量仅 0.3~0.4MB,首帧仅差约 0.24s(均含 ~1.26s 握手);当前无被丢弃的压缩更新,**RDP8 bulk 解压暂不立项**,继续如实列不支持,待出现服务端无视协商发压缩 FastPath 更新的反馈再评估。四次会话都被服务端 0x00000005 提前断开(数据已采满 10s)。证据 `artifacts/bw-gfx.txt`、`bw-gfxoff.txt`、`bw-gfx-tap.txt`、`bw-gfxoff-tap.txt` |
| Linux 交叉构建 | `dotnet build TalosDesk.Avalonia\TalosDesk.Avalonia.csproj -c Release -r linux-x64`;`dotnet build TalosDesk.Tests\TalosDesk.Tests.csproj -c Release -r linux-x64` | 主工程与测试工程均 **0 警告 0 错误**(10.3s / 4.8s)。测试工程经自定义属性 `TalosTargetRid` 把 RID 传给 ProjectReference(避免 SDK 剥掉 `RuntimeIdentifier`),Windows 专有测试整文件按 `TALOS_WINDOWS` 条件编译排除 |
| CI 流水线 | `.github/workflows/ci.yml` | 两个 job:`test`(windows-latest)与 `test-linux`(ubuntu-latest);均 .NET 10、NuGet 缓存、paramiko 失败不阻断;ubuntu 额外装 `libfontconfig1` 供 headless 渲染。Windows 侧全量已验通过,Linux 侧本轮本地只验交叉构建,实跑由该 job 负责 |
| 界面文案覆盖门禁 | `LocCoverageTests.EverySourceLiteralHasEnglishTranslation` | 扫描 `Core`/`Avalonia`/`Platform.*`/`PlatformSupport` 与共享链接源码里的 `Loc.T("…")`、插值 `Loc.T($"…")` 及 XAML `{loc:T '…'}` 字面量,全部在 `Core/Localization/en.json` 有对应键(扫描 > 500 条);新增中文文案漏英文即红 |
| 代码片段与独立笔记 | `NotesStoreTests`(headless/纯逻辑) | 增删改、筛选、持久化到临时 `notes.json`、坏文件不崩;片段发送到终端/复制与笔记复制的界面路径由 headless UI 用例覆盖 |
| SFTP 改权限 / 远端文本编辑 | `SftpProtocolTests` 与假 SFTP 服务端 | `SETSTAT` 只带权限位、`SftpMode` 八进制解析/格式化、符号链接拒绝、`WriteText` 只写已存在普通文件与 1 MiB 上限、读超 64 KiB 标记截断并只读;界面「修改权限 / 编辑文本」菜单与对话框由 headless 用例覆盖 |
| 密钥先试登录 | `StubSshTests`(本机假 SSH 服务端) | `ProbePublicKey` 只走指定私钥的公钥认证:接受 / 拒绝 / 服务端未宣告公钥 / 免认证四种结果与指纹返回;不回落口令、不开 shell |
| 终端查找正则 / 跨行 | `TerminalSearchTests` | 正则(不区分大小写)、跨行、全词、非法正则与超时回落无命中;查找条「.*」「跨行」开关由 headless 用例覆盖 |
| 端口转发重试与终端探活 | `ForwardReconnectTests`、`AppPreferencesTests`、`StubSshTests` | 重连次数/退避上限可配与越界回落默认、`-R` 重连后同步服务端新端口、终端 SSH 会话 `keepalive@openssh.com` 探活与无回包判死;真机演练留待后续 |
| RDP 证书指纹管理 | 主机指纹页(headless 用例)+ `RdpCertificateVerifierTests` | 列出已记录的 RDP 证书指纹并可删除(删除后重新 TOFU);`RdpKnownHosts.List/Remove` 覆盖排序与删除 |
