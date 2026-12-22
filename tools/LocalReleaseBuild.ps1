param(
    [Alias('Channel')]
    [ValidateSet('GitHub', 'Website')]
    [string]$UpdateChannel = 'GitHub',
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$projectRoot = Split-Path -Parent $PSScriptRoot
$outputDir = Join-Path $projectRoot 'dist\local-release'
$buildScript = Join-Path $PSScriptRoot 'BuildDistribution.ps1'

Write-Host '=== yuSnip 本地正式编译（纯本地离线打包，绝不发布上线）==='
Write-Host "说明：内置「检查更新」指向 = $UpdateChannel（仅写入程序配置，不会联网上传）"
Write-Host ''

$buildParams = @{
    Channel    = $UpdateChannel
    OutputDir  = $outputDir
    LocalBuild = $true
}
if ($SkipInstaller) { $buildParams.SkipInstaller = $true }

$dist = & $buildScript @buildParams

$copied = @()
$copyFailed = $false

if ($dist.PortableZip -and (Test-Path -LiteralPath $dist.PortableZip)) {
    $portableName = [IO.Path]::GetFileName($dist.PortableZip)
    $portableDest = Join-Path $projectRoot $portableName
    Copy-Item -LiteralPath $dist.PortableZip -Destination $portableDest -Force
    $copied += [PSCustomObject]@{
        Kind   = '便携版'
        Path   = $portableDest
        SizeMB = [Math]::Round((Get-Item -LiteralPath $portableDest).Length / 1MB, 2)
        Sha256 = $dist.PortableSha256
    }
}

if ($dist.SetupExe -and (Test-Path -LiteralPath $dist.SetupExe)) {
    $setupName = [IO.Path]::GetFileName($dist.SetupExe)
    $setupDest = Join-Path $projectRoot $setupName
    try {
        Copy-Item -LiteralPath $dist.SetupExe -Destination $setupDest -Force -ErrorAction Stop
        $copied += [PSCustomObject]@{
            Kind   = '安装版'
            Path   = $setupDest
            SizeMB = [Math]::Round((Get-Item -LiteralPath $setupDest).Length / 1MB, 2)
            Sha256 = $dist.SetupSha256
        }
    } catch [System.IO.IOException] {
        $copyFailed = $true
        Write-Host ''
        Write-Host "[提示] 根目录的 $setupName 正被打开的安装窗口占用，请先关闭该窗口后再重试。"
        Write-Host "       本次编译的新安装包已保存在：$($dist.SetupExe)"
    }
}

Write-Host ''
Write-Host '=== 本地正式编译完成（纯离线，未执行任何发布/上传操作）==='
Write-Host "版本: v$($dist.Version) | 内置更新指向: $UpdateChannel"
foreach ($item in $copied) {
    Write-Host "  [$($item.Kind)] $($item.Path) ($($item.SizeMB) MB)"
    Write-Host "           SHA-256: $($item.Sha256)"
}
if ($copyFailed) {
    exit 1
}
