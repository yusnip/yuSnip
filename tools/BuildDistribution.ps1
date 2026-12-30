param(
    [ValidateSet('GitHub', 'Website')]
    [string]$Channel = 'GitHub',
    [string]$OutputDir,
    [string]$SourceRoot,
    [switch]$SkipInstaller,
    [switch]$LocalBuild,
    [switch]$StageOnly,
    [string]$FromStagedDir
)

if ($StageOnly -and $FromStagedDir) {
    throw '-StageOnly 与 -FromStagedDir 不能同时指定。'
}

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
. (Join-Path $PSScriptRoot 'ReleaseHash.ps1')

$projectRoot = if ($SourceRoot) { [IO.Path]::GetFullPath($SourceRoot) } else { Split-Path -Parent $PSScriptRoot }
$scriptRepoRoot = Split-Path -Parent $PSScriptRoot

$versionFile = Join-Path $projectRoot '版本号.txt'
if (-not (Test-Path -LiteralPath $versionFile)) { $versionFile = Join-Path $projectRoot 'VERSION' }
$version = (Get-Content -LiteralPath $versionFile -Raw).Trim()
if ($version -notmatch '^(\d+)\.(\d+)\.(\d+)$') {
    throw "版本号格式无效：$version（应为 x.y.z）"
}
$verMajor = [int]$Matches[1]
$verMinor = [int]$Matches[2]
$verPatch = [int]$Matches[3]

if (-not $OutputDir) {
    $OutputDir = Join-Path $projectRoot ("dist\release-" + $Channel.ToLowerInvariant())
}
$OutputDir = [IO.Path]::GetFullPath($OutputDir)

$work = Join-Path ([IO.Path]::GetTempPath()) ('yuSnip-dist-' + [Guid]::NewGuid().ToString('N'))
[void](New-Item -ItemType Directory -Path $work -Force)

$expectedNative = @(
    'vcruntime140.dll', 'vcruntime140_1.dll', 'vcruntime140_threads.dll',
    'msvcp140.dll', 'msvcp140_1.dll', 'msvcp140_codecvt_ids.dll',
    'libSkiaSharp.dll', 'libHarfBuzzSharp.dll', 'av_libglesv2.dll',
    'OpenCvSharpExtern.dll', 'onnxruntime.dll'
)

$stagedInputCopy = $null
if ($FromStagedDir) {
    $resolvedInput = [IO.Path]::GetFullPath($FromStagedDir)
    if (-not (Test-Path -LiteralPath $resolvedInput -PathType Container)) {
        throw "缺少已暂存目录：$resolvedInput"
    }
    $stagedInputCopy = Join-Path $work 'input-staging'
    Copy-Item -LiteralPath $resolvedInput -Destination $stagedInputCopy -Recurse -Force
}

if (Test-Path -LiteralPath $OutputDir) {
    Remove-Item -LiteralPath $OutputDir -Recurse -Force
}
[void](New-Item -ItemType Directory -Path $OutputDir -Force)

$stagingDir = Join-Path $OutputDir 'staging'
$stagingApp = Join-Path $stagingDir 'app'
[void](New-Item -ItemType Directory -Path $stagingApp -Force)

$srcDir = Join-Path $projectRoot '01_源码'
if (-not (Test-Path -LiteralPath $srcDir -PathType Container)) { $srcDir = Join-Path $projectRoot 'src' }
$launcherDir = Join-Path $srcDir 'YuSnipLauncher'
if (-not $FromStagedDir -and -not (Test-Path -LiteralPath $launcherDir -PathType Container)) {
    throw "缺少启动器源码目录：$launcherDir"
}

$vcvars = $null
if (-not $FromStagedDir -or (-not $SkipInstaller -and -not $StageOnly)) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $studio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
    if (-not $studio) { throw '构建需要 Visual Studio 的 x64 C++ 工具链。' }
    $vcvars = Join-Path $studio 'VC/Auxiliary/Build/vcvars64.bat'
}

