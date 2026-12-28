# 打安装包 exe。
#
# 本机没有 Inno Setup / WiX,也没法联网装,所以用系统自带的 .NET Framework
# 编译器把 tools\installer\Setup.cs 编成一个小小的安装器,再把免安装目录压成
# zip 拼到它末尾。产物是单个 exe:双击就装,不需要预装 .NET 10。
#
#   .\tools\build.ps1 -Setup        先出免安装目录再打安装包(推荐)
#   .\tools\make-setup.ps1          假设免安装目录已经存在
param(
    [string]$Version = '1.0.0',
    [string]$SourceDir = '',
    [string]$ExeName = 'TalosDesk.Avalonia.exe',
    # build.ps1 刚打好的免安装 zip;传了就复用它当载荷,不再把整份载荷重压第二遍。
    [string]$ZipPath = ''
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d{1,2}\.\d{1,2}\.\d{1,2}$') {
    throw "版本号格式不对: '$Version'。规定为三段,每段 1-2 位数字,例如 1.1.0,最大 99.99.99。"
}

$desk = Split-Path $PSScriptRoot
$artifacts = Join-Path $desk 'artifacts'
$work = Join-Path $artifacts '_setup'
$stub = Join-Path $work 'TalosDeskSetup.exe'
$payload = Join-Path $work 'payload.zip'
$stage = Join-Path $work 'stage'
$target = Join-Path $artifacts "TalosDesk-$Version-setup.exe"
$csc = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not $SourceDir) { $SourceDir = Join-Path $artifacts "TalosDesk-$Version-win-x64" }
if (-not (Test-Path (Join-Path $SourceDir $ExeName))) { throw "没找到 $SourceDir\$ExeName,先跑 tools\build.ps1" }
if (-not (Test-Path $csc)) { throw "没找到 csc.exe: $csc" }

if (Test-Path $work) { Remove-Item $work -Recurse -Force }
New-Item -ItemType Directory -Path $work | Out-Null

Write-Host "== 编译安装器" -ForegroundColor Cyan
# 版本号写进源码,编译完就把临时源码删掉
$source = Join-Path $work 'Setup.cs'
(Get-Content (Join-Path $PSScriptRoot 'installer\Setup.cs') -Raw -Encoding UTF8).Replace('__VERSION__', $Version).Replace('__EXENAME__', $ExeName) |
    Set-Content $source -Encoding UTF8

# 安装器自身也带上新图标,下载到本地/资源管理器里看到的都是蓝底终端标
$appIcon = Join-Path $desk 'Assets\TalosDesk.ico'
& $csc /nologo /target:winexe /platform:anycpu /optimize+ /win32icon:$appIcon /out:$stub `
    /reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll /reference:System.IO.Compression.dll `
    /reference:System.IO.Compression.FileSystem.dll $source
if ($LASTEXITCODE -ne 0) { throw "csc 编译失败,退出码 $LASTEXITCODE" }

Write-Host "== 打载荷" -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$uninstall = Join-Path $PSScriptRoot 'installer\uninstall.cmd'
if ($ZipPath -and (Test-Path $ZipPath)) {
    # 复用免安装 zip(同一份源目录),只往里追加卸载脚本:快且内容一致。
    Copy-Item $ZipPath $payload -Force
    $archive = [IO.Compression.ZipFile]::Open($payload, [IO.Compression.ZipArchiveMode]::Update)
    try {
        $entry = $archive.CreateEntry('uninstall.cmd', [IO.Compression.CompressionLevel]::Optimal)
        $outStream = $entry.Open()
        try {
            $bytes = [IO.File]::ReadAllBytes($uninstall)
            $outStream.Write($bytes, 0, $bytes.Length)
        } finally { $outStream.Dispose() }
    } finally { $archive.Dispose() }
} else {
    New-Item -ItemType Directory -Path $stage | Out-Null
    Copy-Item (Join-Path $SourceDir '*') $stage -Force
    # 卸载脚本随安装目录落地,注册表里的 UninstallString 指向它
    Copy-Item $uninstall $stage -Force
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $payload, [IO.Compression.CompressionLevel]::Optimal, $false)
}

Write-Host "== 拼装 $([IO.Path]::GetFileName($target))" -ForegroundColor Cyan
$mark = [Text.Encoding]::ASCII.GetBytes('TALOSDESKPAYLOAD')
$stubBytes = [IO.File]::ReadAllBytes($stub)
$payloadLength = (New-Object IO.FileInfo $payload).Length

# 载荷流式拷到 exe 尾部,不把 50MB+ 的 zip 先整个读进内存。
$out = [IO.File]::Create($target)
try {
    $out.Write($stubBytes, 0, $stubBytes.Length)
    $out.Write($mark, 0, $mark.Length)
    $payloadStream = [IO.File]::OpenRead($payload)
    try { $payloadStream.CopyTo($out) } finally { $payloadStream.Dispose() }
    $len = [BitConverter]::GetBytes([int64]$payloadLength)
    $out.Write($len, 0, 8)
} finally {
    $out.Close()
}

Remove-Item $work -Recurse -Force

# 安装器 exe 同样尊重签名配置(未配置凭据时 sign.ps1 只提示跳过)。
& (Join-Path $PSScriptRoot 'sign.ps1') -Path $target
if ($LASTEXITCODE -ne 0) { throw "安装器签名失败,退出码 $LASTEXITCODE" }

$size = (Get-Item $target).Length / 1MB
Write-Host ("完成: {0} ({1:N1} MB)" -f $target, $size) -ForegroundColor Green
