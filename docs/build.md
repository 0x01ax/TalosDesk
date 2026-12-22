# 构建与发版

## 命令

```powershell
.\tools\build.ps1 -NoZip       # 只刷新免安装目录(开发阶段)
.\tools\build.ps1             # 免安装目录 + 同名 zip(分发用)
.\tools\build.ps1 -Setup       # 再加一个 TalosDesk-<版本>-setup.exe
.\tools\build-single.ps1      # 单文件加固版 TalosDesk-<版本>-single.exe
```

打包前会查进程占用:程序开着会直接报「先关掉再打包」,不会留下删一半的目录。

## 版本号

版本号统一为 `主版本.次版本.修订号` 三段,每段 1-2 位数字,最大 `99.99.99`;例如 `1.1.0`。
`1.0.100` 这类某一段超过两位数的版本号会被构建脚本拒绝。

## 免安装目录

免安装目录是真自包含发布(`dotnet publish -r win-x64 --self-contained true`):
运行时、Avalonia 框架程序集、`hostfxr` 连同 `TalosDesk.Avalonia.deps.json` 一起进目录,目标机不需要
预装 .NET 10。打包目标是 Avalonia 主线工程(`TalosDesk.Avalonia`);旧 WPF 壳源码已移除。

早先为了免下 runtime pack,做过「框架依赖发布 + 拷本机 shared 运行时 + 把 runtimeconfig
写成 includedFrameworks + 删 deps.json」的取巧布局。那套布局的 exe 仍是框架依赖版
apphost:工作目录正好等于程序目录时(双击就是这种)宿主会判断错模式,打印一段宿主用法
就退出,外面看就是「双击没反应」;换个工作目录启动才正常。已改为真自包含,不再走
那条路。

## 代码签名

`tools/sign.ps1` 在 `build.ps1` 签主程序、`make-setup.ps1` 签安装包时调用;
未配置凭据只打印「跳过签名」,不阻断普通构建。两种凭据任选其一:

- 证书文件:`TALOS_SIGN_CERT=C:\path\codesign.pfx`,可选 `TALOS_SIGN_PASSWORD`
- 证书库指纹:`TALOS_SIGN_THUMBPRINT=<SHA1 指纹>`

可选 `TALOS_SIGNTOOL`(指定 signtool.exe)、`TALOS_SIGN_TIMESTAMP`
(默认 `http://timestamp.digicert.com`,设为空串则不时间戳)。

## 持续集成

`.github/workflows/ci.yml` 在 push/PR 时跑两个任务:

- `test`(windows-latest):构建 Avalonia 主线并跑全量单元测试
- `test-linux`(ubuntu-latest):装 `libfontconfig1` 供 headless 渲染,构建 Avalonia 主线后在 Linux 上跑全量单元测试
  (Windows 专有测试按 `TALOS_WINDOWS` 编译期排除)

SSH/SFTP 桩测试依赖 Python paramiko(安装失败只影响相关用例,不阻断流水线)。

## 安装包

安装包是本工程自带的迷你安装器(`tools/installer/Setup.cs`,用系统里的 .NET Framework
编译器编译),载荷 zip 拼在 exe 末尾。装到 `%LOCALAPPDATA%\Programs\TalosDesk`,建桌面与
开始菜单快捷方式,写卸载项;卸载跑安装目录里的 `uninstall.cmd`。

要出压缩单文件,用 `-SingleFile`;第一次要能访问 NuGet 拉 runtime pack,之后走本地缓存。

## 单文件加固版

`tools/build-single.ps1`:自包含单文件 + Obfuscar 改名混淆,一个 exe 双击即用,
目标机不用装 .NET。流程是测试门禁 → 编译 → 混淆 bin 里的 TalosDesk.dll →
`publish --no-build` 把混淆后的 dll 打进单文件(顺序不能反)。

混淆规则在 `tools/obfuscar.xml`:只改纯逻辑命名空间(Ssh/Rdp/Terminal/Sessions/
Net/Remote/Vnc,918 个类型);UI 胶水层与 JSON 序列化类保留原名 —— BAML 按原名
引用 code-behind/x:Name/事件处理器,System.Text.Json 反射属性名读写磁盘,
这两类改名即坏。混淆映射落 `artifacts/obf-out/Mapping.txt`,排错留档不随包分发。

防护边界实话:改名抬高反编译阅读成本、单文件 bundle 抬高静态分析成本,
但不防决心破解(无反调试/防篡改/字符串加密,解包后 IL 仍可读);
要更强得上商业加固壳。单文件混淆版同样跑
`verify-t4.ps1 -Exe artifacts\single\TalosDesk.exe` 全量 44 项验收。

## 发版门禁

`build.ps1 -Setup` 成功后回写 `tools/VERSION.txt`,并做四项检查:

- 进程检查:程序在运行直接拒绝打包
- 测试门禁:全量单元测试必须全绿
- 版本号门禁:三段两位规则
- 发行物清洁检查:包内不得出现参考源码与第三方客户端
