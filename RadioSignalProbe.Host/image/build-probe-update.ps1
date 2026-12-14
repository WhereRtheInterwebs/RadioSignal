<#
.SYNOPSIS
Builds a probe update bundle that the desktop's Probes page sends to paired Linux probes over the LAN.

.DESCRIPTION
Publishes the probe (self-contained, for linux-arm64 by default), stamps it with a version made of the UTC build time
and the git commit (e.g. 2026.1214.1530+e553d35, "-dirty" with uncommitted changes), and packs it into
publish\probe-update\radiosignal-probe-<runtime>.tar.gz with a .json manifest beside it. The desktop finds the bundle
there (Probe:UpdateFolder sets another folder), signs it with its update key and offers it on the Probes page.

.EXAMPLE
.\RadioSignalProbe.Host\image\build-probe-update.ps1

.EXAMPLE
.\RadioSignalProbe.Host\image\build-probe-update.ps1 -Runtime linux-x64
#>
param(
    # The probe's runtime: linux-arm64 (Raspberry Pi OS 64-bit) or linux-x64
    [string]$Runtime = "linux-arm64",
    # Where the bundle goes (the desktop's default Probe:UpdateFolder)
    [string]$Out
)
$ErrorActionPreference = "Stop"

$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if (-not $Out) { $Out = Join-Path $repo "publish\probe-update" }
$publish = Join-Path $repo "publish\probe-$Runtime"

$commit = (git -C $repo rev-parse --short HEAD).Trim()
if (git -C $repo status --porcelain --untracked-files=no) { $commit += "-dirty" }
$version = "{0:yyyy.MMdd.HHmm}+{1}" -f (Get-Date).ToUniversalTime(), $commit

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
    builtAt = (Get-Date).ToUniversalTime().ToString("o")
} | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $Out "radiosignal-probe-$Runtime.json")

$size = (Get-Item $bundle).Length
Write-Host ("== {0} ({1:0.0} MB). On the desktop's Probes page, click Update on the probe." -f $version, ($size / 1MB))
