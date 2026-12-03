# 发行物清洁断言。
#
# 【为什么需要】tools/ 下留着本地对照用的参考实现(Go 标准库、OpenSSH、UMAC),
# 以及第三方客户端 tvnviewer(TightVNC, GPLv2);ref/ 里是 Xray-core 片段(MPL-2.0)。
# 它们都不参与编译,也不该进发行物:一旦随包分发,就得单独提供其源码,
# 并声明它们不属于 Apache-2.0 的授权范围。
# 打包脚本靠这段断言,把「写在文档里的纪律」变成「出包时的硬门禁」。
#
# 用法: .\tools\check-release-clean.ps1 -Dir artifacts\TalosDesk-1.1.19-win-x64
param(
    [Parameter(Mandatory)][string]$Dir
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path $Dir)) { throw "发行目录不存在: $Dir" }

$root = (Resolve-Path $Dir).Path.TrimEnd('\')
$bad = Get-ChildItem $Dir -Recurse -File -Force | Where-Object {
    # 名字命中的:第三方客户端目录、取证目录,以及抓取失败留下的 "404: Not Found" 占位文件。
    $_.Name -match '(?i)tvnviewer|rdp_ref' -or $_.Name -like '404*Not Found*' -or
    # 扩展名命中的:参考源码与打包/说明类文件,发行物里只应有 exe/dll/json/资源。
    $_.Extension -in @('.c', '.h', '.go', '.etl', '.cer', '.py', '.ps1', '.cmd', '.md')
} | ForEach-Object { $_.FullName.Substring($root.Length + 1) }

if ($bad) {
    throw ("发行目录里出现参考源码或第三方客户端,拒绝出包:`n  " + ($bad -join "`n  ") +
           "`n它们只在本机做对照,见 THIRD-PARTY-NOTICES.md 的「发行纪律」。")
}

Write-Host "  发行物清洁: 未发现参考源码/第三方客户端" -ForegroundColor DarkGray
