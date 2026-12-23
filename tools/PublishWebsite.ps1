param(
    [switch]$CheckOnly,
    [switch]$ForceBinary
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$tls = [Net.SecurityProtocolType]::Tls12
if ([Enum]::GetNames([Net.SecurityProtocolType]) -contains 'Tls13') {
    $tls = $tls -bor [Net.SecurityProtocolType]::Tls13
}
[Net.ServicePointManager]::SecurityProtocol = $tls

. (Join-Path $PSScriptRoot 'ReleaseHash.ps1')
$repository = 'yusnip/yuSnip'
$api = "https://api.github.com/repos/$repository"

function Resolve-GitHubToken {
    if ($env:GH_TOKEN -and $env:GH_TOKEN.Trim()) {
        return $env:GH_TOKEN.Trim()
    }
    if (Get-Command gh -ErrorAction SilentlyContinue) {
        try {
            $ghToken = (& gh auth token 2>$null | Out-String).Trim()
            if ($LASTEXITCODE -eq 0 -and $ghToken) {
                return $ghToken
            }
        } catch { }
    }
    return $null
}

function Get-HttpStatusCode($errRecord) {
    $resp = $errRecord.Exception.Response
    if ($resp -and $null -ne $resp.StatusCode) {
        return [int]$resp.StatusCode
    }
    return 0
}

function Invoke-WithRetry {
    param(
        [Parameter(Mandatory)][scriptblock]$Action,
        [string]$Label = '请求',
        [int]$MaxAttempts = 3,
        [int]$DelaySeconds = 3
    )
    for ($attempt = 1; $attempt -le $MaxAttempts; $attempt++) {
        try {
            return & $Action
        } catch {
            $code = Get-HttpStatusCode $_
            if ($code -ge 400 -and $code -lt 500) { throw }
            if ($attempt -ge $MaxAttempts) { throw }
            Write-Host "$Label 失败（第 $attempt/$MaxAttempts 次），${DelaySeconds}s 后重试：$($_.Exception.Message)"
            Start-Sleep -Seconds $DelaySeconds
        }
    }
}

function Invoke-DownloadFile($url, $outFile, $timeoutSec = 300) {
    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($curl) {
        & $curl.Source -fsSL --retry 3 --retry-delay 3 --connect-timeout 20 --max-time $timeoutSec $url -o $outFile
        if ($LASTEXITCODE -ne 0) {
            throw "下载失败（curl 退出码 $LASTEXITCODE）：$url"
        }
        return
    }
    Invoke-WithRetry -Label "下载 $url" -Action {
        Invoke-WebRequest -Uri $url -UseBasicParsing -OutFile $outFile -TimeoutSec $timeoutSec
    }
}

$headers = @{ Accept = 'application/vnd.github+json'; 'User-Agent' = 'yuSnip-release' }
$resolvedToken = Resolve-GitHubToken
if ($resolvedToken) { $headers.Authorization = "Bearer $resolvedToken" }

$projectRoot = Split-Path -Parent $PSScriptRoot
$privateDir = Join-Path $projectRoot '.local-private\website-deploy'
$configPath = Join-Path $privateDir 'config.json'
if (-not (Test-Path -LiteralPath $configPath)) {
    throw "缺少官网部署配置：$configPath。请在 .local-private/website-deploy/ 中配置服务器信息与 SSH 私钥。"
}
$cfg = Get-Content -LiteralPath $configPath -Encoding UTF8 -Raw | ConvertFrom-Json
$keyPath = if ([IO.Path]::IsPathRooted($cfg.keyFile)) { $cfg.keyFile } else { Join-Path $privateDir $cfg.keyFile }
if (-not (Test-Path -LiteralPath $keyPath)) {
    throw "缺少 SSH 私钥文件：$keyPath"
}

$sshTarget = "$($cfg.user)@$($cfg.host)"
$sshPort = [string]$cfg.port
$websiteRoot = $cfg.websiteRoot.TrimEnd('/')
$yusnipDir = $cfg.yusnipDir.TrimEnd('/')
$publicBaseUrl = $cfg.publicBaseUrl.TrimEnd('/')

function Invoke-Ssh([string]$remoteCmd) {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $out = & ssh.exe -i $keyPath -p $sshPort -o StrictHostKeyChecking=no -o ConnectTimeout=15 $sshTarget $remoteCmd 2>&1
        if ($LASTEXITCODE -eq 0) { return $out }
        if ($attempt -lt 2) {
            Write-Host "SSH 执行失败（第 $attempt/2 次），2s 后重试..."
            Start-Sleep -Seconds 2
        } else {
            throw "SSH 执行失败：$remoteCmd`n$($out -join "`n")"
        }
    }
}

function Invoke-ScpUpload([string]$localPath, [string]$remotePath) {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $out = & scp.exe -i $keyPath -P $sshPort -o StrictHostKeyChecking=no -o ConnectTimeout=15 $localPath "${sshTarget}:${remotePath}" 2>&1
        if ($LASTEXITCODE -eq 0) { return }
        if ($attempt -lt 2) {
            Write-Host "SCP 上传失败（第 $attempt/2 次），2s 后重试：$localPath"
            Start-Sleep -Seconds 2
        } else {
            throw "SCP 上传失败：$localPath -> $remotePath`n$($out -join "`n")"
        }
    }
}

