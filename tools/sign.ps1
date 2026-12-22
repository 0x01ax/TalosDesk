# 给 Windows 产物签名。未配置签名凭据时只提示并跳过,不阻断普通构建。
#
# 两种配置任选其一:
#   1) 证书文件:  $env:TALOS_SIGN_CERT = 'C:\path\codesign.pfx'; $env:TALOS_SIGN_PASSWORD = '...'
#   2) 证书库指纹: $env:TALOS_SIGN_THUMBPRINT = '<SHA1 thumbprint>'
# 可选:
#   TALOS_SIGNTOOL      signtool.exe 路径(缺省从 PATH / Windows Kits 里找)
#   TALOS_SIGN_TIMESTAMP RFC3161 时间戳地址(缺省 http://timestamp.digicert.com;设为空串则不时间戳)
param(
    [Parameter(Mandatory = $true)]
    [string[]]$Path
)

$ErrorActionPreference = 'Stop'

$cert = $env:TALOS_SIGN_CERT
$thumbprint = $env:TALOS_SIGN_THUMBPRINT
if ([string]::IsNullOrWhiteSpace($cert) -and [string]::IsNullOrWhiteSpace($thumbprint)) {
    Write-Host "== 跳过签名(未设置 TALOS_SIGN_CERT / TALOS_SIGN_THUMBPRINT)" -ForegroundColor DarkGray
    return
}

$signtool = $env:TALOS_SIGNTOOL
if ([string]::IsNullOrWhiteSpace($signtool)) {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        $signtool = $cmd.Source
    } else {
        $root = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
        if (Test-Path $root) {
            $signtool = Get-ChildItem $root -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
                Where-Object { $_.FullName -match '\\x64\\' } |
                Sort-Object FullName -Descending |
                Select-Object -First 1 -ExpandProperty FullName
        }
    }
}
if ([string]::IsNullOrWhiteSpace($signtool) -or -not (Test-Path $signtool)) {
    throw "已配置签名凭据但找不到 signtool.exe;请安装 Windows SDK 或设置 TALOS_SIGNTOOL"
}
if (-not [string]::IsNullOrWhiteSpace($cert) -and -not (Test-Path $cert)) {
    throw "签名证书文件不存在: $cert"
}

$timestamp = if ($null -eq $env:TALOS_SIGN_TIMESTAMP) { 'http://timestamp.digicert.com' } else { $env:TALOS_SIGN_TIMESTAMP }

foreach ($file in $Path) {
    if (-not (Test-Path $file)) {
        throw "待签名文件不存在: $file"
    }

    $args = @('sign', '/fd', 'SHA256')
    if (-not [string]::IsNullOrWhiteSpace($cert)) {
        $args += @('/f', $cert)
        if (-not [string]::IsNullOrWhiteSpace($env:TALOS_SIGN_PASSWORD)) {
            $args += @('/p', $env:TALOS_SIGN_PASSWORD)
        }
    } else {
        $args += @('/sha1', $thumbprint)
    }
    if (-not [string]::IsNullOrWhiteSpace($timestamp)) {
        $args += @('/tr', $timestamp, '/td', 'SHA256')
    }
    $args += $file

    Write-Host "== 签名 $(Split-Path $file -Leaf)" -ForegroundColor Cyan
    & $signtool @args
    if ($LASTEXITCODE -ne 0) {
        throw "signtool 签名失败($file),退出码 $LASTEXITCODE"
    }
}
