<#
.SYNOPSIS
    Puts the built Android probe APK in publish/android-probe, signed and checked, for the android-probe-release workflow.

.DESCRIPTION
    Run after `dotnet build RadioSignalProbe -c Release`. With -Release it signs with the release key, from the
    environment: KEYSTORE_BASE64 (the keystore file) and KEYSTORE_PASSWORD. Without it, the APK keeps the debug
    signature the build gave it, and is named so. Either way it checks the version, that no debug key signs a release,
    and that the native libraries are inside.
    Needs the Android SDK build tools (ANDROID_HOME) and Java (JAVA_HOME).
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [string] $Alias = 'radiosignal-probe',
    [switch] $Release
)
$ErrorActionPreference = 'Stop'

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$built = Join-Path $PSScriptRoot 'bin/Release/net11.0-android'
$out = Join-Path $repo 'publish/android-probe'
$tools = Get-ChildItem (Join-Path $env:ANDROID_HOME 'build-tools') -Directory |
    Where-Object Name -match '^\d+(\.\d+)+$' | Sort-Object { [version]$_.Name } | Select-Object -Last 1
if (-not $tools) { throw "No build tools in $env:ANDROID_HOME" }
# The jar, not apksigner.bat: the batch file mangles some arguments
$java = Join-Path $env:JAVA_HOME 'bin/java'
$apksigner = Join-Path $tools.FullName 'lib/apksigner.jar'

if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory -Force $out | Out-Null

if ($Release) {
    if (-not $env:KEYSTORE_BASE64 -or -not $env:KEYSTORE_PASSWORD) { throw 'KEYSTORE_BASE64 and KEYSTORE_PASSWORD are needed to sign a release.' }
    $apk = Join-Path $out "radiosignal-probe-android-$Version.apk"
    $keystore = Join-Path ([IO.Path]::GetTempPath()) "radiosignal-$([guid]::NewGuid().ToString('N')).keystore"
    try {
        [IO.File]::WriteAllBytes($keystore, [Convert]::FromBase64String($env:KEYSTORE_BASE64))
        # Replaces the debug signature. The password goes by environment, not on the command line.
        & $java -jar $apksigner sign --ks $keystore --ks-key-alias $Alias --ks-pass env:KEYSTORE_PASSWORD `
            --out $apk (Join-Path $built 'com.radiosignal.probe-Signed.apk')
        if ($LASTEXITCODE -ne 0) { throw 'Signing failed: check the keystore, its password and the alias.' }
    }
    finally {
        if (Test-Path $keystore) { Remove-Item $keystore -Force }
    }
    Remove-Item "$apk.idsig" -ErrorAction Ignore
}
else {
    $apk = Join-Path $out "radiosignal-probe-android-$Version-debug-signed.apk"
    Copy-Item (Join-Path $built 'com.radiosignal.probe-Signed.apk') $apk
}

$certs = & $java -jar $apksigner verify --print-certs $apk
if ($LASTEXITCODE -ne 0) { throw 'The APK signature does not verify.' }
$certs | Write-Host
if ($Release -and ($certs -match 'CN=Android Debug')) { throw 'The release is signed with a debug key.' }
$digest = ($certs | Select-String 'certificate SHA-256 digest: ([0-9a-f]{64})' | Select-Object -First 1).Matches.Groups[1].Value
if (-not $digest) { throw 'No signing certificate digest found.' }

$parts = [version]$Version
$code = $parts.Major * 10000 + $parts.Minor * 100 + $parts.Build
$badging = (& (Join-Path $tools.FullName 'aapt2') dump badging $apk) -join "`n"
if ($badging -notmatch "versionCode='$code' versionName='$([regex]::Escape($Version))'") { throw "The APK isn't version $Version ($code)." }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::OpenRead($apk)
try { $entries = $zip.Entries.FullName } finally { $zip.Dispose() }
foreach ($lib in 'libhackrf.so', 'libusb1.0.so', 'libopus.so', 'librtlsdr.so') {
    if ($entries -notcontains "lib/arm64-v8a/$lib") { throw "$lib is missing from the APK." }
}

$name = Split-Path $apk -Leaf
[IO.File]::WriteAllText("$apk.sha256", "$((Get-FileHash $apk).Hash.ToLowerInvariant())  $name`n")
[IO.File]::WriteAllText((Join-Path $out 'certificate-sha256.txt'), "$digest`n")
Compress-Archive -Path (Join-Path $repo 'LICENSE'), (Join-Path $repo 'THIRD-PARTY-NOTICES.md'), (Join-Path $repo 'licenses') -DestinationPath (Join-Path $out 'licenses.zip')
Write-Host "Ready: $apk"
