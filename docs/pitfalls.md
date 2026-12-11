# 踩过的坑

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
  首屏覆盖率随即变成 **100%**(整屏一次呈现,和系统自带远程桌面一致)。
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
- **系统自带的安装包打包工具在本机用不了**:`/N` 连只含两个文件的最小包都产不出来,自解压安装器只能自己写。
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
  握手时挂上去、握手结束想「撤掉超时」的正确写法是 `Timeout.Infinite`,写 0 会让走代理的
  连接在握手刚成功那一刻失败。调用方用 `TimeSpan.Zero` 表示「不设超时」,得自己翻译过来。
- **通道泵不能「没数据就收工」**:下行泵原本等 250ms 没数据就 `return`,线程一走就没人再
  从队列取字节、也不补窗口,长连接只要空闲一次就永久僵住(跳板机上表现为「连上就卡死」)。
  空转的正确写法是继续等,只有通道真关了才退出。
- **`SendKeys` 打的字会进输入法**:验证终端时用 SendKeys 发 `echo hello`,屏幕上是中文候选
  词(「合理」「荷兰」之类)。按键是键盘事件、绕不过输入法;要往终端或输入框里塞文本就走剪贴板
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
- **真机不能「顺手杀一下」来验重连**:总不能为了看卡片变色去重启对方的 sshd。把真机挡在一个
  本机 relay 后面,杀 relay 就是一次真实断线(客户端收 RST、服务端收断开),而链路另一头
  始终是真 sshd —— 重连要真的重新握手、重新认证、重新要转发,不是对着假服务端自说自话。
  它测的是「连接真断了」;「链路静默、字节不流动」那种半死状态得另造(冻结网关 / 冻结代理),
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
  模数检查 —— Go 写的 REALITY 服务端回 `illegal_parameter`,而另一套 TLS 实现的伪装站点
  直接忽略那个混合组、照样回 ServerHello,两端表现相反。纯托管的 BouncyCastle 哪台机器都一样。
- **TLS 1.3 的 ECDSA 签名是 ASN.1 DER,而 .NET 的 `ECDsa.VerifyData` 默认按 IEEE P1363
  (r‖s 定长拼接)解**:不显式传 `DSASignatureFormat.Rfc3279DerSequence`,P-256 证书的
  CertificateVerify 永远验不过,报错只有一句「签名校验失败」,看不出是格式问题。
  这个坑只在 ECDSA 证书上出现 —— REALITY 那些站点的证书是 RSA,所以一直没暴露;
  换到自签 ECDSA 的 hysteria2 节点才露头。SSH 那边恰好相反(签名就是 r‖s),两处不能照抄。
- **订阅里的 `fingerprint` 与 hysteria2 的 `pinSHA256` 是同一个值**:叶子证书 **DER 字节**
  的 SHA-256(openssl x509 -fingerprint -sha256),不是公钥指纹。两条订阅里的 hy2 节点
  全都带 `fingerprint`,以前没解析它,于是「证书链不受信任」成了所有 hy2 节点的共同结局 ——
  以为要等用户补 `insecure`,其实是现成的指纹没用上。语义上两套参考实现不一样:
  一派把 pin 叠加在 `InsecureSkipVerify` 上(必须同时写 insecure=1),另一派的
  `fingerprint` 则是「叶子证书命中即放行、不做额外校验」。订阅以第二种格式为主,这里取后者:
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
