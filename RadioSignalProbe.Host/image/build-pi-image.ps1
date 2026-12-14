<#
.SYNOPSIS
Builds a ready-to-flash Raspberry Pi OS Lite (64-bit) image with the RadioSignal probe installed, on Windows.

.DESCRIPTION
Publishes the probe for linux-arm64, then runs build-pi-image.sh in a privileged Debian container (Docker Desktop
runs arm64 binaries through its qemu binfmt handler). The result is publish\pi-image\radiosignal-probe-<date>-arm64-lite.img.xz.
The base image is cached in publish\pi-image\cache.

The image takes software updates over the LAN from its paired desktop (Probes page > Update). When this machine's
desktop already has an update key (%LOCALAPPDATA%\RadioSignal\probe-update-signer.pem, made the first time the Probes
page offers an update), the image takes only updates signed with it. Otherwise each board pins the key of the first
desktop that updates it.

.EXAMPLE
.\RadioSignalProbe.Host\image\build-pi-image.ps1

.EXAMPLE
.\RadioSignalProbe.Host\image\build-pi-image.ps1 -Base https://downloads.raspberrypi.com/raspios_lite_arm64/images/raspios_lite_arm64-2026-12-05/2026-12-05-raspios-trixie-arm64-lite.img.xz
#>
param(
    # The Raspberry Pi OS Lite arm64 .img.xz to start from (default: the newest)
    [string]$Base = "https://downloads.raspberrypi.com/raspios_lite_arm64_latest",
    # Skip dotnet publish and use what is already in publish\probe-linux-arm64
    [switch]$NoPublish,
    # The desktop's public update key to pin in the image (default: this machine's desktop's, if it has one). "none": don't pin.
    [string]$UpdateSigner = (Join-Path $env:LOCALAPPDATA "RadioSignal\probe-update-signer.pem")
)
$ErrorActionPreference = "Stop"

$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$probe = Join-Path $repo "publish\probe-linux-arm64"

if (-not $NoPublish) {
    Write-Host "== Publishing the probe for linux-arm64"
    if (Test-Path $probe) { Remove-Item -Recurse -Force $probe }
    # Stamped like build-probe-update.ps1's bundles, so the Probes page can tell builds apart
    $commit = (git -C $repo rev-parse --short HEAD).Trim()
    if (git -C $repo status --porcelain --untracked-files=no) { $commit += "-dirty" }
    $version = "{0:yyyy.MMdd.HHmm}+{1}" -f (Get-Date).ToUniversalTime(), $commit
    dotnet publish (Join-Path $repo "RadioSignalProbe.Host") -c Release -r linux-arm64 --self-contained -o $probe `
        "-p:InformationalVersion=$version" -p:IncludeSourceRevisionInInformationalVersion=false
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
}

docker version --format "{{.Server.Version}}" *> $null
if ($LASTEXITCODE -ne 0) { throw "Docker isn't running: start Docker Desktop." }

$signerArgs = @()
if ($UpdateSigner -ne "none" -and (Test-Path $UpdateSigner)) {
    # Into the mounted repo, where the container reads it (a public key)
    New-Item -ItemType Directory -Force (Join-Path $repo "publish\pi-image") | Out-Null
    Copy-Item $UpdateSigner (Join-Path $repo "publish\pi-image\update-signer.pem") -Force
    $signerArgs = @("--update-signer", "publish/pi-image/update-signer.pem")
    Write-Host "== Updates: the image takes only those signed with the key in $UpdateSigner"
} else {
    Write-Host "== Updates: no desktop key to pin (each board pins the first desktop that updates it)"
}

Write-Host "== Building the image in Docker"
docker run --rm --privileged -v "${repo}:/src" -w /src debian:trixie `
    bash RadioSignalProbe.Host/image/build-pi-image.sh --probe publish/probe-linux-arm64 --out publish/pi-image --base $Base @signerArgs
if ($LASTEXITCODE -ne 0) { throw "The image build failed" }
