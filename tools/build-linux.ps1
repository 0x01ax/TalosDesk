# Talos Desk Linux 交叉发布脚本(在 Windows 上执行)。
#
#   .\tools\build-linux.ps1                     出 linux-x64 自包含目录 + tar.gz
#   .\tools\build-linux.ps1 -Runtime linux-arm64 出 arm64
#   .\tools\build-linux.ps1 -NoZip              只组装目录,不打 tar.gz
#
# 产物在 artifacts\TalosDesk-<version>-linux-<arch>\ 与同名 .tar.gz:
#   TalosDesk             单文件可执行体(内含裁剪后的 .NET 10 运行时与全部托管/native 程序集,
#                         首次运行把 native 库解压到 ~/.net)
#   TalosDesk.desktop     桌面入口模板(install.sh 会把 @INSTALL_DIR@ 换成真实路径)
#   TalosDesk.png         应用图标(从 Assets\TalosDesk.ico 里取 256x256 的内嵌 PNG 帧)
#   install.sh            免 root 安装到 ~/.local/share/talosdesk 并写桌面入口
#
# 第一次要能连 NuGet 下 linux runtime pack(下过之后进 ~\.nuget\packages 缓存,
# 之后离线也能打包)。Linux 机器上直接构建用 tools\build-linux.sh。
param(
    [ValidateSet('linux-x64', 'linux-arm64')]
    [string]$Runtime = 'linux-x64',
    # 不传就复用 tools/VERSION.txt 里记的版本。
    [string]$Version = '',
    [switch]$NoZip
)

$ErrorActionPreference = 'Stop'

# 本机还原 NuGet 的三个已知坑(与开发机上的经验一致):
#   NO_PROXY 不绕过本地代理/证书吊销连不上 nuget.org;离线吊销检查与签名校验避免还原卡死。
$env:NO_PROXY = 'api.nuget.org,.nuget.org'
$env:no_proxy = 'api.nuget.org,.nuget.org'
$env:NUGET_CERT_REVOCATION_MODE = 'offline'
$env:DOTNET_NUGET_SIGNATURE_VERIFICATION = 'false'

$desk = Split-Path $PSScriptRoot
$versionFile = Join-Path $PSScriptRoot 'VERSION.txt'
if ($Version -eq '' -and (Test-Path $versionFile)) { $Version = (Get-Content $versionFile -Raw).Trim() }
if ($Version -eq '') { throw "缺少版本号:tools\VERSION.txt 不存在,也没有传 -Version" }
if ($Version -notmatch '^\d{1,2}\.\d{1,2}\.\d{1,2}$') {
    throw "版本号格式不对: '$Version'。规定为三段,每段 1-2 位数字,例如 1.1.65。"
}

$arch = $Runtime -replace '^linux-', ''
$artifacts = Join-Path $desk 'artifacts'
$publish = Join-Path $artifacts "publish-$Runtime"
$name = "TalosDesk-$Version-linux-$arch"
$out = Join-Path $artifacts $name
$tarball = Join-Path $artifacts "$name.tar.gz"
$appProject = Join-Path $desk 'TalosDesk.Avalonia\TalosDesk.Avalonia.csproj'

Write-Host "== 发布 $Version ($Runtime)" -ForegroundColor Cyan
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }

# 参数逐项加括号:PowerShell 里逗号优先级比 + 高,不加括号会粘成一个参数(见 tools\build.ps1)。
$verArgs = @(
    ('-p:Version=' + $Version),
    '-p:IncludeSourceRevisionInInformationalVersion=false',
    '-p:DebugType=None',
    '-p:DebugSymbols=false'
)

& dotnet publish $appProject -c Release -r $Runtime --self-contained true @verArgs -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败,退出码 $LASTEXITCODE" }

Write-Host "== 组装 $name" -ForegroundColor Cyan
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Path $out | Out-Null
Copy-Item (Join-Path $publish '*') $out -Force
Get-ChildItem $out -Filter '*.pdb' -Recurse | Remove-Item -Force -ErrorAction SilentlyContinue

# apphost 改名成 TalosDesk:里面的目标程序集名是编译时烙进去的,改可执行文件名照常启动。
$appHost = Join-Path $out 'TalosDesk.Avalonia'
if (-not (Test-Path $appHost)) { throw "发布目录里找不到 apphost: $appHost" }
Move-Item $appHost (Join-Path $out 'TalosDesk') -Force
# 图标与 Windows 安装器用的 ico 不进 Linux 包。
Get-ChildItem $out -Filter 'TalosDesk.ico' | Remove-Item -Force -ErrorAction SilentlyContinue

