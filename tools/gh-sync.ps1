# 经 GitHub REST API 把本地 HEAD 同步到 github main,并建 vX.Y.Z 发行版、上传发布产物
# (Windows 两件套 + artifacts 里现有的 Linux tar.gz)。
#
# 用法: .\tools\gh-sync.ps1 -Version 1.1.76 [-NotesFile artifacts\release-1.1.76.md] [-BaseCommit <sha>] [-Parallel 6]
# 前置: 本地已提交、Gitee 已推送、artifacts\TalosDesk-<v>-{setup.exe,win-x64.zip} 与 release-<v>.md 已就绪。
# Linux 包可选:先跑过 tools\build-linux.ps1 的 TalosDesk-<v>-linux-{x64,arm64}.tar.gz 存在就一并上传。
#
# 为什么走 REST API: github.com:443 被重置时 git push 不可达,而 api.github.com / uploads.github.com 可用。
# GitHub 上早先的提交是 API 生成的孪生提交(同 tree 不同 hash),所以基线校验比对 tree 而不是 commit sha,
# 新 commit 的父取远端 main 当前 sha。将来能直连时 git fetch github 对齐即可。
#
# 提速点: 建 blob 与上传两件套都并发跑(默认 6 路),不再一个文件等一个 RTT;
# 临时 body/工作文件集中在 artifacts\_gh-sync-<v>,结束即清。
param(
    [Parameter(Mandatory)][string]$Version,
    [string]$Owner = '0x01ax',
    [string]$Repo = 'TalosDesk',
    [string]$NotesFile = '',
    [string]$BaseCommit = '',
    [int]$Parallel = 6,
    [switch]$CodeOnly,
    [switch]$ReleaseOnly,
    [switch]$CheckCi,
    [switch]$WaitCi
)

$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
# 大文件上传: 关闭 Expect: 100-continue, 放开并发连接上限(默认 2 路会把并发上传串行化)。
[Net.ServicePointManager]::Expect100Continue = $false
[Net.ServicePointManager]::DefaultConnectionLimit = [Math]::Max(16, $Parallel + 4)
if ($Version -notmatch '^\d{1,2}\.\d{1,2}\.\d{1,2}$') { throw "版本号格式不对: '$Version'" }

$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
if (-not $NotesFile) { $NotesFile = Join-Path $artifacts "release-$Version.md" }

$assets = @(
    (Join-Path $artifacts "TalosDesk-$Version-setup.exe"),
    (Join-Path $artifacts "TalosDesk-$Version-win-x64.zip")
)
# Linux 包可选:先跑过 tools\build-linux.ps1 的就把两个架构的 tar.gz 一并传上去。
foreach ($rid in @('linux-x64', 'linux-arm64')) {
    $linux = Join-Path $artifacts "TalosDesk-$Version-$rid.tar.gz"
    if (Test-Path $linux) { $assets += $linux }
}
# 代码签名公钥证书可选:存在就一并上传,供用户导入信任自签名证书。
$codesignCert = Join-Path $artifacts "TalosDesk-$Version-codesign.cer"
if (Test-Path $codesignCert) { $assets += $codesignCert }
if (($CodeOnly -and ($ReleaseOnly -or $CheckCi)) -or ($CheckCi -and $ReleaseOnly)) { throw 'CodeOnly、ReleaseOnly 与 CheckCi 不能同时使用' }
if ($WaitCi -and -not ($CheckCi -or $ReleaseOnly)) { throw 'WaitCi 仅用于 CheckCi 或 ReleaseOnly' }
if (-not ($CodeOnly -or $CheckCi)) {
    foreach ($path in $assets) {
        if (-not (Test-Path $path)) { throw "缺少发布产物: $path(先跑 tools\build.ps1 -Setup -Version $Version)" }
    }
    if (-not (Test-Path $NotesFile)) { throw "缺少发行说明: $NotesFile" }
}

