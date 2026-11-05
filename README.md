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
- 选中复制:鼠标拖选高亮,Ctrl+C 有选区就复制、没选区才是中断
- SSH 会话:自研传输层(版本交换 / 密钥交换 / 加解密 / 重协商)、口令与 keyboard-interactive 认证、
  主机指纹校验、pty 尺寸跟随窗口变化
- SSH 认证补充:私钥(OpenSSH / RSA / ECDSA / Ed25519)、带口令的私钥、ssh-agent;MAC 支持 umac-128
- SSH 端口转发:自研 `tcpip-forward` / `cancel-tcpip-forward` 与 `direct-tcpip` / `forwarded-tcpip` 通道,
  本地 `-L` 与远端 `-R`、动态端口、撤销后服务端端口确实回收
- Telnet 与串口会话:与 SSH 共用同一套窗格 / 标签生命周期
- 外壳:顶栏三个视图(工作区 / 终端 / SFTP)、终端视图带标签条(含 `+` 新建)、底部状态栏
- 工作区(Vault):左侧九个分区导航(208px,可折叠到 56px)、主机区分格/列表/树三种看法、
  搜索、排序、新建主机、本机终端;选中主机从右侧升起 380px 详情面板(删除/编辑/连接)
- 主机清单:名称/地址/端口/用户/口令(DPAPI)/分组/备注,支持分组归并与“最近连接”排序
- 监控:逐台采 TCP 延迟(不用登录)+ /proc 负载、内存、根分区;采不到的项写原因,不填假数据
- SFTP:自研 SFTP v3(独立连接 + sftp 子系统),本机/远端双栏、可拖分隔、上传/下载、
  传输进度与历史、远端删除
- 智能体:OpenAI 兼容接口直连,三个工具(run_command / read_terminal / list_sessions),
  run_command 必须人点「执行」才发到终端;面板在终端视图右侧可开合(368px)
- 深色主题集中在 `Themes/Dark.xaml`,XAML 里不写十六进制;标题栏跟随深色
- 打包:`tools/build.ps1` 出免安装目录 + zip,加 `-Setup` 再出安装包 exe

未做(界面上有入口,页面里如实写了未实现):

- 代理与跳板机、代码片段、独立笔记
- SFTP 重命名、新建目录、续传、多选传输
- 行内超链接识别、代码签名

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
    MonitorProbe.cs              采样实现(TCP 延迟 + /proc)
    SftpView.xaml(.cs)           SFTP 双栏 + 传输队列
  Hosts/
    DeviceStore.cs       主机清单 + DPAPI 口令(%APPDATA%\TalosDesk\devices.json)
    KnownHosts.cs        主机指纹记录
    DeviceDialog.xaml(.cs)  新建/编辑主机
    PasswordPrompt.xaml(.cs) 临时问口令,不落盘
  Ssh/
    SshTransport.cs      传输层:版本交换、密钥交换、包层加解密、重协商
    SshKex.cs / SshCrypto.cs / SshHostKey.cs / SshWire.cs  算法与报文
    SshConnection.cs     一条连接 = 一个 session 通道 + 远端 shell
    SshCommand.cs        exec 通道:跑一条命令拿输出(监控用)
    SftpClient.cs        SFTP v3:另开一条连接,开 session 通道 + sftp 子系统
    SshPortForward.cs    端口转发:global request + direct-tcpip / forwarded-tcpip 通道
    SshPrivateKey.cs     私钥装载(OpenSSH / PEM 格式)
    SshAgent.cs          ssh-agent 客户端(命名管道)
    Umac.cs              UMAC-128(RFC 4418)
  Terminal/
    ConPty.cs            ConPTY 会话:CreatePipe → CreatePseudoConsole → CreateProcess
    VtScreen.cs          VT 屏幕缓冲(字符网格 + 控制序列 + 回滚历史)
    TerminalControl.cs   自绘渲染、选区、滚动、键盘映射
  Sessions/
    TerminalPane.cs      一个窗格 = 一个终端 + 一个会话,自己管生命周期
    SessionTab.cs        一个标签 = 1~2 个窗格,分屏用三列 + GridSplitter
    SshSession.cs / TelnetSession.cs / SerialSession.cs  具体协议会话
  Agent/
    Settings.cs          模型配置(%APPDATA%\TalosDesk\settings.json)
    LlmClient.cs         OpenAI 兼容 /chat/completions,只用 System.Text.Json + HttpClient
    TerminalTools.cs     工具定义与执行
    AgentPanel.xaml(.cs) 右栏对话与命令审批卡片
    SettingsWindow.xaml(.cs)  模型设置窗口
  tools/
    capture-window.ps1   只截应用窗口的截图工具,用于验证 UI 改动
    build.ps1            发布 + 组装免安装目录 + 压缩
    make-setup.ps1       打安装包 exe
    installer/           安装器源码与卸载脚本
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

## 打包

```powershell
.\tools\build.ps1 -NoZip       # 只刷新免安装目录(开发阶段)
.\tools\build.ps1             # 免安装目录 + 同名 zip(分发用)
.\tools\build.ps1 -Setup       # 再加一个 TalosDesk-<版本>-setup.exe
```

打包前会查进程占用:程序开着会直接报“先关掉再打包”,不会留下删一半的目录。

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

## 踩过的坑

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
