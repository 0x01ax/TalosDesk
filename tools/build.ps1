# Talos Desk 打包脚本。
#
#   .\tools\build.ps1              出免安装目录 + zip:自包含,目标机不用装 .NET(发布 Avalonia 主线)
#   .\tools\build.ps1 -NoZip       只刷新免安装目录,不压缩(开发阶段用这个)
#   .\tools\build.ps1 -Setup        顺带出安装包 exe(见 tools\make-setup.ps1)
#   .\tools\build.ps1 -SingleFile   单文件自包含(启动先解压,慢一些)
#
# 为什么必须真自包含:
# 以前的做法是「框架依赖发布 + 把本机共享运行时拷进同一目录 + runtimeconfig 改成
# includedFrameworks」,好处是不用下 runtime pack。但那样 exe 还是框架依赖版 apphost,
# 工作目录正好等于程序目录时(双击启动就是这种情况)宿主会判断错模式,直接打印一份
# 宿主用法就退出,外面看就是「双击没反应」。自包含发布出来的 apphost 没有这个问题。
#
# 代价:第一次要能从 NuGet 拉到 runtime pack(拉过之后在 ~\.nuget\packages 里有缓存,
# 之后离线也能打包)。
param(
    [switch]$SingleFile,
    [switch]$Setup,
    [switch]$NoZip,
    # 不传版本号就复用 tools/VERSION.txt 里记的版本(日常开发构建);
    # -Setup 出包时必须显式传一个比记录值大的新版本,脚本成功后会把它写回。
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'

$desk = Split-Path $PSScriptRoot
$versionFile = Join-Path $PSScriptRoot 'VERSION.txt'
$lastVersion = '0.0.0'
if (Test-Path $versionFile) { $lastVersion = (Get-Content $versionFile -Raw).Trim() }
if ($Version -eq '') { $Version = $lastVersion }

# 版本号门禁:统一为三段,每段 1-2 位数字(最大 99.99.99)。
# 旧 VERSION.txt 可能留有 1.0.100 这类历史值,只用于大小比较,不阻止新版本纠正格式。
if ($Version -notmatch '^\d{1,2}\.\d{1,2}\.\d{1,2}$') {
    throw "版本号格式不对: '$Version'。规定为三段,每段 1-2 位数字,例如 1.1.0,最大 99.99.99。"
}
try { $parsedVersion = [version]$Version } catch { throw "版本号格式不对: '$Version'" }
try { $parsedLast = [version]$lastVersion } catch { $parsedLast = [version]'0.0.0' }
if ($Setup -and $parsedVersion -le $parsedLast) {
    throw "版本号 $Version 不大于上次打包的 $lastVersion(tools/VERSION.txt 记录)。递增后重打: .\tools\build.ps1 -Setup -Version <新版本>"
}
$artifacts = Join-Path $desk 'artifacts'
$name = "TalosDesk-$Version-win-x64"
$out = Join-Path $artifacts $name
$zip = Join-Path $artifacts "$name.zip"
# 桌面主线是 Avalonia 壳(WPF 兼容壳源码已移除)。
$appProject = Join-Path $desk 'TalosDesk.Avalonia\TalosDesk.Avalonia.csproj'
$exeName = 'TalosDesk.Avalonia.exe'

# 进程门禁放最前:以前放在测试+发布之后,进程没停时先白跑几分钟
# 全量测试和自包含发布才报错 —— 现在秒报,不浪费一轮编译。
$outputPrefix = [IO.Path]::GetFullPath($out).TrimEnd('\') + '\'
$running = @(Get-Process -Name 'TalosDesk','TalosDesk.Avalonia' -ErrorAction SilentlyContinue | Where-Object {
    # 其它已安装版本不占用本次发行目录；取不到路径时仍保守阻止覆盖。
    -not $_.Path -or $_.Path.StartsWith($outputPrefix, [StringComparison]::OrdinalIgnoreCase)
})
if ($running.Count -gt 0) {
    throw "TalosDesk 还在运行(pid=$($running.Id -join ',')),先关掉再打包:免安装目录的文件被占用会删不掉"
}

Write-Host "== 测试门禁" -ForegroundColor Cyan
# 打包前必须全绿:发布包带着坏测试出去,比晚发一天代价大。
# 发布门禁与发行物统一用 Release,独立输出避免开发构建和编译器占用文件。
& dotnet test (Join-Path $desk 'TalosDesk.Tests\TalosDesk.Tests.csproj') -c Release `
    --artifacts-path (Join-Path $artifacts 'release-check') -m:1 -p:UseSharedCompilation=false `
    --logger "trx;LogFileName=release-$Version.trx" --nologo -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet test 失败(见上方输出),打包中止" }

Write-Host "== 发布 $Version" -ForegroundColor Cyan
# 直接发布到最终目录,不再经 artifacts\publish 中转再整目录拷一份(省一遍 50MB+ 复制)。
if (Test-Path $out) { Remove-Item $out -Recurse -Force }

# -p:Version 把版本号烙进程序集:状态栏显示、exe 属性、安装包写的 version.txt 才对得上。
# IncludeSourceRevisionInInformationalVersion=false 去掉 informational version 的 +commit 后缀。
#
# 【必须给每项加括号】PowerShell 里逗号的优先级比 + 高,
# 所以写成 @('-p:Version=' + $Version, '-p:X=false') 会被解析成
# '-p:Version=' + (数组) —— 数组被 ToString 拼成 "1.0.13 -p:X=false",
# 两个参数粘成一个,MSBuild 于是把 "1.0.13 -p:X=false" 当版本号,直接报
# 「不是有效的版本字符串」。
$verArgs = @(
    ('-p:Version=' + $Version),
    '-p:IncludeSourceRevisionInInformationalVersion=false',
    # 发布包不带调试符号:托管 pdb 不生成,原生库自带的 pdb 在组装时一并清掉。
    '-p:DebugType=None',
    '-p:DebugSymbols=false'
)

if ($SingleFile) {
    & dotnet publish $appProject -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true @verArgs -o $out --nologo
} else {
    & dotnet publish $appProject -c Release -r win-x64 --self-contained true @verArgs -o $out --nologo
}
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败,退出码 $LASTEXITCODE" }

Write-Host "== 组装 $name" -ForegroundColor Cyan
# 安装包/免安装目录都不需要调试符号:SkiaSharp / HarfBuzzSharp 原生库自带的 pdb 单个就几十 MB。
Get-ChildItem $out -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

# 配置了签名凭据就给主程序签名(未配置只提示跳过),必须在压缩与清洁检查之前完成。
& (Join-Path $PSScriptRoot 'sign.ps1') -Path (Join-Path $out $exeName)
if ($LASTEXITCODE -ne 0) { throw "签名失败,退出码 $LASTEXITCODE" }

# 发行物清洁门禁:参考源码与第三方客户端不许随包走(理由见 tools\check-release-clean.ps1)。
& (Join-Path $PSScriptRoot 'check-release-clean.ps1') -Dir $out

if ($NoZip) {
    Write-Host "== 跳过压缩(-NoZip,开发阶段直接跑目录里的 exe)" -ForegroundColor DarkGray
    Write-Host "完成: $out" -ForegroundColor Green
} else {
    Write-Host "== 压缩 $name.zip" -ForegroundColor Cyan
    if (Test-Path $zip) { Remove-Item $zip -Force }
    # 用 .NET 原生 ZipFile 直接压目录:比 Compress-Archive 逐项过管道的 cmdlet 快一截。
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($out, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)

    $size = (Get-ChildItem $zip).Length / 1MB
    Write-Host ("完成: {0} ({1:N1} MB)" -f $zip, $size) -ForegroundColor Green
}

if ($Setup) {
    # 有 zip 就交给安装器复用,不再把整份载荷重压第二遍。
    $setupArgs = @{ Version = $Version; SourceDir = $out; ExeName = $exeName }
    if (-not $NoZip) { $setupArgs['ZipPath'] = $zip }
    & (Join-Path $PSScriptRoot 'make-setup.ps1') @setupArgs
    Set-Content -Path $versionFile -Value $Version -Encoding ascii
    Write-Host "== tools/VERSION.txt 已记为 $Version(随本次发布一起提交)" -ForegroundColor DarkGray
}