$LocalCommit = (git -C $root rev-parse HEAD).Trim()
if (-not $BaseCommit) { $BaseCommit = (git -C $root rev-parse HEAD~1).Trim() }
$LocalTree = (git -C $root rev-parse 'HEAD^{tree}').Trim()
Write-Host "version=$Version local=$LocalCommit base=$BaseCommit tree=$LocalTree"

$env:GIT_TERMINAL_PROMPT = '0'; $env:GCM_INTERACTIVE = 'never'
$credInput = "protocol=https`nhost=github.com`n`n"
function Get-CredPassword($lines) {
    return ((($lines | Where-Object { $_ -like 'password=*' }) -replace '^password=','') + '').Trim()
}
$token = ''
# 优先 git credential fill; 部分 GCM 版本 get 输出不回显 protocol 字段, git 会拒绝,
# 此时退回直接向 credential-manager 取 password。
try { $token = Get-CredPassword @($credInput | git credential fill 2>$null) } catch { }
if ($token.Length -lt 20) {
    try { $token = Get-CredPassword @($credInput | git credential-manager get 2>$null) } catch { }
}
if ($token.Length -lt 20) { throw 'GitHub 凭据缺失' }
$headers = @{
    Authorization          = "Bearer $token"
    Accept                 = 'application/vnd.github+json'
    'User-Agent'           = 'talosdesk-release-script'
    'X-GitHub-Api-Version' = '2022-11-28'
}
$api = "https://api.github.com/repos/$Owner/$Repo"

