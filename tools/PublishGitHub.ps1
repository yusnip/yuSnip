param([switch]$CheckOnly)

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
$releaseBase = "https://github.com/$repository/releases"
$assetNames = @('version.json', 'deps.json')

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
    try {
        $request = "protocol=https`nhost=github.com`npath=$repository.git`n`n"
        $credential = $request | git -c credential.interactive=false credential fill 2>$null |
            Where-Object { $_ -like 'password=*' } | Select-Object -First 1
        if ($LASTEXITCODE -eq 0 -and $credential) {
            $gitToken = $credential.Substring(9).Trim()
            if ($gitToken) { return $gitToken }
        }
    } catch { }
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

$resolvedToken = Resolve-GitHubToken
$headers = @{ Accept = 'application/vnd.github+json'; 'User-Agent' = 'yuSnip-release' }
if ($resolvedToken) {
    $headers.Authorization = "Bearer $resolvedToken"
}

function Get-GitHub($url, $requestHeaders = $headers) {
    Invoke-WithRetry -Label "GET $url" -Action {
        Invoke-RestMethod -Uri $url -Headers $requestHeaders -UseBasicParsing -TimeoutSec 30
    }
}

function Get-OptionalGitHub($url, $requestHeaders = $headers) {
    try { Get-GitHub $url $requestHeaders } catch {
        if ((Get-HttpStatusCode $_) -eq 404) { return $null }
        throw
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

function Get-PublishHeaders {
    if (-not $resolvedToken) {
        $script:resolvedToken = Resolve-GitHubToken
    }
    if (-not $resolvedToken) { throw '请先登录有公开仓库发布权限的 GitHub 账号（如 gh auth login），或提供 GH_TOKEN。' }
    $authenticated = @{
        Accept        = 'application/vnd.github+json'
        'User-Agent'  = 'yuSnip-release'
        Authorization = "Bearer $resolvedToken"
    }
    if (-not (Get-GitHub $api $authenticated).permissions.push) {
        throw "当前 GitHub 账号没有 $repository 的发布权限。"
    }
    return $authenticated
}

function Assert-ReleaseAssets($release) {
    foreach ($name in $assetNames) {
        $asset = @($release.assets | Where-Object { $_.name -eq $name -and $_.state -eq 'uploaded' -and $_.size -gt 0 })
        if ($asset.Count -ne 1) { throw "公开 Release $($release.tag_name) 的附件 $name 缺失或不完整。" }
    }
    $setup = @($release.assets | Where-Object { $_.name -like 'yuSnip-*-Setup.exe' -and $_.state -eq 'uploaded' -and $_.size -gt 0 })
    $portable = @($release.assets | Where-Object { $_.name -like 'yuSnip-*-Portable.zip' -and $_.state -eq 'uploaded' -and $_.size -gt 0 })
    $legacy = @($release.assets | Where-Object { $_.name -eq 'yuSnip.exe' -and $_.state -eq 'uploaded' -and $_.size -gt 0 })
    if (($setup.Count -ne 1 -or $portable.Count -ne 1) -and $legacy.Count -ne 1) {
        throw "公开 Release $($release.tag_name) 缺少完整的双发包（Setup.exe + Portable.zip）或旧版单文件附件。"
    }
}

function Build-GitHubPackage($commit, $work, $expectedVersion, [switch]$SkipInstaller) {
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
    $buildParams = @{ Channel = 'GitHub'; SourceRoot = $root; OutputDir = $output }
    if ($SkipInstaller) { $buildParams.SkipInstaller = $true }
    $dist = & $buildScript @buildParams
    return @{
        SetupExe       = $dist.SetupExe
        SetupSha256    = $dist.SetupSha256
        PortableZip    = $dist.PortableZip
        PortableSha256 = $dist.PortableSha256
        Notes          = $dist.Notes
    }
}

function Add-ReleaseAsset($release, $path, $contentType, $requestHeaders) {
    $name = [IO.Path]::GetFileName($path)
    $hash = Get-ReleaseSha256 -LiteralPath $path
    $uploadUrl = "https://uploads.github.com/repos/$repository/releases/$($release.id)/assets?name=$name"
    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($curl) {
        $resp = & $curl.Source -fsSL --retry 3 --retry-delay 3 --connect-timeout 20 --max-time 600 `
            -X POST `
            -H "Authorization: $($requestHeaders.Authorization)" `
            -H "Accept: $($requestHeaders.Accept)" `
            -H "Content-Type: $contentType" `
            --data-binary "@$path" `
            $uploadUrl
        if ($LASTEXITCODE -ne 0) { throw "公开附件 $name 上传失败（curl 退出码 $LASTEXITCODE）。" }
        $asset = $resp | ConvertFrom-Json
    } else {
        $asset = Invoke-WithRetry -Label "上传 $name" -Action {
            Invoke-RestMethod -Uri $uploadUrl -Method Post -Headers $requestHeaders -InFile $path `
                -ContentType $contentType -UseBasicParsing -TimeoutSec 600
        }
    }
    if ($asset.state -ne 'uploaded' -or $asset.digest -ne "sha256:$hash") { throw "公开附件 $name 上传校验失败。" }
    return $hash
}

$projectRoot = Split-Path -Parent $PSScriptRoot
$version = (Get-Content -LiteralPath (Join-Path $projectRoot '版本号.txt') -Raw).Trim()
if ($version -notmatch '^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$') { throw '版本号必须为 x.y.z。' }
$tag = "v$version"
$existing = Get-OptionalGitHub "$api/releases/tags/$tag"
$latest = Get-GitHub "$api/releases/latest"
if ($latest.tag_name -match '^v(\d+\.\d+\.\d+)$' -and [version]$Matches[1] -gt [version]$version) {
    throw "公开仓库已有更高版本 $($latest.tag_name)，请核对本地版本号。"
}
$publishHeaders = $null
$draft = $null
$work = $null
try {
    if ($existing) {
        Assert-ReleaseAssets $existing
        Write-Host "公开 Release $tag 已存在，将保留现有附件：$($existing.html_url)"
    } else {
        $publishHeaders = Get-PublishHeaders
        $tagRef = Get-OptionalGitHub "$api/git/ref/tags/$tag" $publishHeaders
        $sourceRef = if ($tagRef) { $tag } else { 'main' }
        $commit = (Get-GitHub "$api/commits/$sourceRef" $publishHeaders).sha
        if ($commit -notmatch '^[a-f0-9]{40}$') { throw '无法确定公开源码提交。' }
        $sourceUrl = "https://raw.githubusercontent.com/$repository/$commit"
        try {
            $versionUrl = $sourceUrl + '/' + [uri]::EscapeDataString('版本号.txt')
            $publicVersion = (Invoke-WithRetry -Label "读取 $sourceRef 版本号.txt" -Action {
                Invoke-WebRequest -Uri $versionUrl -UseBasicParsing -TimeoutSec 30
            }).Content.Trim()
        } catch {
            if ((Get-HttpStatusCode $_) -ne 404) { throw }
            $publicVersion = (Invoke-WithRetry -Label "读取 $sourceRef VERSION" -Action {
                Invoke-WebRequest -Uri "$sourceUrl/VERSION" -UseBasicParsing -TimeoutSec 30
            }).Content.Trim()
        }
        if ($publicVersion -ne $version) {
            throw "公开源码版本是 $publicVersion，本地是 $version。请先把经过脱敏的新版本同步到公开仓库。"
        }
        $marker = "<!-- yuSnip-public-source:$commit -->"
        $releases = Get-GitHub "$api/releases?per_page=100" $publishHeaders
        $draft = $releases | Where-Object { $_.draft -and $_.tag_name -eq $tag } | Select-Object -First 1
        if ($draft -and ($draft.target_commitish -ne $commit -or -not $draft.body.Contains($marker))) {
            throw "已有 $tag 草稿，请核对其公开源码提交后再发布。"
        }
        Assert-ReleaseAssets $latest
        Write-Host "公开版将从 $repository 的提交 $commit 构建。"
    }
    if ($CheckOnly) { return }

    $setupName = "yuSnip-$version-Setup.exe"
    $portableName = "yuSnip-$version-Portable.zip"
    if (-not $existing -and (-not $draft -or @($draft.assets).Count -lt 4)) {
        $draftSetupAsset = if ($draft) { $draft.assets | Where-Object name -eq $setupName | Select-Object -First 1 } else { $null }
        $skipInstaller = [bool]($draftSetupAsset -and $draftSetupAsset.state -eq 'uploaded' -and $draftSetupAsset.digest -match '^sha256:[a-f0-9]{64}$')
        $work = Join-Path ([IO.Path]::GetTempPath()) ('yuSnip-public-' + [Guid]::NewGuid().ToString('N'))
        [void](New-Item -ItemType Directory -Path $work)
        $package = Build-GitHubPackage $commit $work $version -SkipInstaller:$skipInstaller
        $deps = Join-Path $work 'deps.json'
        $publicDeps = $latest.assets | Where-Object name -eq 'deps.json' | Select-Object -First 1
        Invoke-DownloadFile "$releaseBase/download/$($latest.tag_name)/deps.json" $deps 60
        if ($publicDeps.digest -ne ('sha256:' + (Get-ReleaseSha256 -LiteralPath $deps))) {
            throw '公开版组件清单校验失败。'
        }
    }

    if (-not $existing -and $work) {
        if ($package.PortableZip) { $portableName = [IO.Path]::GetFileName($package.PortableZip) }
        if ($package.SetupExe) { $setupName = [IO.Path]::GetFileName($package.SetupExe) }
        if (-not $draft) {
            $pkgNote = "**安装包说明**`n- **安装版（推荐）**：``$setupName``（支持自定义路径、开机自启与旧版单文件平滑迁移）`n- **便携版**：``$portableName``（解压即用，配置与组件随目录保存）"
            $body = @{ tag_name = $tag; target_commitish = $commit; name = "yuSnip $tag（Windows x64 GitHub 版）"; draft = $true; body = "$pkgNote`n`n$($package.Notes)`n`n$marker" }
            $payload = [Text.Encoding]::UTF8.GetBytes(($body | ConvertTo-Json))
            $draft = Invoke-WithRetry -Label "创建草稿 $tag" -Action {
                Invoke-RestMethod -Uri "$api/releases" -Method Post -Headers $publishHeaders -Body $payload -ContentType 'application/json; charset=utf-8' -UseBasicParsing -TimeoutSec 30
            }
        }
        $setupAsset = $draft.assets | Where-Object name -eq $setupName | Select-Object -First 1
        if ($setupAsset) {
            if ($setupAsset.state -ne 'uploaded' -or $setupAsset.digest -notmatch '^sha256:[a-f0-9]{64}$') { throw "草稿中的 $setupName 附件不完整。" }
            $setupHash = $setupAsset.digest.Substring(7)
        } else {
            $setupHash = Add-ReleaseAsset $draft $package.SetupExe 'application/octet-stream' $publishHeaders
        }
        $portableAsset = $draft.assets | Where-Object name -eq $portableName | Select-Object -First 1
        if ($portableAsset) {
            if ($portableAsset.state -ne 'uploaded' -or $portableAsset.digest -notmatch '^sha256:[a-f0-9]{64}$') { throw "草稿中的 $portableName 附件不完整。" }
            $portableHash = $portableAsset.digest.Substring(7)
        } else {
            $portableHash = Add-ReleaseAsset $draft $package.PortableZip 'application/zip' $publishHeaders
        }
        if (-not ($draft.assets | Where-Object name -eq 'deps.json')) {
            [void](Add-ReleaseAsset $draft $deps 'application/json' $publishHeaders)
        }
        if (-not ($draft.assets | Where-Object name -eq 'version.json')) {
            $v = [version]$version
            $setupUrl = "$releaseBase/download/$tag/$setupName"
            $portableUrl = "$releaseBase/download/$tag/$portableName"
            $manifest = [ordered]@{
                name             = 'yuSnip'
                version          = $version
                build            = $v.Major * 10000 + $v.Minor * 100 + $v.Build
                channel          = 'github'
                download_url     = $setupUrl
                sha256           = $setupHash
                installer_url    = $setupUrl
                installer_sha256 = $setupHash
                portable_url     = $portableUrl
                portable_sha256  = $portableHash
                updated_at       = (Get-Date -Format 'yyyy-MM-dd')
                changelog        = $package.Notes
                force_update     = $false
            }
            $file = Join-Path $work 'version.json'
            $utf8NoBom = New-Object System.Text.UTF8Encoding($false)
            [IO.File]::WriteAllText($file, ($manifest | ConvertTo-Json -Depth 4), $utf8NoBom)
            [void](Add-ReleaseAsset $draft $file 'application/json' $publishHeaders)
        }
    }
    if ($draft) {
        $draft = Get-GitHub "$api/releases/$($draft.id)" $publishHeaders
        Assert-ReleaseAssets $draft
    }

    if ($draft) {
        $published = Invoke-WithRetry -Label "公开 Release $tag" -Action {
            Invoke-RestMethod -Uri "$api/releases/$($draft.id)" -Method Patch -Headers $publishHeaders -Body '{"draft":false,"make_latest":"true"}' -ContentType 'application/json' -UseBasicParsing -TimeoutSec 30
        }
        if ($published.draft -or $published.tag_name -ne $tag) { throw 'GitHub Release 未成功公开，请检查草稿后重试。' }
        Write-Host "公开 Release 已发布：$($published.html_url)"
    }
} finally {
    if ($publishHeaders) { $publishHeaders.Clear() }
    if ($work) {
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
        $resolved = (Resolve-Path -LiteralPath $work -ErrorAction SilentlyContinue).Path
        if ($resolved -and $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
            [IO.Path]::GetFileName($resolved) -match '^yuSnip-public-[a-f0-9]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
