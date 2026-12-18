<#
.SYNOPSIS
Builds a probe update bundle that the desktop's Probes page sends to paired Linux probes over the LAN.

.DESCRIPTION
Publishes the probe (self-contained, for linux-arm64 by default), stamps it with its version (probe-version.ps1: the
<Version> in RadioSignalProbe.Host.csproj as a local pre-release, e.g. 1.0.0-dev.202612181530+e553d35, or that version
exactly with -Release), and packs it into
publish\probe-update\radiosignal-probe-<runtime>.tar.gz with a .json manifest beside it. The desktop finds the bundle
there (Probe:UpdateFolder sets another folder), signs it with its update key and offers it on the Probes page.

.EXAMPLE
.\RadioSignalProbe.Host\image\build-probe-update.ps1

.EXAMPLE
.\RadioSignalProbe.Host\image\build-probe-update.ps1 -Runtime linux-x64

.EXAMPLE
.\RadioSignalProbe.Host\image\build-probe-update.ps1 -Release
The csproj version exactly, as the release workflow (.github/workflows/probe-release.yml) builds it.
#>
param(
    # The probe's runtime: linux-arm64 (Raspberry Pi OS 64-bit) or linux-x64
    [string]$Runtime = "linux-arm64",
    # Where the bundle goes (the desktop's default Probe:UpdateFolder)
    [string]$Out,
    # Stamp the csproj version exactly instead of a dev pre-release of it
    [switch]$Release
)
$ErrorActionPreference = "Stop"

$repo = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
if (-not $Out) { $Out = Join-Path $repo "publish/probe-update" }
$publish = Join-Path $repo "publish/probe-$Runtime"

$version = & (Join-Path $PSScriptRoot "probe-version.ps1") -Release:$Release

Write-Host "== Publishing the probe $version for $Runtime"
if (Test-Path $publish) { Remove-Item -Recurse -Force $publish }
dotnet publish (Join-Path $repo "RadioSignalProbe.Host") -c Release -r $Runtime --self-contained -o $publish `
    "-p:InformationalVersion=$version" -p:IncludeSourceRevisionInInformationalVersion=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

New-Item -ItemType Directory -Force $Out | Out-Null
$name = "radiosignal-probe-$Runtime.tar.gz"
$bundle = Join-Path $Out $name
$staging = "$bundle.tmp"
Write-Host "== Packing $bundle"
# Windows' own tar (bsdtar) writes a gzip'd tar that GNU tar on the probe unpacks. By full path: a Git for Windows tar
# earlier on PATH takes "C:\..." for a remote host.
$tar = if ($IsWindows -or $env:OS -eq "Windows_NT") { Join-Path $env:SystemRoot "System32\tar.exe" } else { "tar" }
& $tar -czf $staging -C $publish .
if ($LASTEXITCODE -ne 0) { throw "tar failed" }
Move-Item -Force $staging $bundle

[ordered]@{
    version = $version
    runtime = $Runtime
    file    = $name
    sha256  = (Get-FileHash -Algorithm SHA256 $bundle).Hash.ToLowerInvariant()
    builtAt = (Get-Date).ToUniversalTime().ToString("o")
} | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $Out "radiosignal-probe-$Runtime.json")

$size = (Get-Item $bundle).Length
Write-Host ("== {0} ({1:0.0} MB). On the desktop's Probes page, click Update on the probe." -f $version, ($size / 1MB))
