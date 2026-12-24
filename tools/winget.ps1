#requires -version 5.1
<#
.SYNOPSIS
  生成 cs-wd 的 winget 清单（version / installer / defaultLocale 三个 YAML）并调用 winget validate 校验。

.DESCRIPTION
  按 winget-pkgs 要求输出多文件清单到 winget\<Publisher>\<Package>\<Version>\：
    - 从 GitHub release 资产下载 zip 计算 InstallerSha256（也可用 -Sha256 直接给定）
    - 默认取 release 的 published_at 作为 ReleaseDate（也可 -ReleaseDate 覆盖）
    - 生成后调用 `winget validate --manifest <目录>`（-SkipValidate 跳过）

  提交到 winget-pkgs 时把这三个文件放到
  manifests\<首字母小写>\<Publisher>\<Package>\<Version>\ 下（见 docs\WINGET.md）。

.PARAMETER Version
  发布版本号（不带 v），例如 0.4.0；同时决定默认的 tag（v<Version>）和资产名（cs-wd-<Version>-win-x64.zip）。

.PARAMETER Repo
  GitHub 仓库 owner/name，默认 ZHLX2005/cs-wd。

.PARAMETER Tag
  release tag，默认 v<Version>。

.PARAMETER AssetName
  release 资产名，默认 cs-wd-<Version>-win-x64.zip。

.PARAMETER Sha256
  直接指定安装包 SHA256（给定后不下载资产）。

.PARAMETER ReleaseDate
  清单里的 ReleaseDate（yyyy-MM-dd），默认取 release 的发布日期。

.PARAMETER OutDir
  输出目录，默认 <仓库根>\winget\<Publisher>\<Package>\<Version>。

.PARAMETER SkipValidate
  跳过 `winget validate`。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\winget.ps1 -Version 0.4.0
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\winget.ps1 -Version 0.4.1 -Sha256 <hex> -ReleaseDate 2026-12-31
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Repo = 'ZHLX2005/cs-wd',
    [string]$Tag,
    [string]$AssetName,
    [string]$Sha256,
    [string]$ReleaseDate,
    [string]$OutDir,
    [switch]$SkipValidate
)

$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+(\.\d+)+$') { throw "Version 格式不对（应为 0.4.0 这种，不带 v）：$Version" }

$root = Split-Path -Parent $PSScriptRoot
$Publisher = $Repo.Split('/')[0]
$PackageName = 'cs-wd'
$Identifier = "$Publisher.$PackageName"
$SchemaVersion = '1.28.0'

if ([string]::IsNullOrWhiteSpace($Tag)) { $Tag = "v$Version" }
if ([string]::IsNullOrWhiteSpace($AssetName)) { $AssetName = "cs-wd-$Version-win-x64.zip" }
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $root "winget\$Publisher\$PackageName\$Version" }

# 1. 查询 release（拿资产 URL 和发布日期）；失败也继续，用可推导的 URL
$release = $null
try {
    $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/tags/$Tag" `
        -Headers @{ 'User-Agent' = 'cs-wd-winget-script' } -TimeoutSec 20
}
catch {
    Write-Warning "查询 GitHub release 失败（$Tag）：$($_.Exception.Message)"
}

$installerUrl = "https://github.com/$Repo/releases/download/$Tag/$AssetName"
if ($release -and $release.assets) {
    $asset = $release.assets | Where-Object { $_.name -eq $AssetName } | Select-Object -First 1
    if ($asset -and $asset.browser_download_url) { $installerUrl = $asset.browser_download_url }
    else { Write-Warning "release $Tag 里没找到资产 $AssetName，仍按约定 URL 填写" }
}

if ([string]::IsNullOrWhiteSpace($ReleaseDate)) {
    if ($release -and $release.published_at) {
        $ReleaseDate = ([datetime]$release.published_at).ToString('yyyy-MM-dd')
    }
    else {
        $ReleaseDate = (Get-Date).ToString('yyyy-MM-dd')
    }
}

