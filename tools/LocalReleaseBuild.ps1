param(
    [ValidateSet('GitHub', 'Website')]
    [string]$Channel = 'GitHub',
    [switch]$SkipInstaller
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$projectRoot = Split-Path -Parent $PSScriptRoot
$outputDir = Join-Path $projectRoot 'dist\local-release'
$buildScript = Join-Path $PSScriptRoot 'BuildDistribution.ps1'

Write-Host "=== yuSnip 本地正式编译（不发布，渠道：$Channel）==="
$buildParams = @{
    Channel   = $Channel
    OutputDir = $outputDir
}
if ($SkipInstaller) { $buildParams.SkipInstaller = $true }

$dist = & $buildScript @buildParams

$copied = @()
if ($dist.SetupExe -and (Test-Path -LiteralPath $dist.SetupExe)) {
    $setupName = [IO.Path]::GetFileName($dist.SetupExe)
    $setupDest = Join-Path $projectRoot $setupName
    Copy-Item -LiteralPath $dist.SetupExe -Destination $setupDest -Force
    $copied += [PSCustomObject]@{
        Kind   = '安装版'
        Path   = $setupDest
        SizeMB = [Math]::Round((Get-Item -LiteralPath $setupDest).Length / 1MB, 2)
        Sha256 = $dist.SetupSha256
    }
}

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

Write-Host ''
Write-Host '=== 正式编译完成（未执行任何发布/上传操作）==='
Write-Host "版本: v$($dist.Version) | 渠道: $Channel"
foreach ($item in $copied) {
    Write-Host "  [$($item.Kind)] $($item.Path) ($($item.SizeMB) MB)"
    Write-Host "           SHA-256: $($item.Sha256)"
}
