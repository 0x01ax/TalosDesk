# 开发与运行

## 环境

- .NET SDK 10
- Windows 10 1809 以上(ConPTY);Linux 桌面版另见 `docs/status.md`「Linux 桌面版」

## 交叉构建与 Linux 单元测试

主工程与测试工程都按目标 RID/宿主切换 TFM(Windows 目标为 `net10.0-windows`,否则 `net10.0`),
可以在 Windows 上交叉构建 Linux 产物:

```powershell
dotnet build TalosDesk.Avalonia\TalosDesk.Avalonia.csproj -c Release -r linux-x64
dotnet build TalosDesk.Tests\TalosDesk.Tests.csproj -c Release -r linux-x64
```

测试工程在 Linux 上同样可以 `dotnet test`(Headless + Skia,CI 的 `test-linux` 任务负责在
ubuntu-latest 上跑全量;需要 `libfontconfig1`)。Windows 专有测试(ElevatedNet、HostNetwork)整文件
按 `TALOS_WINDOWS` 条件编译排除。测试工程把 RID 以自定义属性 `TalosTargetRid` 传给 ProjectReference,
因为 SDK 给 ProjectReference 传属性时会剥掉 `RuntimeIdentifier`。

## 运行

开发阶段一律跑免安装目录里的那一份,不用 `dotnet run`,也不看 `bin\Debug`:

```powershell
.\tools\build.ps1 -NoZip                            # 刷新免安装目录(不压缩)
artifacts\TalosDesk-1.0.0-win-x64\TalosDesk.exe      # 双击或直接调,开发就开这个
```

理由:发给别人的和自己在看的必须是同一份布局。`bin\Debug` 依赖本机装好的 .NET 运行时,
一旦出现「我这儿好的、别人那儿打不开」,排查的永远不是当时看的那一份,先走一轮弯路。

编译本身仍是 `dotnet build`;纯逻辑验证看 `bin\` 的产物,看界面一律看免安装目录。

## 测试

```powershell
.\tools\test.ps1                  # 全量
.\tools\test.ps1 -Filter Proxy    # 只跑名字里带 Proxy 的
.\tools\test.ps1 -NoBuild         # 改的只是测试本身,不重编
```

单元测试不碰外网、也不读写 `%APPDATA%`:假 SOCKS5 / 假 HTTP 代理在本进程里起 TcpListener,
临时设备和代理档通过反射塞进单例、用完拿掉,免得验一次就往真实清单里留垃圾。

转发那三项要一个能冻结、能掐断的对端,靠 `tools/stub_ssh.py` 在本机起假 SSH 服务端起;
需要 python 与一个第三方 SSH 库,没装就空转算过(和实机测试一个路子),不把整套测试拖成红的。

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

## 代码约定

- 管道只吐字节,字节只解释成屏幕,屏幕只负责画;加颜色改 `VtScreen`,不动渲染控件。
- 色值只写在 `Themes/Dark.xaml`,XAML 里不写十六进制。
- 纯判定逻辑(重连节奏、心跳判死、列号映射)抽成纯函数,单测直接钉住。
- 界面上的入口与真实能力一致:有入口而暂未实现的,页面里如实写「未实现」,不拿假数据充数。

## RDP 诊断开关

RDP 协议层的探针开关统一收在 `RdpDiagnostics`,默认全关(`RdpDiagnosticsTests` 钉住默认值,改默认值会红);
环境变量形式的 `TALOS_GFX_OFF` / `TALOS_GFX_NO_AVC` / `TALOS_RDP_NO_HEAL` / `TALOS_GFX_TRACE` / `TALOS_GFX_NOACK` /
`TALOS_INPUT_FLAGS` / `TALOS_CS_EARLY_FLAGS` / `TALOS_FP_LEN` / `RDP_TAP` / `TALOSDESK_RDP_DUMP`
只用于 A/B 对照与排障,产品路径不设;清单与用途见 `docs/status.md`。
