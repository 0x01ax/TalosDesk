# 首次连接耗时

本次检查针对连接按钮到会话可用的路径。未登录用户的实际远程主机，实际改善幅度需要结合该主机的新日志判断。

| 路径 | 发现的等待来源 | 本次处理 |
| --- | --- | --- |
| RDP、SSH、VNC、Telnet 及 SOCKS5/HTTP 代理入口 | 原连接层未显式交错多个地址并控制候选连接，可用地址可能被前一个不可达地址拖住 | 共用 TCP 连接器，交错 IPv4/IPv6，200 ms 后启动下一候选，立即失败则马上尝试下一项 |
| TalosLink 指定地址及中继 | 指定地址最多串行尝试四个地址，每项最多等待数秒 | 改用同一个有界多地址连接器，DNS 与拨号共用总预算 |
| TalosLink 首帧 | 能力探测创建编解码器后释放，首帧又创建一次 | 同尺寸的探测实例转交给会话复用，尺寸变化仍重新创建 |
| RDP MCS | 每加入一个虚拟通道都等待对应回执后才发送下一请求 | 批量发出 Join 请求，收齐全部回执后再继续 |
| SSH 关闭尚未连接的标签页 | 会话尚未取得连接对象时，关闭页签不能取消握手 | 传递会话取消令牌，关闭页签会立即终止未完成的拨号和握手 |

TCP 候选只竞争套接字连接，之后在选中的连接上执行协议握手和认证。不会并行发送多个 SSH 认证请求。TalosLink 的协助码候选选路保留原有语义。系统默认代理不会替换用户显式配置的代理，SOCKS5 和 CONNECT 目标域名仍由代理按原语义解析。

RDP 批量通道加入由微软 [MS-RDPBCGR Connection Sequence](https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-rdpbcgr/023f1e69-cfe8-4ee6-9ee0-7e759fb4e4ee) 描述。若有 N 个通道，原串行做法会引入约 N 次握手往返，批量做法使请求可以在等待回执前全部发出。实际节省取决于 RTT 和服务端处理。

## 如何判断剩余延迟

日志使用以下前缀，不记录密码、验证码、私钥或中继令牌。

| 日志 | 含义 |
| --- | --- |
| connect-timing dns / tcp | 本机 DNS 与 TCP 拨号耗时 |
| rdp-timing transport / x224 / tls / certificate | RDP 传输、协商、TLS 和证书处理 |
| rdp-timing nla / mcs+activation | 身份验证、MCS 与会话激活 |
| ssh-timing banner / kex / hostkey / auth | 服务端横幅、密钥交换、身份核验、账号认证 |
| ssh-timing channel+pty+shell / first-output | SSH 终端请求与首次输出 |
| talos-timing tls / identity+auth / capabilities+decoder | TalosLink 加密握手、设备与验证码认证、能力协商和解码器创建 |

代理握手、跳板机认证包含在上层 transport 中，不能把整个 transport 值都解释为本机 TCP 拨号。SSH 各阶段已经存在必要的服务端交互，本次保留认证和主机身份核验的原有语义。

RDP 的首屏呈现还存在约 400 ms 的静默聚合和最多 3 秒的兜底等待，用于避免显示服务端纯色占位画面和未完成的贴片。若网络和激活日志很快而窗口迟迟不显示，应检查已有的「远程首屏就绪」日志，确认等待是否来自呈现闸门。当前未调整该画面策略。

## 验证

回归测试覆盖不可达首地址与另一地址族可达、DNS 总预算、取消失败候选、RDP 批量 Join 的收发顺序、SSH 静默横幅期间关闭页签、TalosLink 协助码输入、单向断流回退、共享方撤权、编解码器只初始化一次，以及恢复任务的定义校验和脚本解析。

测试中的 SSH 使用本机 Paramiko 模拟服务端，TalosLink 使用回环网络和模拟桌面。恢复任务只解析代码并编译声明，不注册计划任务、不切换本机 Windows 会话。

本次 Windows 本机全套回归共 2997 项，2975 项通过，22 项按环境条件跳过，零失败。恢复任务定义加固后再运行该组 9 项测试，全部通过。
