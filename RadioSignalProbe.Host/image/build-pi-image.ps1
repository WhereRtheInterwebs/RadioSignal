<#
.SYNOPSIS
Builds a ready-to-flash Raspberry Pi OS Lite (64-bit) image with the RadioSignal probe installed, on Windows.

.DESCRIPTION
Publishes the probe for linux-arm64, then runs build-pi-image.sh in a privileged Debian container (Docker Desktop
runs arm64 binaries through its qemu binfmt handler). The result is publish\pi-image\radiosignal-probe-<date>-arm64-lite.img.xz.
The base image is cached in publish\pi-image\cache.

.EXAMPLE
.\RadioSignalProbe.Host\image\build-pi-image.ps1

.EXAMPLE
.\RadioSignalProbe.Host\image\build-pi-image.ps1 -Base https://downloads.raspberrypi.com/raspios_lite_arm64/images/raspios_lite_arm64-2026-12-05/2026-12-05-raspios-trixie-arm64-lite.img.xz
#>
param(
    # The Raspberry Pi OS Lite arm64 .img.xz to start from (default: the newest)
    [string]$Base = "https://downloads.raspberrypi.com/raspios_lite_arm64_latest",
    # Skip dotnet publish and use what is already in publish\probe-linux-arm64
    [switch]$NoPublish
)
$ErrorActionPreference = "Stop"

$repo = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$probe = Join-Path $repo "publish\probe-linux-arm64"

if (-not $NoPublish) {
    Write-Host "== Publishing the probe for linux-arm64"
    if (Test-Path $probe) { Remove-Item -Recurse -Force $probe }
    dotnet publish (Join-Path $repo "RadioSignalProbe.Host") -c Release -r linux-arm64 --self-contained -o $probe
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
}

docker version --format "{{.Server.Version}}" *> $null
if ($LASTEXITCODE -ne 0) { throw "Docker isn't running: start Docker Desktop." }

Write-Host "== Building the image in Docker"
docker run --rm --privileged -v "${repo}:/src" -w /src debian:trixie `
    bash RadioSignalProbe.Host/image/build-pi-image.sh --probe publish/probe-linux-arm64 --out publish/pi-image --base $Base
if ($LASTEXITCODE -ne 0) { throw "The image build failed" }
