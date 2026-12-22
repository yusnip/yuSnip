param(
    [switch]$CheckOnly,
    [switch]$ForceWebsiteBinary
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$projectRoot = Split-Path -Parent $PSScriptRoot
$versionFile = Join-Path $projectRoot '版本号.txt'
if (-not (Test-Path -LiteralPath $versionFile)) { $versionFile = Join-Path $projectRoot 'VERSION' }
$version = if (Test-Path -LiteralPath $versionFile) { (Get-Content -LiteralPath $versionFile -Raw).Trim() } else { 'unknown' }
$modeText = if ($CheckOnly) { '预检模式 (-CheckOnly，不实际上传)' } else { '线上正式发布（安装版 + 便携版双发）' }

Write-Host "=== yuSnip 线上发布流程 v$version | $modeText ==="
Write-Host ''

Write-Host '=== [1/2] GitHub Release 双发（安装版 Setup.exe + 便携版 Portable.zip + version.json + deps.json）==='
$ghParams = @{}
if ($CheckOnly) { $ghParams.CheckOnly = $true }
& (Join-Path $PSScriptRoot 'PublishGitHub.ps1') @ghParams

Write-Host ''
Write-Host '=== [2/2] 官网渠道双发（安装版 Setup.exe + 便携版 Portable.zip + version.json + 更新日志）==='
$webParams = @{}
if ($CheckOnly) { $webParams.CheckOnly = $true }
if ($ForceWebsiteBinary) { $webParams.ForceBinary = $true }
& (Join-Path $PSScriptRoot 'PublishWebsite.ps1') @webParams