try {
    $launcherOut = Join-Path $stagingDir 'yuSnip.exe'
    $coreOut = Join-Path $stagingApp 'yuSnip.Core.exe'
    $nativeOut = Join-Path $stagingApp 'native'

    if ($FromStagedDir) {
        Write-Host "[1-2/4] 使用已暂存（或已签名）的二进制目录：$FromStagedDir"
        Copy-Item -Path (Join-Path $stagedInputCopy '*') -Destination $stagingDir -Recurse -Force
        if (-not (Test-Path -LiteralPath $launcherOut)) { throw "已暂存目录缺少启动壳：$launcherOut" }
        if (-not (Test-Path -LiteralPath $coreOut)) { throw "已暂存目录缺少主程序：$coreOut" }
    } else {
        # 1. 编译纯 Win32 轻量启动壳（yuSnip.exe，仅依赖 KERNEL32.dll）
        Write-Host "[1/4] 正在编译轻量启动壳 yuSnip.exe (v$version) ..."
        $resFile = Join-Path $work 'launcher.res'
        $objFile = Join-Path $work 'launcher.obj'
        Push-Location -LiteralPath $launcherDir
        try {
            $launcherBat = Join-Path $work 'build-launcher.bat'
            $launcherBatContent = @(
                '@echo off',
                'chcp 65001 >nul',
                "call `"$vcvars`" || exit /b 1",
                "rc.exe /nologo /d YUSNIP_VER_MAJOR=$verMajor /d YUSNIP_VER_MINOR=$verMinor /d YUSNIP_VER_PATCH=$verPatch /d YUSNIP_VER_STR=\`"$version.0\`" /fo `"$resFile`" `"launcher.rc`" || exit /b 1",
                "cl.exe /c /O2 /GS- /Zl /TC /nologo /Fo`"$objFile`" `"launcher.c`" || exit /b 1",
                "link.exe /NOLOGO /SUBSYSTEM:WINDOWS /ENTRY:YuSnipLauncherEntry /NODEFAULTLIB kernel32.lib /OPT:REF /OPT:ICF /OUT:`"$launcherOut`" `"$objFile`" `"$resFile`" || exit /b 1"
            ) -join "`r`n"
            [IO.File]::WriteAllText($launcherBat, $launcherBatContent, [Text.Encoding]::Default)
            & cmd.exe /d /c $launcherBat | Out-Host
            if ($LASTEXITCODE -ne 0) { throw '轻量启动壳编译失败。' }
        } finally { Pop-Location }

        # 2. 发布 NativeAOT 主程序（多文件目录模式：native dll 平铺至 app\native\）
        if ($LocalBuild) {
            Write-Host '[2/4] 正在本地构建 NativeAOT 主程序（离线构建，不发布）...'
        } else {
            Write-Host "[2/4] 正在构建 NativeAOT 主程序 ($Channel 渠道) ..."
        }
        $pubDir = Join-Path $work 'publish'
        Push-Location -LiteralPath $srcDir
        try {
            $pubBat = Join-Path $work 'build-core.bat'
            $pubBatContent = @(
                '@echo off',
                'chcp 65001 >nul',
                "call `"$vcvars`" || exit /b 1",
                "dotnet publish `"ScreenCaptureTool/ScreenCaptureTool.csproj`" -c Release -r win-x64 -p:Platform=x64 -p:YuSnipDistributionChannel=$Channel -p:EmbedNativeForSingleExe=false -p:StageNativeForDirDist=true -p:DebugType=None -p:DebugSymbols=false -p:UseSharedCompilation=false -m:1 --nologo -o `"$pubDir`" || exit /b 1"
            ) -join "`r`n"
            [IO.File]::WriteAllText($pubBat, $pubBatContent, [Text.Encoding]::Default)
            & cmd.exe /d /c $pubBat | Out-Host
            if ($LASTEXITCODE -ne 0) { throw 'NativeAOT 主程序构建失败。' }
        } finally { Pop-Location }

        $coreSrc = Join-Path $pubDir 'yuSnip.exe'
        Copy-Item -LiteralPath $coreSrc -Destination $coreOut -Force

        $nativeSrc = Join-Path $pubDir 'native'
        Copy-Item -LiteralPath $nativeSrc -Destination $nativeOut -Recurse -Force
    }

    # 校验版本号与 11 个必需原生库
    $launcherExe = Get-Item -LiteralPath $launcherOut
    $coreExe = Get-Item -LiteralPath $coreOut
    if ($launcherExe.VersionInfo.FileVersion -ne "$version.0") {
        throw "启动壳版本不匹配：$($launcherExe.VersionInfo.FileVersion)，预期=$version.0"
    }
    if ($coreExe.VersionInfo.FileVersion -ne "$version.0") {
        throw "主程序版本不匹配：$($coreExe.VersionInfo.FileVersion)，预期=$version.0"
    }
    foreach ($dll in $expectedNative) {
        if (-not (Test-Path -LiteralPath (Join-Path $nativeOut $dll))) {
            throw "缺少原生依赖库：$dll"
        }
    }

    $logFile = Join-Path $projectRoot '更新记录.txt'
    if (-not (Test-Path -LiteralPath $logFile)) { $logFile = Join-Path $projectRoot 'CHANGELOG.md' }
    $notes = ''
    if (Test-Path -LiteralPath $logFile) {
        $log = Get-Content -LiteralPath $logFile -Encoding UTF8 -Raw
        $entries = [regex]::Matches($log, '(?m)^### 更新日志[^\r\n]*')
        if ($entries.Count -gt 0) {
            $end = if ($entries.Count -gt 1) { $entries[1].Index } else { $log.Length }
            $notes = $log.Substring($entries[0].Index, $end - $entries[0].Index).Trim()
        }
    }

    if ($StageOnly) {
        Write-Host "暂存构建完成（-StageOnly）："
        Write-Host "  Launcher: $launcherOut ($((Get-Item $launcherOut).Length) bytes)"
        Write-Host "  Core    : $coreOut ($([Math]::Round((Get-Item $coreOut).Length / 1MB, 2)) MB)"
        return @{
            Version        = $version
            StagingDir     = $stagingDir
            LauncherExe    = $launcherOut
            CoreExe        = $coreOut
            PortableZip    = $null
            PortableSha256 = $null
            SetupExe       = $null
            SetupSha256    = $null
            Notes          = $notes
        }
    }

    # 3. 打包便携版 ZIP（根目录附带 portable.flag）
    Write-Host "[3/4] 正在生成便携版 ZIP ..."
    $portableStage = Join-Path $work 'portable-stage'
    Copy-Item -LiteralPath $stagingDir -Destination $portableStage -Recurse -Force
    [IO.File]::WriteAllText((Join-Path $portableStage 'portable.flag'), '', [Text.Encoding]::ASCII)
    $portableZip = Join-Path $OutputDir "yuSnip-$version-Portable.zip"
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($portableStage, $portableZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $portableHash = Get-ReleaseSha256 -LiteralPath $portableZip

    # 4. 使用 Inno Setup 6 编译静默安装引擎 + 自绘原生 Direct2D 安装外壳（PE Overlay）
    $setupExe = $null
    $setupHash = $null
    if (-not $SkipInstaller) {
        Write-Host "[4/4] 正在编译安装版 Setup.exe (原生 Direct2D 外壳 + Inno 引擎) ..."
        $issPath = Join-Path $projectRoot 'installer\yuSnip.iss'
        if (-not (Test-Path -LiteralPath $issPath)) {
            $issPath = Join-Path $scriptRepoRoot 'installer\yuSnip.iss'
        }
        $iscc = (Get-Command iscc -ErrorAction SilentlyContinue).Source
        if (-not $iscc) {
            $cand = @(
                (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe'),
                (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe'),
                (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
            )
            foreach ($c in $cand) {
                if (Test-Path -LiteralPath $c) { $iscc = $c; break }
            }
        }
        if (-not $iscc) {
            throw '未找到 Inno Setup 6 (ISCC.exe)，请先安装 JRSoftware.InnoSetup。'
        }

        $engineBase = 'yuSnip-engine'
        $engineExe = Join-Path $work "$engineBase.exe"
        & $iscc "/DAppVersion=$version" "/DSourceDir=$stagingDir" "/DOutputDir=$work" "/DOutputBaseFilename=$engineBase" $issPath | Out-Host
        if ($LASTEXITCODE -ne 0) { throw 'Inno Setup 编译安装引擎失败。' }
        if (-not (Test-Path -LiteralPath $engineExe)) { throw "未生成安装引擎：$engineExe" }

        $setupUiDir = Join-Path $srcDir 'YuSnipSetupUI'
        if (-not (Test-Path -LiteralPath $setupUiDir -PathType Container)) {
            $setupUiDir = Join-Path $scriptRepoRoot 'src\YuSnipSetupUI'
        }
        if (-not (Test-Path -LiteralPath $setupUiDir -PathType Container)) {
            throw "缺少自定义安装外壳源码目录：$setupUiDir"
        }

        $uiRes = Join-Path $work 'setup_ui.res'
        $uiObj = Join-Path $work 'setup_ui.obj'
        $uiExe = Join-Path $work 'YuSnipSetupUI.exe'
        Push-Location -LiteralPath $setupUiDir
        try {
            $uiBat = Join-Path $work 'build-setup-ui.bat'
            $uiBatContent = @(
                '@echo off',
                'chcp 65001 >nul',
                "call `"$vcvars`" || exit /b 1",
                "rc.exe /nologo /d YUSNIP_VER_MAJOR=$verMajor /d YUSNIP_VER_MINOR=$verMinor /d YUSNIP_VER_PATCH=$verPatch /d YUSNIP_VER_STR=\`"$version.0\`" /fo `"$uiRes`" `"setup_ui.rc`" || exit /b 1",
                "cl.exe /c /O2 /MT /EHsc /std:c++17 /utf-8 /nologo /DUNICODE /D_UNICODE /DYUSNIP_VERSION_STR=L\`"$version\`" /Fo`"$uiObj`" `"setup_ui.cpp`" || exit /b 1",
                "link.exe /NOLOGO /SUBSYSTEM:WINDOWS /OPT:REF /OPT:ICF /OUT:`"$uiExe`" `"$uiObj`" `"$uiRes`" d2d1.lib dwrite.lib ole32.lib shell32.lib user32.lib gdi32.lib advapi32.lib kernel32.lib uuid.lib shlwapi.lib || exit /b 1"
            ) -join "`r`n"
            [IO.File]::WriteAllText($uiBat, $uiBatContent, [Text.Encoding]::Default)
            & cmd.exe /d /c $uiBat | Out-Host
            if ($LASTEXITCODE -ne 0) { throw '原生安装外壳编译失败。' }
        } finally { Pop-Location }

        # 拼接最终安装包：YuSnipSetupUI.exe + yuSnip-engine.exe + 24 字节 footer ("YSSETUP1" + LE uint64 offset + LE uint64 length)
        $baseName = "yuSnip-$version-Setup"
        $setupExe = Join-Path $OutputDir "$baseName.exe"
        $uiBytes = [IO.File]::ReadAllBytes($uiExe)
        $payloadOffset = [uint64]$uiBytes.LongLength
        $engineLen = [uint64](Get-Item -LiteralPath $engineExe).Length

        $outStream = [IO.File]::Create($setupExe)
        try {
            $outStream.Write($uiBytes, 0, $uiBytes.Length)
            $inStream = [IO.File]::OpenRead($engineExe)
            try {
                $inStream.CopyTo($outStream, 1048576)
            } finally {
                $inStream.Dispose()
            }
            $magicBytes = [Text.Encoding]::ASCII.GetBytes('YSSETUP1')
            $offsetBytes = [BitConverter]::GetBytes($payloadOffset)
            $lengthBytes = [BitConverter]::GetBytes($engineLen)
            $outStream.Write($magicBytes, 0, 8)
            $outStream.Write($offsetBytes, 0, 8)
            $outStream.Write($lengthBytes, 0, 8)
        } finally {
            $outStream.Dispose()
        }

        if (-not (Test-Path -LiteralPath $setupExe)) { throw "未生成安装包：$setupExe" }
        $setupInfo = Get-Item -LiteralPath $setupExe
        if ($setupInfo.VersionInfo.FileVersion -ne "$version.0") {
            throw "安装包版本不匹配：$($setupInfo.VersionInfo.FileVersion)，预期=$version.0"
        }
        $setupHash = Get-ReleaseSha256 -LiteralPath $setupExe
    }

    Write-Host "打包完成："
    Write-Host "  Launcher: $launcherOut ($((Get-Item $launcherOut).Length) bytes)"
    Write-Host "  Core    : $coreOut ($([Math]::Round((Get-Item $coreOut).Length / 1MB, 2)) MB)"
    Write-Host "  Portable: $portableZip ($([Math]::Round((Get-Item $portableZip).Length / 1MB, 2)) MB)"
    if ($setupExe) {
        Write-Host "  Setup   : $setupExe ($([Math]::Round((Get-Item $setupExe).Length / 1MB, 2)) MB)"
    }

    return @{
        Version        = $version
        StagingDir     = $stagingDir
        LauncherExe    = $launcherOut
        CoreExe        = $coreOut
        PortableZip    = $portableZip
        PortableSha256 = $portableHash
        SetupExe       = $setupExe
        SetupSha256    = $setupHash
        Notes          = $notes
    }
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\') + '\'
    $resolved = (Resolve-Path -LiteralPath $work -ErrorAction SilentlyContinue).Path
    if ($resolved -and $resolved.StartsWith($tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Path]::GetFileName($resolved) -match '^yuSnip-dist-[a-f0-9]{32}$') {
        Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
    }
}
