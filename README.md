# Talos Desk

桌面运维工作台(Windows 为主,首版支持 Linux 桌面):本机终端、远程桌面、文件传输、
隧道出口与内置模型助手,收在同一个窗口里。Avalonia / .NET 10,核心协议层自研,单个
目录解压即用。

终端归人,智能体归自己:窗口里是真正的本机会话(ConPTY),右侧面板是内置模型驱动的
操作入口,命令要人点「执行」才发出去,审批、证据、回滚都在自己手里。

## 能力

### TalosLink 远程协助

使用协助码在局域网自动发现设备，或通过 IP 和域名直连。双方没有公网入站端口时，可配置自建中继。共享方逐次确认权限，连接中可随时降为仅观看或断开。

参阅[连接方式、传输策略与中继部署](docs/taloslink.md)。

### 终端

- 本机会话走 ConPTY(Win10 1809 起的系统能力,P/Invoke 直连,无第三方终端库)
- VT 屏幕缓冲:光标定位、清屏清行、插入删除、滚屏;16 色 / 256 色 / 真彩,
  中文与 emoji 按双格对齐
- 回滚 5000 行,Ctrl+F 在回滚缓冲里查找(可切正则 / 跨行),命中全亮、当前那处另一种颜色;
  Ctrl+悬停链接画下划线、Ctrl+点击用系统浏览器打开
- 逐行重绘:内容真变了的行才重排版,输出洪水时不整屏重排,光标闪烁只重画覆盖层
- 选中复制:有选区 Ctrl+C 复制,没选区才是中断
- 多标签、左右分屏;会话日志录制(默认落 `%LOCALAPPDATA%\TalosDesk\session-logs`,
  指定已存在的文件是追加,重连不中断同一份文件)

### 远程会话

