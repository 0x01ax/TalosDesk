# Talos Desk 打包脚本。
#
#   .\tools\build.ps1              出免安装目录 + zip:自包含,目标机不用装 .NET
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
    [string]$Version = '1.0.0'
)

$ErrorActionPreference = 'Stop'

$desk = Split-Path $PSScriptRoot
$artifacts = Join-Path $desk 'artifacts'
$publish = Join-Path $artifacts 'publish'
$name = "TalosDesk-$Version-win-x64"
$out = Join-Path $artifacts $name
$zip = Join-Path $artifacts "$name.zip"

Write-Host "== 发布 $Version" -ForegroundColor Cyan
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

if ($SingleFile) {
    & dotnet publish $desk -c Release -r win-x64 --self-contained true `
        -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true -o $publish --nologo
} else {
    & dotnet publish $desk -c Release -r win-x64 --self-contained true -o $publish --nologo
}
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败,退出码 $LASTEXITCODE" }

Write-Host "== 组装 $name" -ForegroundColor Cyan
# 目录里的 exe/dll 被占用时 Remove-Item 会直接报错,而且报得很难看懂。先查一遍给人话说清楚。
$running = Get-Process TalosDesk -ErrorAction SilentlyContinue
if ($running) {
    throw "TalosDesk 还在运行(pid=$($running.Id -join ',')),先关掉再打包:免安装目录的文件被占用会删不掉"
}
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null
Copy-Item (Join-Path $publish '*') $out -Force
Remove-Item (Join-Path $out 'TalosDesk.pdb') -Force -ErrorAction SilentlyContinue

if ($NoZip) {
    Write-Host "== 跳过压缩(-NoZip,开发阶段直接跑目录里的 exe)" -ForegroundColor DarkGray
    Write-Host "完成: $out" -ForegroundColor Green
} else {
    Write-Host "== 压缩 $name.zip" -ForegroundColor Cyan
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zip -CompressionLevel Optimal

    $size = (Get-ChildItem $zip).Length / 1MB
    Write-Host ("完成: {0} ({1:N1} MB)" -f $zip, $size) -ForegroundColor Green
}

if ($Setup) {
    & (Join-Path $PSScriptRoot 'make-setup.ps1') -Version $Version -SourceDir $out
}
