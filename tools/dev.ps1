#requires -version 5.1
<#
.SYNOPSIS
  cs-wd 开发版快速构建 + 全局入口切换（shim / PATH / 注册表 / daemon）。

.DESCRIPTION
  让本机全局 `cs-wd` 始终指向仓库里的最新开发构建，不必每次走完整 release 发布：
    1. 构建 Rust daemon + WPF App（Debug 默认，快；-Release 可切发布编译）
    2. 把 shim 同步到固定位置与 Start Menu，并注册 App Paths / PATH / 开机自启（Run）
    3. -Mode link（默认）：写 %LOCALAPPDATA%\cs-wd\dev.txt 指向仓库构建产物，
       shim 解析优先级 dev.txt > latest.txt > releases\；此后 Win+R / Win+S / cs-wd 都跑开发版
    4. -Mode publish：撤掉 dev.txt，把当前构建作为正式 release 落入 releases\<时间戳>_v<版本>
       并更新 latest.txt（不 bump version、不打包、不打 tag）
    5. -Mode build：只构建，不动本机全局入口

  常驻实例不会自动重启（单实例互斥体 + 全局热键会冲突）。改完代码后按热键唤起，
  若仍是旧实例，托盘右键「退出」再 Win+R 输入 cs-wd 即可加载新构建。

.PARAMETER Mode
  link（默认，全局入口指向开发构建）| publish（落 release 目录并撤销 dev 指针）| build（只构建）

.PARAMETER Configuration
  Debug（默认，增量编译最快）| Release

.PARAMETER Restart
  在 link / publish 后主动结束当前 CsWd.App 与 daemon 并通过 shim 重启。
  会中断正在运行的后台任务，仅在确认没有需要保留的任务时使用。

.PARAMETER NoDaemon
  跳过 Rust daemon 构建与同步（只改 WPF 时加快迭代）。

.PARAMETER RustToolchain
  cargo 使用的 rustup toolchain，默认 stable-x86_64-pc-windows-gnu。

.PARAMETER MingwBin
  mingw 的 bin 目录，会临时加到 PATH 前面供 gnu 链接使用。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\dev.ps1
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\dev.ps1 -Mode publish -Configuration Release
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\dev.ps1 -NoDaemon
#>
[CmdletBinding()]
param(
    [ValidateSet('link', 'publish', 'build')]
    [string]$Mode = 'link',
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',
    [switch]$Restart,
    [switch]$NoDaemon,
    [string]$RustToolchain = 'stable-x86_64-pc-windows-gnu',
    [string]$MingwBin = 'D:\a_asm\rust\mingw\mingw64\bin'
)

$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$dataDir = Join-Path $env:LOCALAPPDATA 'cs-wd'
$releasesDir = Join-Path $dataDir 'releases'
$devPointer = Join-Path $dataDir 'dev.txt'
$latestFile = Join-Path $dataDir 'latest.txt'
$shimTarget = Join-Path $dataDir 'cs-wd.exe'
$daemonTarget = Join-Path $dataDir 'cs-wd-daemon.exe'
$startMenuShim = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\cs-wd.exe'

$appProject = Join-Path $root 'src\CsWd.App\CsWd.App.csproj'
$daemonManifest = Join-Path $root 'src\cs-wd-daemon\Cargo.toml'
$shimProject = Join-Path $root 'tools\shim\cs-wd-shim.csproj'
$shimPublish = Join-Path $root 'tools\shim\publish'

$appOut = Join-Path $root "src\CsWd.App\bin\$Configuration\net8.0-windows"
$appExe = Join-Path $appOut 'CsWd.App.exe'

function Copy-FileWithRetry {
    param([string]$Source, [string]$Destination)
    for ($i = 0; $i -lt 15; $i++) {
        try {
            Copy-Item -Path $Source -Destination $Destination -Force -ErrorAction Stop
            return
        }
        catch {
            if ($i -eq 14) { throw }
            Start-Sleep -Milliseconds 200
        }
    }
}

