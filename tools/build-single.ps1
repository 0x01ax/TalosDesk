# Talos Desk 单文件加固版打包。
#
#   .\tools\build-single.ps1                 版本号复用 tools/VERSION.txt
#   .\tools\build-single.ps1 -Version 1.0.93 指定版本号
#
# 出 artifacts\TalosDesk-<版本>-single.exe:自包含单文件 + Obfuscar 改名混淆。
# 双击即用:目标机不用装 .NET,exe 旁边不需要任何伴随文件。
# (WPF 的个别原生库运行时自解压到 %TEMP%\.net,用户视角仍是「一个 exe」。)
#
# 流程:进程门禁 → 测试门禁 → build → 混淆 bin 里的 TalosDesk.dll
#       (白名单见 tools\obfuscar.xml:UI/序列化命名空间保留原名)
#       → publish --no-build 单文件 bundling(把混淆后的 dll 打进 exe)。
# 顺序不能反:先 bundle 再混淆就碰不到 dll 了;先混淆再 build 会被编译覆盖。
#
# 防护边界(实话):改名混淆抬高反编译阅读成本,单文件 bundle 抬高静态分析成本。
# 不防决心破解:Obfuscar 没有反调试/防篡改/字符串加密,IL 仍在 bundle 里,
# 解包后仍可读。要更强得上商业壳(.NET Reactor / VMProtect 一类),那是另一笔钱。
param(
    [string]$Version = ''
)

$ErrorActionPreference = 'Stop'

$desk = Split-Path $PSScriptRoot
$versionFile = Join-Path $PSScriptRoot 'VERSION.txt'
if ($Version -eq '') { $Version = (Get-Content $versionFile -Raw).Trim() }
if ($Version -notmatch '^\d{1,2}\.\d{1,2}\.\d{1,2}$') {
    throw "版本号格式不对: '$Version'。规定为三段,每段 1-2 位数字,例如 1.1.0,最大 99.99.99。"
}
try { [version]$Version | Out-Null } catch { throw "版本号格式不对: '$Version'" }

# 进程门禁:混淆要覆盖 bin 里的 dll,发布要删旧输出,进程占着文件就全卡住。
$running = Get-Process TalosDesk -ErrorAction SilentlyContinue
if ($running) {
    throw "TalosDesk 还在运行(pid=$($running.Id -join ',')),先关掉再打包"
}

Write-Host "== 测试门禁" -ForegroundColor Cyan
& dotnet test (Join-Path $desk 'TalosDesk.Tests\TalosDesk.Tests.csproj') --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'dotnet test 失败(见上方输出),打包中止' }

$bin = Join-Path $desk 'bin\Release\net10.0-windows\win-x64'
$verArgs = @(('-p:Version=' + $Version), '-p:IncludeSourceRevisionInInformationalVersion=false')

Write-Host "== 编译 $Version" -ForegroundColor Cyan
& dotnet build $desk -c Release -r win-x64 --self-contained true @verArgs --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet build 失败' }

Write-Host "== 混淆(Obfuscar,规则见 tools\obfuscar.xml)" -ForegroundColor Cyan
$obfOut = Join-Path $desk 'artifacts\obf-out'
if (Test-Path $obfOut) { Remove-Item $obfOut -Recurse -Force }
& obfuscar.console (Join-Path $PSScriptRoot 'obfuscar.xml')
if ($LASTEXITCODE -ne 0) { throw 'obfuscar 失败' }
# 混淆产物覆盖回 bin,下一步 publish --no-build 才会把它打进单文件。
Copy-Item (Join-Path $obfOut 'TalosDesk.dll') (Join-Path $bin 'TalosDesk.dll') -Force

Write-Host "== 单文件 bundling" -ForegroundColor Cyan
$single = Join-Path $desk 'artifacts\single'
if (Test-Path $single) { Remove-Item $single -Recurse -Force }
& dotnet publish $desk -c Release -r win-x64 --self-contained true --no-build `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true @verArgs -o $single --nologo
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish 失败' }
# pdb 是混淆前的旧符号,带着误导排错,去掉。
Remove-Item (Join-Path $single 'TalosDesk.pdb') -Force -ErrorAction SilentlyContinue

# 发行物清洁门禁:参考源码与第三方客户端不许随包走(理由见 tools\check-release-clean.ps1)。
& (Join-Path $PSScriptRoot 'check-release-clean.ps1') -Dir $single

$dest = Join-Path $desk "artifacts\TalosDesk-$Version-single.exe"
Copy-Item (Join-Path $single 'TalosDesk.exe') $dest -Force
$size = (Get-Item $dest).Length / 1MB
Write-Host ("完成: {0} ({1:N1} MB)" -f $dest, $size) -ForegroundColor Green
Write-Host '混淆映射: artifacts\obf-out\Mapping.txt(排错留档,别随包分发)' -ForegroundColor DarkGray