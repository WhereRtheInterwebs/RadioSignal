<#
.SYNOPSIS
Builds a ready-to-flash Raspberry Pi OS Lite (64-bit) image with the RadioSignal probe installed, on Windows.

.DESCRIPTION
Publishes the probe for linux-arm64, then runs build-pi-image.sh in a privileged Debian container (Docker Desktop
runs arm64 binaries through its qemu binfmt handler). The result is publish\pi-image\radiosignal-probe-<date>-arm64-lite.img.xz.
The base image is cached in publish\pi-image\cache.

The image takes software updates over the LAN from its paired desktop (Probes page > Update), signed with the update
key that desktop handed over when it paired. -UpdateSigner <pem> instead fixes one desktop's key in the image for every
board (pairing with another desktop then doesn't move updates to it).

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
    # A desktop's public update key (its probe-update-signer.pem) to fix in the image. Default "none": each board takes
    # updates from the desktop it is paired with.
    [string]$UpdateSigner = "none"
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
if ($UpdateSigner -ne "none") {
    if (-not (Test-Path $UpdateSigner)) { throw "No update key at $UpdateSigner." }
    # Into the mounted repo, where the container reads it (a public key)
    New-Item -ItemType Directory -Force (Join-Path $repo "publish\pi-image") | Out-Null
    Copy-Item $UpdateSigner (Join-Path $repo "publish\pi-image\update-signer.pem") -Force
    $signerArgs = @("--update-signer", "publish/pi-image/update-signer.pem")
    Write-Host "== Updates: the image takes only those signed with the key in $UpdateSigner"
} else {
    Write-Host "== Updates: from whichever desktop each board is paired with"
}

Write-Host "== Building the image in Docker"
docker run --rm --privileged -v "${repo}:/src" -w /src debian:trixie `
    bash RadioSignalProbe.Host/image/build-pi-image.sh --probe publish/probe-linux-arm64 --out publish/pi-image --base $Base @signerArgs
if ($LASTEXITCODE -ne 0) { throw "The image build failed" }
