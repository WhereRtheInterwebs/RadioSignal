<#
.SYNOPSIS
    Downloads the Android libhackrf.so / libusb1.0.so / libopus.so that GitHub Actions built, into out/arm64-v8a/.

.DESCRIPTION
    Use this instead of build-android.ps1 when you don't have the NDK. Takes the newest release whose tag starts
    with native-android-. Needs the GitHub CLI (gh), signed in if the repository is private.
    Runs automatically from the RadioSignalProbe build when the libraries are missing.
#>
param(
    [string] $Repo = 'WhereRtheInterwebs/RadioSignal',
    [string] $Tag,
    [string] $OutDir = (Join-Path $PSScriptRoot 'out\arm64-v8a')
)
$ErrorActionPreference = 'Stop'

if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
    throw 'The GitHub CLI (gh) is needed: https://cli.github.com/ (then run: gh auth login). Or build locally with build-android.ps1.'
}
if (-not $Tag) {
    $Tag = (gh release list --repo $Repo --limit 50 --json tagName --jq '.[].tagName' | Where-Object { $_ -like 'native-android-*' } | Select-Object -First 1)
    if (-not $Tag) { throw "No native-android-* release in $Repo yet. Push a tag like native-android-1 to build one, or run build-android.ps1." }
}
New-Item -ItemType Directory -Force $OutDir | Out-Null
Write-Host "Downloading $Tag from $Repo ..."
gh release download $Tag --repo $Repo --dir $OutDir --clobber
if ($LASTEXITCODE -ne 0) { throw 'gh release download failed' }
Write-Host "Done: $OutDir"