# 2. 计算 SHA256（没给就下载资产）
if ([string]::IsNullOrWhiteSpace($Sha256)) {
    $tmp = Join-Path ([IO.Path]::GetTempPath()) ("cs-wd-winget-" + [guid]::NewGuid().ToString('N') + ".zip")
    try {
        Write-Host "==> 下载 $installerUrl" -ForegroundColor Cyan
        Invoke-WebRequest -Uri $installerUrl -OutFile $tmp -UseBasicParsing
        $Sha256 = (Get-FileHash -Algorithm SHA256 -Path $tmp).Hash
    }
    finally {
        if (Test-Path $tmp) { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
    }
}
$Sha256 = $Sha256.Trim().ToUpperInvariant()

# 3. 写三个 YAML（UTF-8 无 BOM）
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$utf8 = New-Object System.Text.UTF8Encoding($false)

$versionYaml = @'
# yaml-language-server: $schema=https://aka.ms/winget-manifest.version.1.28.0.schema.json

PackageIdentifier: {0}
PackageVersion: {1}
DefaultLocale: en-US
ManifestType: version
ManifestVersion: {2}
'@ -f $Identifier, $Version, $SchemaVersion

$installerYaml = @'
# yaml-language-server: $schema=https://aka.ms/winget-manifest.installer.1.28.0.schema.json

PackageIdentifier: {0}
PackageVersion: {1}
InstallerLocale: en-US
InstallerType: zip
NestedInstallerType: portable
NestedInstallerFiles:
- RelativeFilePath: CsWd.App.exe
UpgradeBehavior: uninstallPrevious
Commands:
- cs-wd
Dependencies:
  PackageDependencies:
  - PackageIdentifier: Microsoft.DotNet.DesktopRuntime.8
ReleaseDate: {2}
Installers:
- Architecture: x64
  InstallerUrl: {3}
  InstallerSha256: {4}
ManifestType: installer
ManifestVersion: {5}
'@ -f $Identifier, $Version, $ReleaseDate, $installerUrl, $Sha256, $SchemaVersion

$localeYaml = @'
# yaml-language-server: $schema=https://aka.ms/winget-manifest.defaultLocale.1.28.0.schema.json

PackageIdentifier: {0}
PackageVersion: {1}
PackageLocale: en-US
Publisher: {2}
PublisherUrl: https://github.com/{2}
PublisherSupportUrl: https://github.com/{3}/issues
PackageName: {4}
PackageUrl: https://github.com/{3}
License: Proprietary
ShortDescription: Lightweight keyboard-driven launcher for Windows (PowerToys Run style), WPF shell + Rust daemon.
Description: |-
  cs-wd is a lightweight, keyboard-driven launcher for Windows inspired by PowerToys Run.
  Press Alt+Space to summon a search box, search history directories, run commands in the
  background with persistent logs, and open browser links. The UI is a thin WPF shell while
  process execution and monitoring are handled by a Rust daemon over a named pipe.
Moniker: cs-wd
Tags:
- launcher
- keyboard
- productivity
- powertoys
- wpf
- rust
ReleaseNotesUrl: https://github.com/{3}/releases/tag/{5}
ManifestType: defaultLocale
ManifestVersion: {6}
'@ -f $Identifier, $Version, $Publisher, $Repo, $PackageName, $Tag, $SchemaVersion

$files = @{
    "$Identifier.yaml"                 = $versionYaml
    "$Identifier.installer.yaml"       = $installerYaml
    "$Identifier.locale.en-US.yaml"    = $localeYaml
}
foreach ($name in $files.Keys) {
    $path = Join-Path $OutDir $name
    [IO.File]::WriteAllText($path, $files[$name], $utf8)
    Write-Host "    $path"
}

# 4. 本地校验
if (-not $SkipValidate) {
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        Write-Host '==> winget validate' -ForegroundColor Cyan
        & winget validate --manifest $OutDir --disable-interactivity
        if ($LASTEXITCODE -ne 0) { throw "winget validate 失败（exit $LASTEXITCODE）" }
    }
    else {
        Write-Warning '未找到 winget，跳过 winget validate'
    }
}

Write-Host ''
Write-Host '完成：' -ForegroundColor Green
Write-Host "  清单目录 : $OutDir"
Write-Host "  SHA256   : $Sha256"
Write-Host "  安装包   : $installerUrl"
Write-Host "  winget-pkgs 目标路径: manifests/$($Publisher.Substring(0, 1).ToLower())/$Publisher/$PackageName/$Version/"
