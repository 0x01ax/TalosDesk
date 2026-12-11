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
| 单元测试 | `tools/test.ps1` | 1203 项全过,16 秒;开 `TALOS_LIVE=1` 连真机时 22 秒。其中 3 项起本机假 SSH 服务端,8 项连 203.0.113.27 |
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