function Set-UserPathEntry {
    param([string]$Directory)
    $current = [Environment]::GetEnvironmentVariable('Path', 'User')
    if ($null -eq $current) { $current = '' }
    $parts = @($current -split ';' | Where-Object { $_ -ne '' })
    if ($parts | Where-Object { $_.TrimEnd('\') -ieq $Directory.TrimEnd('\') }) { return }
    $parts += $Directory
    [Environment]::SetEnvironmentVariable('Path', ($parts -join ';'), 'User')
    # 当前进程也加上，便于随后直接敲 cs-wd
    if ($env:Path -notlike "*$Directory*") { $env:Path = "$Directory;$env:Path" }
    Write-Host "    已将 $Directory 加入用户 PATH"
}

New-Item -ItemType Directory -Force -Path $dataDir | Out-Null

# 1. Rust daemon
if (-not $NoDaemon) {
    Write-Host '==> 1/4 构建 Rust daemon' -ForegroundColor Cyan
    if ($MingwBin -and (Test-Path $MingwBin)) { $env:PATH = "$MingwBin;$env:PATH" }
    if ($RustToolchain) { $env:RUSTUP_TOOLCHAIN = $RustToolchain }
    & cargo build --manifest-path $daemonManifest
    if ($LASTEXITCODE -ne 0) { throw 'Rust daemon 构建失败' }
    $daemonExe = Join-Path $root 'src\cs-wd-daemon\target\debug\cs-wd-daemon.exe'
    if (-not (Test-Path $daemonExe)) { throw "找不到 daemon 产物：$daemonExe" }
    # 正在运行的 daemon 会锁住 exe；-Restart 先停旧进程，否则写旁挂文件等下次重启生效，不打断后台任务
    if ($Restart) {
        Get-Process -Name 'cs-wd-daemon' -ErrorAction SilentlyContinue | Stop-Process -Force
        Start-Sleep -Milliseconds 400
    }
    try {
        Copy-FileWithRetry -Source $daemonExe -Destination $daemonTarget
        Write-Host "    daemon -> $daemonTarget"
    }
    catch {
        $pending = "$daemonTarget.next"
        Copy-Item -Path $daemonExe -Destination $pending -Force
        Write-Warning "daemon 正被运行中的实例占用，新二进制已暂存 $pending，下次重启 daemon 前替换即可"
    }
}

# 2. WPF 应用
Write-Host '==> 2/4 构建 WPF 应用' -ForegroundColor Cyan
& dotnet build $appProject -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { throw 'WPF 应用构建失败' }
if (-not (Test-Path $appExe)) { throw "找不到应用产物：$appExe" }

if ($Mode -eq 'build') {
    Write-Host "开发构建完成：$appExe" -ForegroundColor Green
    return
}

# 3. shim + 全局入口注册
Write-Host '==> 3/4 同步 shim 并注册全局入口' -ForegroundColor Cyan
& dotnet publish $shimProject -c Release -o $shimPublish --nologo
if ($LASTEXITCODE -ne 0) { throw 'shim 构建失败' }
Copy-FileWithRetry -Source (Join-Path $shimPublish 'cs-wd.exe') -Destination $shimTarget
Copy-FileWithRetry -Source $shimTarget -Destination $startMenuShim

$appPathsKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\App Paths\cs-wd.exe'
New-Item -Path $appPathsKey -Force | Out-Null
New-ItemProperty -Path $appPathsKey -Name '(Default)' -Value $shimTarget -PropertyType String -Force | Out-Null
New-ItemProperty -Path $appPathsKey -Name 'Path' -Value $dataDir -PropertyType String -Force | Out-Null
Set-UserPathEntry -Directory $dataDir

$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$runValue = (Get-ItemProperty -Path $runKey -Name 'CsWd' -ErrorAction SilentlyContinue).CsWd
if ($null -ne $runValue) {
    Set-ItemProperty -Path $runKey -Name 'CsWd' -Value ('"' + $shimTarget + '"')
}

# 4. 模式切换
Write-Host '==> 4/4 切换指向' -ForegroundColor Cyan
if ($Mode -eq 'link') {
    [IO.File]::WriteAllText($devPointer, $appExe, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "    开发指针 $devPointer -> $appExe"
}
else {
    if (Test-Path $devPointer) { Remove-Item $devPointer -Force }
    New-Item -ItemType Directory -Force -Path $releasesDir | Out-Null
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $version = (Get-Item $appExe).VersionInfo.FileVersion
    if ([string]::IsNullOrWhiteSpace($version)) { $version = '0.0.0.0' }
    $releaseName = "${stamp}_v$version"
    $releaseDir = Join-Path $releasesDir $releaseName
    New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null
    Copy-Item -Path (Join-Path $appOut '*') -Destination $releaseDir -Recurse -Force
    $tmpPointer = "$latestFile.tmp"
    Set-Content -Path $tmpPointer -Value (Join-Path 'releases' (Join-Path $releaseName 'CsWd.App.exe')) -Encoding ASCII
    Move-Item -Path $tmpPointer -Destination $latestFile -Force
    Write-Host "    已发布 release -> $releaseDir"
}

if ($Restart) {
    Get-Process -Name 'CsWd.App' -ErrorAction SilentlyContinue | Stop-Process -Force
    Get-Process -Name 'cs-wd-daemon' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500
    Start-Process -FilePath $shimTarget
    Write-Host '    已通过 shim 重启开发版'
}
else {
    Write-Host '    常驻实例未重启：托盘右键「退出」后 Win+R 输入 cs-wd 即加载新构建。'
}

Write-Host ''
Write-Host '完成：' -ForegroundColor Green
Write-Host "  应用    : $appExe"
Write-Host "  入口    : $shimTarget (Win+R / Win+S / PATH: cs-wd)"
Write-Host "  模式    : $Mode"