$work = Join-Path $artifacts ("_gh-sync-$Version-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

# NOTE: PowerShell 5.1 Invoke-RestMethod 以 byte[] 发大 Body 会被 GitHub 拒 400(如 ~90KB base64 的 blob),
# 所有带 Body 的请求统一写无 BOM UTF-8 文件后走 curl.exe --data-binary;GET 仍用 Invoke-RestMethod。
function Invoke-Gh([string]$Method, [string]$Url, $BodyObj) {
    if ($null -eq $BodyObj) {
        return Invoke-RestMethod -Method $Method -Uri $Url -Headers $headers
    }
    $json = $BodyObj | ConvertTo-Json -Depth 10 -Compress
    $tmp = Join-Path $work '_body.json'
    [IO.File]::WriteAllText($tmp, $json, (New-Object Text.UTF8Encoding($false)))
    # 响应落盘再按 UTF-8 读: PowerShell 5.1 管道捕获 curl 输出会按控制台代码页解码,
    # 带中文的 JSON(如 commit message)会被弄坏导致 ConvertFrom-Json 失败。
    $respFile = Join-Path $work '_resp.json'
    $cargs = @('-sS', '--max-time', '300', '--connect-timeout', '30', '-X', $Method, $Url,
        '-H', 'Expect:',
        '-H', "Authorization: Bearer $token",
        '-H', 'Accept: application/vnd.github+json',
        '-H', 'User-Agent: talosdesk-release-script',
        '-H', 'X-GitHub-Api-Version: 2022-11-28',
        '-H', 'Content-Type: application/json',
        '--data-binary', "@$tmp",
        '--output', $respFile)
    $errOut = & curl.exe @cargs 2>&1 | Out-String
    $resp = if (Test-Path $respFile) { [IO.File]::ReadAllText($respFile, [Text.Encoding]::UTF8) } else { '' }
    if ($LASTEXITCODE -ne 0) { throw "curl failed $Method $Url : $($errOut.Substring(0, [Math]::Min(300, $errOut.Length)))" }
    try { return $resp | ConvertFrom-Json } catch { throw "bad json from $Method $Url : $($resp.Substring(0, [Math]::Min(300, $resp.Length)))" }
}

# 并发 curl 的公共脚本块:在 runspace 池里执行,主线程只负责收集结果。
$curlScript = {
    param($token, $url, $bodyFile, $contentType)
    $cargs = @('-sS', '--max-time', '1800', '--connect-timeout', '30', '-X', 'POST', $url,
        '-H', 'Expect:',
        '-H', "Authorization: Bearer $token",
        '-H', 'Accept: application/vnd.github+json',
        '-H', 'User-Agent: talosdesk-release-script',
        '-H', 'X-GitHub-Api-Version: 2022-11-28',
        '-H', "Content-Type: $contentType",
        '--data-binary', "@$bodyFile")
    $resp = & curl.exe @cargs 2>&1 | Out-String
    return @{ Code = $LASTEXITCODE; Body = $resp }
}

# 大文件上传器: 内嵌 C# (PS 5.1 的 Add-Type 是 C# 5, 不可用插值/模式匹配等新语法)。
# curl 的进度表在重定向/非 tty 下不输出, 所以上传改成 HttpClient 直传流, 自带每 2 秒百分比/速率心跳;
# 各资产并行上传, 互不阻塞。
$uploaderSource = @'
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public sealed class TalosUploadJob
{
    public string Name;
    public string Path;
    public string Url;
    public long Total;
    public long Sent;
    public long StartMs;
    public volatile bool Done;
    public string ResponseBody = "";
    public string Error = "";
}

public sealed class TalosUploadContent : HttpContent
{
    private readonly TalosUploadJob _job;
    public TalosUploadContent(TalosUploadJob job) { _job = job; }
    protected override bool TryComputeLength(out long length) { length = _job.Total; return true; }
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext context)
    {
        return Task.Factory.StartNew(delegate
        {
            var buffer = new byte[65536];
            using (var file = new FileStream(_job.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan))
            {
                int read;
                while ((read = file.Read(buffer, 0, buffer.Length)) > 0)
                {
                    stream.Write(buffer, 0, read);
                    Interlocked.Add(ref _job.Sent, read);
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
}

public static class TalosGhUploader
{
    public static string UploadAll(string token, string[] names, string[] urls, string[] paths, int parallel)
    {
        var jobs = new List<TalosUploadJob>();
        for (int i = 0; i < names.Length; i++)
            jobs.Add(new TalosUploadJob { Name = names[i], Url = urls[i], Path = paths[i], Total = new FileInfo(paths[i]).Length });
        if (jobs.Count == 0) return "";
        if (parallel < 1) parallel = 1;
        var clock = Stopwatch.StartNew();
        var handler = new HttpClientHandler();
        try { handler.MaxConnectionsPerServer = Math.Max(16, parallel + 4); } catch (PlatformNotSupportedException) { }
        using (handler)
        using (var client = new HttpClient(handler))
        {
            client.Timeout = Timeout.InfiniteTimeSpan;
            var gate = new SemaphoreSlim(parallel, parallel);
            var tasks = new List<Task>();
            foreach (var job in jobs)
            {
                var local = job;
                tasks.Add(Task.Run(delegate
                {
                    gate.Wait();
                    local.StartMs = clock.ElapsedMilliseconds;
                    try
                    {
                        using (var cts = new CancellationTokenSource(TimeSpan.FromMinutes(60)))
                        using (var request = new HttpRequestMessage(HttpMethod.Post, local.Url))
                        {
                            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                            request.Headers.UserAgent.ParseAdd("talosdesk-release-script");
                            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                            request.Headers.ExpectContinue = false;
                            var content = new TalosUploadContent(local);
                            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                            request.Content = content;
                            using (var response = client.SendAsync(request, cts.Token).GetAwaiter().GetResult())
                            {
                                var body = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                                if (body == null) body = "";
                                local.ResponseBody = body;
                                if (!response.IsSuccessStatusCode) local.Error = "HTTP " + (int)response.StatusCode;
                                else if (!Regex.IsMatch(body, "\"state\"\\s*:\\s*\"uploaded\"")) local.Error = "unexpected response";
                            }
                        }
                    }
                    catch (OperationCanceledException) { local.Error = "timeout after 60min"; }
                    catch (Exception ex) { local.Error = ex.GetType().Name + ": " + ex.Message; }
                    finally { local.Done = true; gate.Release(); }
                }));
            }
            var all = tasks.ToArray();
            while (!Task.WaitAll(all, 2000))
                Console.WriteLine(FormatStatus(jobs, clock, false));
            Console.WriteLine(FormatStatus(jobs, clock, true));
            var output = new StringBuilder();
            foreach (var job in jobs)
            {
                long secs = Math.Max(1, clock.ElapsedMilliseconds - job.StartMs) / 1000;
                if (job.Error.Length == 0)
                {
                    string mb = (job.Total / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);
                    output.Append("ok\t").Append(job.Name).Append('\t').Append(mb).Append('\t')
                        .Append(secs.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }
                else
                {
                    string body = (job.ResponseBody ?? "").Replace("\r", " ").Replace("\n", " ");
                    if (body.Length > 300) body = body.Substring(0, 300);
                    output.Append("fail\t").Append(job.Name).Append('\t').Append(job.Error.Replace("\t", " ")).Append('\t').Append(body).Append('\n');
                }
            }
            return output.ToString();
        }
    }

    private static string FormatStatus(List<TalosUploadJob> jobs, Stopwatch clock, bool final)
    {
        int done = 0;
        foreach (var job in jobs) if (job.Done) done++;
        var sb = new StringBuilder();
        sb.Append(final ? "upload done " : "upload ").Append(done).Append('/').Append(jobs.Count)
            .Append(' ').Append(clock.ElapsedMilliseconds / 1000).Append('s');
        if (final) return sb.ToString();
        foreach (var job in jobs)
        {
            if (job.Done) continue;
            long sent = Interlocked.Read(ref job.Sent);
            double pct = job.Total > 0 ? sent * 100.0 / job.Total : 100.0;
            if (pct > 100.0) pct = 100.0;
            long ms = clock.ElapsedMilliseconds - job.StartMs;
            double rate = ms > 50 ? sent / 1048576.0 / (ms / 1000.0) : 0;
            double sentMb = sent / 1048576.0, totalMb = job.Total / 1048576.0;
            sb.Append(" | ").Append(job.Name).Append(' ')
                .Append(sentMb.ToString("0.0", CultureInfo.InvariantCulture)).Append('/')
                .Append(totalMb.ToString("0.0", CultureInfo.InvariantCulture)).Append("MB ")
                .Append(pct.ToString("0", CultureInfo.InvariantCulture))
                .Append("% ").Append(rate.ToString("0.0", CultureInfo.InvariantCulture)).Append("MB/s");
        }
        return sb.ToString();
    }
}
'@

# core.autocrlf=true: 必须取 git 对象库原字节,工作区 CRLF 内容会让 blob/tree sha 对不上。
function Get-GitBlobBytes([string]$blobSha) {
    $psi = New-Object Diagnostics.ProcessStartInfo
    $psi.FileName = 'git'
    $psi.Arguments = "-C `"$root`" cat-file blob $blobSha"
    $psi.RedirectStandardOutput = $true
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $proc = [Diagnostics.Process]::Start($psi)
    $ms = New-Object IO.MemoryStream
    $proc.StandardOutput.BaseStream.CopyTo($ms)
    $proc.WaitForExit()
    if ($proc.ExitCode -ne 0) { throw "git cat-file 失败: $blobSha" }
    return $ms.ToArray()
}

$pool = [runspacefactory]::CreateRunspacePool(1, [Math]::Max(1, $Parallel))
$pool.Open()
try {
    if (-not ($ReleaseOnly -or $CheckCi)) {
    # 1) 远端 main 现状:基线校验比 tree(远端可能已是孪生提交)
    $ref = Invoke-Gh 'GET' "$api/git/ref/heads/main"
    $remoteSha = $ref.object.sha
    $baseTreeLocal = (git -C $root rev-parse "$BaseCommit^{tree}").Trim()
    if ($remoteSha -ne $BaseCommit) {
        $rc = Invoke-Gh 'GET' "$api/git/commits/$remoteSha"
        if ($rc.tree.sha -ne $baseTreeLocal) {
            throw "远端 main($remoteSha) 的 tree($($rc.tree.sha)) 与本地基线 tree($baseTreeLocal) 不一致"
        }
        Write-Host "gh main=$remoteSha 是本地基线 $BaseCommit 的孪生提交(tree 一致)"
    } else {
        Write-Host "gh main=$remoteSha 与本地基线一致"
    }

    # 2) 并发建 blob
    $files = @((git -C $root diff --name-only $BaseCommit $LocalCommit) -split "`r?`n" | Where-Object { $_ })
    if ($files.Count -eq 0) { throw "本地提交相对基线没有改动文件" }

    # 本地已删除的文件不在 HEAD 树里:建树条目用 sha=null,让 GitHub 从 base_tree 里删掉该路径。
    $headFiles = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($p in @((git -C $root ls-tree -r --name-only $LocalCommit) -split "`r?`n")) { if ($p) { [void]$headFiles.Add($p) } }

    $blobJobs = @()
    $treeEntries = @()
    for ($i = 0; $i -lt $files.Count; $i++) {
        $f = $files[$i]
        if (-not $headFiles.Contains($f)) {
            $oldMode = (((git -C $root ls-tree $BaseCommit -- $f) -split '\s+')[0]).Trim()
            if (-not $oldMode) { $oldMode = '100644' }
            $treeEntries += @{ path = $f; mode = $oldMode; type = 'blob'; sha = $null }
            Write-Host "delete $f"
            continue
        }
        $localBlobSha = (git -C $root rev-parse "${LocalCommit}:$f").Trim()
        $mode = (((git -C $root ls-tree $LocalCommit -- $f) -split '\s+')[0]).Trim()
        $bytes = Get-GitBlobBytes $localBlobSha
        $json = @{ content = [Convert]::ToBase64String($bytes); encoding = 'base64' } | ConvertTo-Json -Compress
        $bodyFile = Join-Path $work "blob-$i.json"
        [IO.File]::WriteAllText($bodyFile, $json, (New-Object Text.UTF8Encoding($false)))
        $ps = [powershell]::Create()
        $ps.RunspacePool = $pool
        [void]$ps.AddScript($curlScript.ToString()).
            AddArgument($token).
            AddArgument("$api/git/blobs").
            AddArgument($bodyFile).
            AddArgument('application/json')
        $blobJobs += @{ File = $f; Sha = $localBlobSha; Mode = $mode; PS = $ps; Handle = $ps.BeginInvoke() }
    }

    Write-Host "并发建 blob 中(共 $($blobJobs.Count) 个,长等待时每 10s 汇报一次)..."
    $blobStarted = Get-Date
    $blobBeat = 0
    foreach ($job in $blobJobs) {
        while (-not $job.Handle.IsCompleted) {
            $waited = [int]((Get-Date) - $blobStarted).TotalSeconds
            if ($waited - $blobBeat -ge 10) {
                $doneCount = @($blobJobs | Where-Object { $_.Handle.IsCompleted }).Count
                Write-Host "blob 上传等待中 $doneCount/$($blobJobs.Count) 完成 · 已等待 ${waited}s(大文件或跨境网络耗时较长,仍在继续)"
                $blobBeat = $waited
            }
            Start-Sleep -Milliseconds 500
        }
        try {
            $res = $job.PS.EndInvoke($job.Handle)[0]
        } finally {
            $job.PS.Dispose()
        }
        if ($res.Code -ne 0) { throw "建 blob 失败($($job.File)): $($res.Body.Substring(0, [Math]::Min(300, $res.Body.Length)))" }
        $blob = $res.Body | ConvertFrom-Json
        if ($blob.sha -ne $job.Sha) { throw "blob $($job.File) 不一致: api=$($blob.sha) local=$($job.Sha)" }
        $treeEntries += @{ path = $job.File; mode = $job.Mode; type = 'blob'; sha = $blob.sha }
        Write-Host "blob $($job.File) -> $($blob.sha)"
    }

    # 3) 建 tree(以基线 tree 为底),sha 必须与本地 HEAD tree 一致
    $newTree = Invoke-Gh 'POST' "$api/git/trees" @{ base_tree = $baseTreeLocal; tree = $treeEntries }
    Write-Host "newTree=$($newTree.sha) (local=$LocalTree)"
    if ($newTree.sha -ne $LocalTree) { throw "新 tree($($newTree.sha)) 与本地 tree($LocalTree) 不一致" }

    # 4) 建 commit(父为远端 main 当前提交,message 取本地提交全文)
    # PowerShell 管道捕获 git 输出会按控制台代码页解码 UTF-8,中文会变乱码;用 cmd 重定向取原始字节再按 UTF-8 读。
    $msgFile = [IO.Path]::GetTempFileName()
    try {
        & cmd.exe /c "git -C `"$root`" log -1 --format=%B $LocalCommit > `"$msgFile`""
        if ($LASTEXITCODE -ne 0) { throw 'git log 读取提交消息失败' }
        $msg = [IO.File]::ReadAllText($msgFile, [Text.Encoding]::UTF8) -replace "`r`n", "`n"
    } finally {
        Remove-Item -LiteralPath $msgFile -ErrorAction SilentlyContinue
    }
    $msg = $msg.TrimEnd() + "`n"
    $newCommit = Invoke-Gh 'POST' "$api/git/commits" @{ message = $msg; tree = $newTree.sha; parents = @($remoteSha) }
    Write-Host "newCommit=$($newCommit.sha)"

    # 5) 更新 main
    $upd = Invoke-Gh 'PATCH' "$api/git/refs/heads/main" @{ sha = $newCommit.sha; force = $false }
    Write-Host "main -> $($upd.object.sha)"
    if ($upd.object.sha -ne $newCommit.sha) { throw 'main 更新后 sha 不符' }
    } else {
        $ref = Invoke-Gh 'GET' "$api/git/ref/heads/main"
        $newCommit = Invoke-Gh 'GET' "$api/git/commits/$($ref.object.sha)"
        if ($newCommit.tree.sha -ne $LocalTree) { throw '待发布代码与远端 main 不一致' }
    }
    if ($CodeOnly) { Write-Host "DONE code-only main=$($newCommit.sha)"; return }
    # 发版必须针对同一提交的双平台 CI 全绿,不能用其它提交的结果代替。
    $deadline = [DateTime]::UtcNow.AddMinutes(20)
    $previous = ''; $ciStarted = [DateTime]::UtcNow; $lastBeat = $ciStarted
    do {
        $runs = Invoke-Gh 'GET' "$api/actions/runs?head_sha=$($newCommit.sha)&per_page=100"
        $ci = @($runs.workflow_runs | Where-Object { $_.name -eq 'ci' } | Sort-Object created_at -Descending) | Select-Object -First 1
        $state = if ($ci) { "$($ci.id) $($ci.status) $($ci.conclusion)" } else { '等待 ci 工作流' }
        if ($state -ne $previous) { Write-Host "CI $state"; $previous = $state; $lastBeat = [DateTime]::UtcNow }
        if ($ci -and $ci.status -eq 'completed') { break }
        if (-not $WaitCi -or [DateTime]::UtcNow -ge $deadline) { break }
        Start-Sleep -Seconds 10
        if (([DateTime]::UtcNow - $lastBeat).TotalSeconds -ge 45) {
            Write-Host "CI 运行中 $state · 已等待 $([int]([DateTime]::UtcNow - $ciStarted).TotalSeconds)s"
            $lastBeat = [DateTime]::UtcNow
        }
    } while ($true)
    if (-not $ci -or $ci.status -ne 'completed' -or $ci.conclusion -ne 'success') {
        throw "当前提交的云端 CI 尚未全绿: $($newCommit.sha) $($ci.html_url)"
    }
    $jobs = Invoke-Gh 'GET' "$api/actions/runs/$($ci.id)/jobs?per_page=100"
    foreach ($name in @('test', 'test-linux')) {
        $job = @($jobs.jobs | Where-Object { $_.name -eq $name }) | Select-Object -First 1
        if (-not $job -or $job.status -ne 'completed' -or $job.conclusion -ne 'success') { throw "双平台门禁未通过: $name" }
        Write-Host "CI job=$name conclusion=$($job.conclusion) url=$($job.html_url)"
    }
    Write-Host "CI PASS commit=$($newCommit.sha) url=$($ci.html_url)"
    if ($CheckCi) { return }

    # 6) 建发行版(幂等:已存在就复用,并用当前 NotesFile 刷新正文)
    $rel = $null
    try { $rel = Invoke-Gh 'GET' "$api/releases/tags/v$Version" } catch { }
    $body = ([IO.File]::ReadAllText($NotesFile, [Text.Encoding]::UTF8)) -replace "`r`n", "`n"
    if ($null -eq $rel) {
        $rel = Invoke-Gh 'POST' "$api/releases" @{
            tag_name         = "v$Version"
            target_commitish = $newCommit.sha
            name             = "v$Version"
            body             = $body
            draft            = $false
            prerelease       = $false
        }
    } else {
        $rel = Invoke-Gh 'PATCH' "$api/releases/$($rel.id)" @{ body = $body }
        Write-Host "release body 已刷新"
    }
    Write-Host "release id=$($rel.id) url=$($rel.html_url)"

    # 7) 并发上传(实时进度): 内嵌 C# HttpClient 直传文件流, 每 2 秒打印各资产百分比与速率
    $uploadBase = "https://uploads.github.com/repos/$Owner/$Repo/releases/$($rel.id)/assets"
    $existing = @()
    try { $existing = @((Invoke-Gh 'GET' "$api/releases/$($rel.id)/assets") | ForEach-Object { $_.name }) } catch { }
    $upNames = @(); $upUrls = @(); $upPaths = @()
    foreach ($path in $assets) {
        $assetName = [IO.Path]::GetFileName($path)
        if ($existing -contains $assetName) { Write-Host "skip existing $assetName"; continue }
        $upNames += $assetName
        $upUrls += "$uploadBase`?name=$([Uri]::EscapeDataString($assetName))"
        $upPaths += $path
    }
    if ($upNames.Count -gt 0) {
        if (-not ('TalosGhUploader' -as [type])) {
            Add-Type -TypeDefinition $uploaderSource -ReferencedAssemblies @('System.dll', 'System.Core.dll', 'System.Net.Http.dll')
        }
        $totalMbAll = 0.0
        foreach ($p in $upPaths) { $totalMbAll += (Get-Item $p).Length / 1MB }
        Write-Host ("准备上传 {0} 个资产(共 {1:N1} MB, 并发 {2}): 建连可能需要几十秒,之后每 2s 输出实时进度与速率,请耐心等待" -f $upNames.Count, $totalMbAll, $Parallel)
        $lines = [TalosGhUploader]::UploadAll($token, [string[]]$upNames, [string[]]$upUrls, [string[]]$upPaths, $Parallel)
        $uploadErrors = @()
        foreach ($line in ($lines -split "`r?`n")) {
            if (-not $line) { continue }
            $parts = $line -split "`t"
            if ($parts[0] -eq 'ok') {
                Write-Host "uploaded $($parts[1]) ($($parts[2]) MB, $($parts[3])s)"
            } else {
                $body = if ($parts.Count -gt 3) { $parts[3] } else { '' }
                $uploadErrors += "上传 $($parts[1]) 失败: $($parts[2]) $body"
            }
        }
        if ($uploadErrors.Count -gt 0) { throw ($uploadErrors -join "`n") }
    }

    # 8) 复核:资产大小与本地一致、main 指向新提交
    $rel2 = Invoke-Gh 'GET' "$api/releases/tags/v$Version"
    foreach ($a in $rel2.assets) {
        $localPath = Join-Path $artifacts $a.name
        $localSize = if (Test-Path $localPath) { (Get-Item $localPath).Length } else { -1 }
        Write-Host "asset $($a.name) state=$($a.state) size=$($a.size) local=$localSize match=$($a.size -eq $localSize)"
    }
    $ref2 = Invoke-Gh 'GET' "$api/git/ref/heads/main"
    Write-Host "DONE main=$($ref2.object.sha) release=$($rel2.html_url)"
} finally {
    $pool.Close()
    $pool.Dispose()
    Write-Host "同步工作文件: $work"
}