# ---- 图标:从 ico 里取最大的内嵌 PNG 帧 ----
$icoPath = Join-Path $desk 'Assets\TalosDesk.ico'
$pngPath = Join-Path $out 'TalosDesk.png'
$icoBytes = [IO.File]::ReadAllBytes($icoPath)
$icoCount = [BitConverter]::ToUInt16($icoBytes, 4)
$bestSize = -1
$bestOffset = 0
$bestLength = 0
for ($i = 0; $i -lt $icoCount; $i++) {
    $entry = 6 + $i * 16
    $width = [int]$icoBytes[$entry]
    if ($width -eq 0) { $width = 256 }
    $size = [BitConverter]::ToUInt32($icoBytes, $entry + 8)
    $offset = [BitConverter]::ToUInt32($icoBytes, $entry + 12)
    # 只认 PNG 帧(89 50 4E 47);老式 BMP 帧要另做转换,当前图标全是 PNG。
    if ($icoBytes[$offset] -eq 0x89 -and $icoBytes[$offset + 1] -eq 0x50 -and
        $icoBytes[$offset + 2] -eq 0x4E -and $icoBytes[$offset + 3] -eq 0x47 -and
        $width -gt $bestSize) {
        $bestSize = $width
        $bestOffset = $offset
        $bestLength = $size
    }
}
if ($bestSize -lt 0) { throw "Assets\TalosDesk.ico 里没有内嵌 PNG 帧,无法生成 Linux 图标" }
$pngBytes = New-Object byte[] $bestLength
[Array]::Copy($icoBytes, $bestOffset, $pngBytes, 0, $bestLength)
[IO.File]::WriteAllBytes($pngPath, $pngBytes)
Write-Host "图标: 取 $($bestSize)x$($bestSize) 帧 -> TalosDesk.png ($bestLength 字节)" -ForegroundColor DarkGray

# ---- 桌面入口模板与安装脚本(UTF-8 无 BOM, LF 换行) ----
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$desktopText = @(
    '[Desktop Entry]'
    'Type=Application'
    'Name=TalosDesk'
    'Name[zh_CN]=Talos Desk'
    'Comment=SSH / SFTP / Telnet / 串口 / VNC / RDP 与隧道管理'
    'Comment[zh_CN]=远程连接与终端工作台'
    'Exec=@INSTALL_DIR@/TalosDesk'
    'Icon=@INSTALL_DIR@/TalosDesk.png'
    'Terminal=false'
    'Categories=Network;Development;Utility;'
    'StartupNotify=true'
) -join "`n"
[IO.File]::WriteAllText((Join-Path $out 'TalosDesk.desktop'), $desktopText + "`n", $utf8NoBom)

$installText = @(
    '#!/bin/sh'
    '# TalosDesk Linux 安装脚本(不需要 root)。'
    '#'
    '# 用法:在解压出来的目录里执行 sh install.sh'
    '# 会把程序复制到 $XDG_DATA_HOME/talosdesk(缺省 ~/.local/share/talosdesk),'
    '# 写桌面入口 ~/.local/share/applications/talosdesk.desktop,'
    '# 并在 ~/.local/bin/talosdesk 建软链。'
    'set -eu'
    ''
    'HERE=$(cd "$(dirname "$0")" && pwd)'
    'DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}'
    'DEST="$DATA_HOME/talosdesk"'
    'APPS="$DATA_HOME/applications"'
    'BIN="$HOME/.local/bin"'
    ''
    '# 旧版本还在跑时覆盖可执行体会 Text file busy,先拦下来。'
    'if pgrep -x TalosDesk >/dev/null 2>&1; then'
    '    echo "TalosDesk 正在运行,请先退出后再安装。" >&2'
    '    exit 1'
    'fi'
    ''
    'echo "安装到 $DEST"'
    'mkdir -p "$APPS" "$BIN"'
    ''
    '# 从目标目录里重复安装时不要自己拷自己。'
    '# 覆盖安装时先清空安装目录:1.1.79 及以前是多文件目录(200+ 个 dll/so),'
    '# 旧文件不清会在单文件版目录里残留;用户数据在 ~/.local/share/TalosDesk,不在这里。'
    'if [ "$HERE" != "$DEST" ]; then'
    '    rm -rf "$DEST"'
    '    mkdir -p "$DEST"'
    '    cp -R "$HERE"/. "$DEST"/'
    'fi'
    'chmod +x "$DEST/TalosDesk" "$DEST/install.sh"'
    ''
    'sed "s|@INSTALL_DIR@|$DEST|g" "$DEST/TalosDesk.desktop" > "$APPS/talosdesk.desktop"'
    'ln -sf "$DEST/TalosDesk" "$BIN/talosdesk"'
    ''
    'echo "完成:在应用菜单里找 TalosDesk,或在终端执行 talosdesk(需 ~/.local/bin 在 PATH 里)。"'
) -join "`n"
[IO.File]::WriteAllText((Join-Path $out 'install.sh'), $installText + "`n", $utf8NoBom)