- **SSH**:自研传输层(版本交换 / 密钥交换 / 加解密 / 重协商);口令、keyboard-interactive、
  私钥(SSH 新格式 / PKCS#1 / SEC1 / PKCS#8,含带口令的 bcrypt_pbkdf 解密)与 ssh-agent;
  MAC 支持 umac-128。端口转发 `-L` / `-R` 与动态端口;SFTP v3(独立连接 + sftp 子系统)
- **Telnet / 串口**:与 SSH 共用同一套窗格与标签生命周期
- **VNC**:RFB 3.8,含认证、Tight 编码与缩放、ExtendedDesktopSize 改分辨率
- **RDP**:纯 TLS + 自研 MCS + FastPath,不用系统自带客户端
  - 输入:Pause(E1 前缀)、横向滚轮(触控板 X 分量 / Shift+竖向)、建连后按本机锁键发初始同步事件
  - GFX:CA_PROGRESSIVE(RLGR1 / 逆量化 / 逆 DWT / 位平面精化)、CLEARCODEC、PLANAR、交错 RLE
  - H.264:AVC420 / AVC444 / AVC444v2,Windows 走 Media Foundation 硬解,Linux 走系统 FFmpeg
    (`libavcodec` / `libavutil` 动态加载软解),常驻会话跨块保留参考帧,
    低延迟模式关掉解码器内部重排序缓冲
  - 光标形状(Color / New / Large)、指针缓存与反色像素
  - 剪贴板:文本与文件双向(MS-RDPECLIP),文件按 FILEGROUPDESCRIPTORW + FILECONTENTS 分块
  - 设备重定向:rdpdr 磁盘映射(固定盘与已就绪的可移动盘,默认只读)、串口重定向(列本机串口可点选);
    动态通道自适应分辨率与多显示器扩展;设备对话框可勾「省带宽」禁壁纸/主题/动画
  - 实测:端到端延迟中位 8~9ms、首屏 100% 一次呈现、解码管线占用 3~6%
    (数据与口径见 [验证记录](docs/verification.md))

### 隧道与出口

- 代理档:跳板机、SOCKS5、HTTP CONNECT。跳板机复用 SSH 的 `direct-tcpip`,
  跳板机自身也能挂代理档,多跳自然递归;成环与悬空引用在建连之前就拒掉
- 连路统一:`HostLink` 一条流,SSH / SFTP / 端口转发 / 监控 / RDP / VNC / Telnet
  都从同一个出口拿流
- 内置节点:Hysteria2、REALITY、Trojan、VLESS、VMess AEAD、Shadowsocks(2022 / AEAD);
  QUIC 与 TLS 1.3 自研,含 key update 与丢包重传
- 订阅导入与同步;系统代理探测

### 主机与网络

- 工作区:主机清单(名称 / 地址 / 端口 / 用户 / 口令 / 私钥 / 分组 / 备注)、
  分组、搜索、最近连接排序;口令 DPAPI 加密落盘
- 密钥库:登记私钥的路径与指纹,本体留在原处;文件不在了标红并说明后果;支持对选中设备「先试登录」验证这把钥匙能不能用
- 监控:逐台采 TCP 延迟 + `/proc` 负载、内存、根分区;采不到的项写原因,不填假数据
- 网络诊断:DNS / TCP / UDP / tracepath / 代理探测,全部本机直连、不读凭据
- 端口转发规则页:规则增删改,保存不占连接、点启动才建隧道;每 30 秒保活,
  90 秒无回包判死并按 1/2/4/8/16/30 秒退避重连(默认最多十次,次数与退避上限可在设置里改)

### 模型助手

- 主流模型兼容接口直连,`System.Text.Json` + `HttpClient`,不引第三方 SDK
- 工具:`run_command` / `read_terminal` / `list_sessions`;命令必须人点「执行」才发到终端
- 接口密钥只在内存里是明文,`settings.json` 里存 DPAPI 密文

## 系统要求

- Windows 10 1809 或以上(ConPTY)
- Linux 桌面(X11,或 Wayland 经 XWayland);首版由 Avalonia 主线壳发布 linux-x64 / linux-arm64
- 免安装版、安装包、单文件版、Linux tar.gz 都自带 .NET 运行时,目标机不需要预装
- 从源码构建需要 .NET SDK 10

## 安装

从 Releases 下载 `TalosDesk-<版本>-setup.exe` 安装,或取
`TalosDesk-<版本>-win-x64.zip` 解压即用,或取 `TalosDesk-<版本>-single.exe` 单文件版。

安装包装到 `%LOCALAPPDATA%\Programs\TalosDesk`,建桌面与开始菜单快捷方式,
卸载跑安装目录里的 `uninstall.cmd`。

Linux 取 `TalosDesk-<版本>-linux-x64.tar.gz`(或 `linux-arm64`),解压后只有 4 个文件:
`TalosDesk`(单文件可执行体,内含裁剪后的 .NET 运行时,首次运行把 SkiaSharp 等 native 库解压到 `~/.net`)、
`install.sh`、桌面入口模板 `TalosDesk.desktop` 与图标 `TalosDesk.png`。解压后:

```sh
./TalosDesk          # 直接运行
sh install.sh        # 或安装到 ~/.local/share/talosdesk,写桌面入口与 ~/.local/bin/talosdesk
```

## 从源码构建

```powershell
.\tools\build.ps1           # 免安装目录 + zip
.\tools\build.ps1 -Setup    # 再加安装包
.\tools\build-linux.ps1     # 交叉发布 Linux 自包含 tar.gz(可加 -Runtime linux-arm64)
.\tools\test.ps1            # 全量单元测试(2496 项通过,17 项需真实主机/外网默认跳过)
```

在 Linux 机器上直接构建用 `./tools/build-linux.sh`(支持 `--arch arm64`、`--no-zip`)。

细节见 [构建与发版](docs/build.md)。

## 文档

| 文档 | 内容 |
|---|---|
| [结构与分层](docs/architecture.md) | 目录、模块职责、分层原则 |
| [开发与运行](docs/development.md) | 本地运行、测试、实机验证开关 |
| [构建与发版](docs/build.md) | 版本号规则、打包、单文件混淆版 |
| [验证记录](docs/verification.md) | 逐项验收与性能数据 |
| [踩过的坑](docs/pitfalls.md) | 协议与平台层的真实故障与定位过程 |
| [完成度与缺口](docs/status.md) | 已做 / 只做一层 / 明确不支持 |
| [品牌与主题](docs/brand-theme.md) | 色板、字号、间距与图标规范 |

## Linux 版说明

首版由 Avalonia 主线壳发布,Windows 上的全部远程会话(Terminal / SSH / SFTP / Telnet /
串口 / VNC / RDP)、隧道代理、主机清单、监控与助手面板在 Linux 上同样可用,差异只在平台能力:

- 本机终端走 POSIX PTY(`fork` + `/dev/ptmx`),shell 按 `$SHELL` → `/bin/bash` → `/bin/sh` 选
- 口令与接口密钥用本机密钥 + AES-256-GCM 加密落盘,密钥在 `~/.local/share/TalosDesk/secret.key`
- 数据目录取 `$XDG_DATA_HOME/TalosDesk`(未设则 `~/.local/share/TalosDesk`),日志 `desktop.log` 同目录
- RDP H.264:动态加载系统 FFmpeg 运行库(`libavcodec` / `libavutil`)软解;未安装时自动回退非 H264 渲染
- 系统网络写操作:路由 / 网卡启停走 `ip`,静态地址 / DHCP / DNS 走 `nmcli`(需 NetworkManager),
  经 `pkexec` 一次性提权(需 polkit 认证代理,会弹系统授权框);路由的「持久」只在本次开机内有效;
  系统代理写当前用户的 GNOME `gsettings` 或 KDE `kioslaverc` 设置
- 远程桌面键盘抓取:X11(含 Wayland 的 XWayland)用 `libX11` 的 `XGrabKeyboard` 接管键盘,
  修饰键延迟转发等行为与 Windows 一致;纯 Wayland / 无 X11 窗口句柄时退回框架层转发;
  Wayland 合成器的系统快捷键仍可能被合成器先截走;
- 中文界面与终端需要 CJK 字体,缺字形时先装 `fonts-noto-cjk`
- 托盘图标依赖桌面环境的 StatusNotifier 宿主;没有时仅记日志,不影响主窗口启动

其余平台细节与限制逐项见 [完成度与缺口](docs/status.md)。

## 已知限制

- RDP 不支持 RDSTLS / RDS-AAD 认证(纯 TLS 的 RDP 不受影响)
- RDP 静态虚拟通道只报一层:剪贴板拖拽传输未做(剪贴板文件已支持目录递归取回)
- 监控只采 SSH 设备且需要已存口令;SFTP 改权限与远端文本编辑已支持(超 64 KiB 只读不改)
- 端口转发重连次数/退避可配,用满仍失败就停下等人点「重试」,不做无限重试
- Linux 版 RDP H.264 依赖系统 FFmpeg 运行库,网络写操作依赖 `ip` / `nmcli` / `pkexec`(polkit)与 GNOME/KDE 代理后端,
  远程桌面系统级抓键仅 X11/XWayland 完整生效(详见上方与 `docs/status.md`)
- 安装包与主程序已接签名钩子(`tools/sign.ps1`,未配凭据只提示跳过);CI 为 GitHub Actions 的 Windows + Linux 双任务
- 完整清单见 [完成度与缺口](docs/status.md)

## 许可

Apache License 2.0,全文见 [LICENSE](LICENSE);版权与第三方声明见 [NOTICE](NOTICE)。
Copyright 2026 送你一朵小红花。

- 可以自由使用、修改、再分发,包括闭源商用与收费分发
- 再分发时附一份 LICENSE 副本;改过的文件要标注改动(Apache-2.0 §4)
- 专利授权随许可一并给出(Apache-2.0 §3);不提供担保
- 第三方组件(BouncyCastle、PdfPig、CsWin32 等)按各自 MIT / Apache-2.0 使用,
  清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
