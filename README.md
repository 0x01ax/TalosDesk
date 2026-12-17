# Talos Desk

Windows 桌面运维工作台:本机终端、远程桌面、文件传输、隧道出口与内置模型助手,
收在同一个窗口里。Avalonia / .NET 10,核心协议层自研,单个 exe 双击即用。

终端归人,智能体归自己:窗口里是真正的本机会话(ConPTY),右侧面板是内置模型驱动的
操作入口,命令要人点「执行」才发出去,审批、证据、回滚都在自己手里。

## 能力

### 终端

- 本机会话走 ConPTY(Win10 1809 起的系统能力,P/Invoke 直连,无第三方终端库)
- VT 屏幕缓冲:光标定位、清屏清行、插入删除、滚屏;16 色 / 256 色 / 真彩,
  中文与 emoji 按双格对齐
- 回滚 5000 行,Ctrl+F 在回滚缓冲里查找,命中全亮、当前那处另一种颜色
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
  - GFX:CA_PROGRESSIVE(RLGR1 / 逆量化 / 逆 DWT / 位平面精化)、CLEARCODEC、PLANAR、交错 RLE
  - H.264:AVC420 / AVC444 / AVC444v2,走 Media Foundation 硬解,常驻会话跨块保留参考帧,
    低延迟模式关掉解码器内部重排序缓冲
  - 光标形状(Color / New / Large)、指针缓存与反色像素
  - 剪贴板:文本与文件双向(MS-RDPECLIP),文件按 FILEGROUPDESCRIPTORW + FILECONTENTS 分块
  - 设备重定向:rdpdr 只读盘映射(IRP 应答、目录枚举、按偏移读);动态通道自适应分辨率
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
- 密钥库:只登记私钥的路径与指纹,本体留在原处;文件不在了标红并说明后果
- 监控:逐台采 TCP 延迟 + `/proc` 负载、内存、根分区;采不到的项写原因,不填假数据
- 网络诊断:DNS / TCP / UDP / tracepath / 代理探测,全部本机直连、不读凭据
- 端口转发规则页:规则增删改,保存不占连接、点启动才建隧道;每 30 秒保活,
  90 秒无回包判死并按 1/2/4/8/16/30 秒退避重连(最多十次)

### 模型助手

- 主流模型兼容接口直连,`System.Text.Json` + `HttpClient`,不引第三方 SDK
- 工具:`run_command` / `read_terminal` / `list_sessions`;命令必须人点「执行」才发到终端
- 接口密钥只在内存里是明文,`settings.json` 里存 DPAPI 密文

## 系统要求

- Windows 10 1809 或以上(ConPTY)
- 免安装版、安装包、单文件版都自带 .NET 运行时,目标机不需要预装
- 从源码构建需要 .NET SDK 10

## 安装

从 Releases 下载 `TalosDesk-<版本>-setup.exe` 安装,或取
`TalosDesk-<版本>-win-x64.zip` 解压即用,或取 `TalosDesk-<版本>-single.exe` 单文件版。

安装包装到 `%LOCALAPPDATA%\Programs\TalosDesk`,建桌面与开始菜单快捷方式,
卸载跑安装目录里的 `uninstall.cmd`。

## 从源码构建

```powershell
.\tools\build.ps1           # 免安装目录 + zip
.\tools\build.ps1 -Setup    # 再加安装包
.\tools\test.ps1            # 全量单元测试(1835 项)
```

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

## 已知限制

- RDP 不支持 RDSTLS / RDS-AAD 认证(纯 TLS 的 RDP 不受影响),位图色度二次采样未实现
- RDP 静态虚拟通道只报一层:剪贴板拖拽传输、目录递归复制未做
- SFTP 未做改权限与远端文本编辑;监控只采 SSH 设备且需要已存口令
- 端口转发重连十次仍失败就停下等人点「重试」,不做无限重试
- 安装包未做代码签名;CI 只有本地脚本
- 完整清单见 [完成度与缺口](docs/status.md)

## 许可

Apache License 2.0,全文见 [LICENSE](LICENSE);版权与第三方声明见 [NOTICE](NOTICE)。
Copyright 2026 送你一朵小红花。

- 可以自由使用、修改、再分发,包括闭源商用与收费分发
- 再分发时附一份 LICENSE 副本;改过的文件要标注改动(Apache-2.0 §4)
- 专利授权随许可一并给出(Apache-2.0 §3);不提供担保
- 第三方组件(BouncyCastle、PdfPig、CsWin32 等)按各自 MIT / Apache-2.0 使用,
  清单见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)