function Invoke-ScpDownload([string]$remotePath, [string]$localPath) {
    for ($attempt = 1; $attempt -le 2; $attempt++) {
        $out = & scp.exe -i $keyPath -P $sshPort -o StrictHostKeyChecking=no -o ConnectTimeout=15 "${sshTarget}:${remotePath}" $localPath 2>&1
        if ($LASTEXITCODE -eq 0) { return }
        if ($attempt -lt 2) {
            Write-Host "SCP 下载失败（第 $attempt/2 次），2s 后重试：$remotePath"
            Start-Sleep -Seconds 2
        } else {
            throw "SCP 下载失败：$remotePath -> $localPath`n$($out -join "`n")"
        }
    }
}

function Build-WebsitePackage([string]$commit, [string]$work, [string]$expectedVersion) {
    $archive = Join-Path $work 'public.zip'
    Invoke-DownloadFile "https://codeload.github.com/$repository/zip/$commit" $archive 300
    Expand-Archive -LiteralPath $archive -DestinationPath $work
    Rename-Item -LiteralPath (Join-Path $work "yuSnip-$commit") -NewName 'src'
    $root = Join-Path $work 'src'
    $versionFile = Join-Path $root '版本号.txt'
    if (-not (Test-Path -LiteralPath $versionFile)) { $versionFile = Join-Path $root 'VERSION' }
    if ((Get-Content -LiteralPath $versionFile -Raw).Trim() -ne $expectedVersion) {
        throw '公开源码压缩包中的版本与发布版本不同。'
    }

    $output = Join-Path $work 'dist'
    $buildScript = Join-Path $PSScriptRoot 'BuildDistribution.ps1'
    $dist = & $buildScript -Channel Website -SourceRoot $root -OutputDir $output
    return @{
        SetupExe       = $dist.SetupExe
        SetupSha256    = $dist.SetupSha256
        PortableZip    = $dist.PortableZip
        PortableSha256 = $dist.PortableSha256
        Notes          = $dist.Notes
    }
}

$version = (Get-Content -LiteralPath (Join-Path $projectRoot '版本号.txt') -Raw).Trim()
if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw '版本号必须为 x.y.z。' }
$tag = "v$version"

$logPath = Join-Path $projectRoot '更新记录.txt'
if (-not (Test-Path -LiteralPath $logPath)) { throw "缺少更新记录：$logPath" }

$pythonCmd = Get-Command python -ErrorAction SilentlyContinue
if (-not $pythonCmd) { $pythonCmd = Get-Command python3 -ErrorAction SilentlyContinue }
if (-not $pythonCmd) { throw '同步官网更新日志需要 Python 3。' }

[void](Invoke-Ssh "echo ok")
$remoteManifest = Invoke-WithRetry -Label '读取官网 version.json' -Action {
    Invoke-RestMethod -Uri "$publicBaseUrl/yusnip/version.json" -UseBasicParsing -TimeoutSec 15
}
Write-Host "官网当前线上版本：$($remoteManifest.version)，本地目标版本：$version"

$tagRef = $null
try {
    $tagRef = Invoke-WithRetry -Label "查询标签 $tag" -Action {
        Invoke-RestMethod -Uri "$api/git/ref/tags/$tag" -Headers $headers -UseBasicParsing -TimeoutSec 30
    }
} catch {
    if ((Get-HttpStatusCode $_) -ne 404) { throw }
}
$sourceRef = if ($tagRef) { $tag } else { 'main' }
$commit = (Invoke-WithRetry -Label "查询提交 $sourceRef" -Action {
    Invoke-RestMethod -Uri "$api/commits/$sourceRef" -Headers $headers -UseBasicParsing -TimeoutSec 30
}).sha
if ($commit -notmatch '^[a-f0-9]{40}$') { throw '无法确定公开源码提交。' }

if ($CheckOnly) {
    Write-Host "官网预检通过（将使用提交 $commit 同步官网本体与更新日志）。"
    return
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('yuSnip-website-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $work)
try {
    $needBinary = $ForceBinary -or ($remoteManifest.version -ne $version)
    if ($needBinary) {
        Write-Host "[官网软件本体] 正在构建 Website 渠道 v$version ..."
        $pkg = Build-WebsitePackage $commit $work $version
        $setupHash = $pkg.SetupSha256
        $portableHash = $pkg.PortableSha256
        $setupFile = "yuSnip-$version-Setup.exe"
        $portableFile = "yuSnip-$version-Portable.zip"
        $v = [version]$version
        $manifest = [ordered]@{
            name             = 'yuSnip'
            version          = $version
            build            = $v.Major * 10000 + $v.Minor * 100 + $v.Build
            channel          = 'website'
            download_url     = "$publicBaseUrl/yusnip/$setupFile"
            sha256           = $setupHash
            installer_url    = "$publicBaseUrl/yusnip/$setupFile"
            installer_sha256 = $setupHash
            portable_url     = "$publicBaseUrl/yusnip/$portableFile"
            portable_sha256  = $portableHash
            updated_at       = (Get-Date -Format 'yyyy-MM-dd')
            changelog        = $pkg.Notes
            force_update     = $false
        }
        $manifestFile = Join-Path $work 'version.json'
        $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
        [IO.File]::WriteAllText($manifestFile, ($manifest | ConvertTo-Json -Depth 4), $utf8NoBom)

        $remoteTmpSetup = "/tmp/$setupFile"
        $remoteTmpPortable = "/tmp/$portableFile"
        $remoteTmpVer = "/tmp/yusnip-version-$version.json"
        Write-Host "[官网软件本体] 正在上传 $setupFile、$portableFile 与 version.json ..."
        Invoke-ScpUpload $pkg.SetupExe $remoteTmpSetup
        Invoke-ScpUpload $pkg.PortableZip $remoteTmpPortable
        Invoke-ScpUpload $manifestFile $remoteTmpVer

        $deployBinCmd = @(
            "sudo mv -f '$remoteTmpSetup' '$yusnipDir/$setupFile'",
            "sudo chmod 644 '$yusnipDir/$setupFile'",
            "sudo chown www-data:www-data '$yusnipDir/$setupFile'",
            "sudo ln -f '$yusnipDir/$setupFile' '$yusnipDir/yuSnip-Setup.exe'",
            "sudo mv -f '$remoteTmpPortable' '$yusnipDir/$portableFile'",
            "sudo chmod 644 '$yusnipDir/$portableFile'",
            "sudo chown www-data:www-data '$yusnipDir/$portableFile'",
            "sudo ln -f '$yusnipDir/$portableFile' '$yusnipDir/yuSnip-Portable.zip'",
            "sudo mv -f '$remoteTmpVer' '$yusnipDir/version.json'",
            "sudo chmod 644 '$yusnipDir/version.json'",
            "sudo chown www-data:www-data '$yusnipDir/version.json'"
        ) -join ' && '
        [void](Invoke-Ssh $deployBinCmd)

        $verified = Invoke-WithRetry -Label '校验官网 version.json' -Action {
            Invoke-RestMethod -Uri "$publicBaseUrl/yusnip/version.json" -UseBasicParsing -TimeoutSec 15
        }
        if ($verified.version -ne $version -or $verified.installer_sha256 -ne $setupHash -or $verified.portable_sha256 -ne $portableHash) {
            throw "官网 version.json 校验失败：线上版本=$($verified.version)，预期=$version"
        }
        Write-Host "[官网软件本体] 已更新至 v$version：$($verified.installer_url) / $($verified.portable_url)"
    } else {
        Write-Host "[官网软件本体] 线上已是 v$version，跳过重复编译与上传。"
    }

    Write-Host "[官网更新日志] 正在生成并同步 changelog.html 与 data/changelog.json ..."
    $docsHtml = Join-Path $work 'docs.html'
    $outHtml = Join-Path $work 'changelog.html'
    $outJson = Join-Path $work 'changelog.json'
    Invoke-ScpDownload "$websiteRoot/docs.html" $docsHtml

    $syncScript = Join-Path $PSScriptRoot 'sync_changelog.py'
    & $pythonCmd.Source $syncScript --txt $logPath --docs-html $docsHtml --out-html $outHtml --out-json $outJson
    if ($LASTEXITCODE -ne 0) { throw '生成官网更新日志失败。' }

    $remoteTmpHtml = '/tmp/yusnip-changelog.html'
    $remoteTmpJson = '/tmp/yusnip-changelog.json'
    Invoke-ScpUpload $outHtml $remoteTmpHtml
    Invoke-ScpUpload $outJson $remoteTmpJson

    $deployLogCmd = @(
        "sudo mv -f '$remoteTmpHtml' '$websiteRoot/changelog.html'",
        "sudo chmod 644 '$websiteRoot/changelog.html'",
        "sudo chown www-data:www-data '$websiteRoot/changelog.html'",
        "sudo mv -f '$remoteTmpJson' '$websiteRoot/data/changelog.json'",
        "sudo chmod 644 '$websiteRoot/data/changelog.json'",
        "sudo chown www-data:www-data '$websiteRoot/data/changelog.json'"
    ) -join ' && '
    [void](Invoke-Ssh $deployLogCmd)

    $logResp = Invoke-WithRetry -Label '校验官网 changelog.json' -Action {
        Invoke-WebRequest -Uri "$publicBaseUrl/data/changelog.json" -UseBasicParsing -TimeoutSec 15
    }
    if ($logResp.StatusCode -ne 200) { throw "官网 changelog.json 校验失败：HTTP $($logResp.StatusCode)" }
    Write-Host "[官网更新日志] 已同步：$publicBaseUrl/changelog.html"
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    $resolved = (Resolve-Path -LiteralPath $work -ErrorAction SilentlyContinue).Path
    if ($resolved -and $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved) -match '^yuSnip-website-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