# ---- 产物完整性校验 ----
# Linux 发布在 csproj 里开了 PublishTrimmed(partial) + PublishSingleFile:
# 目录里应该只有 4 个文件,散件 *.dll / *.so 一个都不应该有。
$required = @(
    'TalosDesk',
    'TalosDesk.desktop',
    'TalosDesk.png',
    'install.sh'
)
$missing = @($required | Where-Object { -not (Test-Path (Join-Path $out $_)) })
if ($missing.Count -gt 0) { throw "发布目录缺文件: $($missing -join ', ')" }
$singleMB = (Get-Item (Join-Path $out 'TalosDesk')).Length / 1MB
if ($singleMB -lt 20) {
    throw ("TalosDesk 只有 {0:N1} MB,单文件发布可能没生效(csproj 里的 PublishSingleFile/PublishTrimmed 被覆盖?)" -f $singleMB)
}
$loose = @(Get-ChildItem $out -File | Where-Object { $_.Extension -in '.dll', '.so' -or $_.Name -match '\.so\.' })
if ($loose.Count -gt 0) {
    throw "单文件发布失效:目录里出现了散件: $((($loose | Select-Object -First 10).Name) -join ', ')"
}
$windowsLeak = Get-ChildItem $out -Filter 'TalosDesk.Platform.Windows.*' -ErrorAction SilentlyContinue
if ($windowsLeak) { throw "Linux 发布目录里混进了 Windows 平台程序集: $($windowsLeak.Name -join ', ')" }
Write-Host ("校验通过: {0} 个清单文件齐全,单文件 {1:N1} MB,无散件" -f $required.Count, $singleMB) -ForegroundColor DarkGray

if ($NoZip) {
    Write-Host "== 跳过压缩(-NoZip)" -ForegroundColor DarkGray
    Write-Host "完成: $out" -ForegroundColor Green
    exit 0
}

Write-Host "== 压缩 $name.tar.gz" -ForegroundColor Cyan
if (Test-Path $tarball) { Remove-Item $tarball -Force }

# Windows 上 tar.exe(bsdtar) 不认住可执行位,打出来 TalosDesk 是 0666、gz 里解不出 ./TalosDesk。
# 有 Python 就用标准库 tarfile 逐个写头并显式给 0755;没有才退回 bsdtar 并提示 chmod。
$tarScript = @'
import os
import sys
import tarfile

src, dest, base = sys.argv[1], sys.argv[2], sys.argv[3]
exec_files = {'TalosDesk', 'install.sh'}

with tarfile.open(dest, 'w:gz') as tf:
    for root, dirs, files in os.walk(src):
        dirs.sort()
        files.sort()
        rel_root = os.path.relpath(root, src)
        arc_dir = base if rel_root == '.' else base + '/' + rel_root.replace(os.sep, '/')
        info = tarfile.TarInfo(arc_dir)
        info.type = tarfile.DIRTYPE
        info.mode = 0o755
        info.mtime = int(os.path.getmtime(root))
        info.uid = 0
        info.gid = 0
        info.uname = ''
        info.gname = ''
        tf.addfile(info)
        for name in files:
            full = os.path.join(root, name)
            rel = name if rel_root == '.' else rel_root.replace(os.sep, '/') + '/' + name
            info = tarfile.TarInfo(base + '/' + rel)
            info.size = os.path.getsize(full)
            info.mode = 0o755 if rel in exec_files else 0o644
            info.mtime = int(os.path.getmtime(full))
            info.uid = 0
            info.gid = 0
            info.uname = ''
            info.gname = ''
            with open(full, 'rb') as fp:
                tf.addfile(info, fp)
'@

$python = Get-Command python -ErrorAction SilentlyContinue
$tarred = $false
if ($python) {
    & $python.Source -c $tarScript $out $tarball $name
    if ($LASTEXITCODE -eq 0 -and (Test-Path $tarball)) {
        $tarred = $true
    } else {
        Write-Warning "Python 打包失败(退出码 $LASTEXITCODE),退回 tar.exe"
    }
}
if (-not $tarred) {
    Write-Warning "没有可用的 Python:改用 tar.exe 打包,解压后需要 chmod +x TalosDesk install.sh(或直接 sh install.sh)。"
    & tar -czf $tarball -C $artifacts $name
    if ($LASTEXITCODE -ne 0) { throw "tar 打包失败,退出码 $LASTEXITCODE" }
}

$size = (Get-ChildItem $tarball).Length / 1MB
Write-Host ("完成: {0} ({1:N1} MB)" -f $tarball, $size) -ForegroundColor Green
Write-Host "目录: $out" -ForegroundColor DarkGray
