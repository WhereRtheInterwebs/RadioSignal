<#
.SYNOPSIS
    Builds libusb, a patched libhackrf and libopus as Android shared libraries (.so) for RadioSignal.

.DESCRIPTION
    1. Downloads the libusb release tarball (once) and builds libusb1.0.so with ndk-build.
    2. Copies the libhackrf host sources out of -HackrfSource (which is never modified), applies
       hackrf-open-by-fd.patch, and builds libhackrf.so with CMake + the NDK toolchain, with
       DISABLE_USB_DEVICE_DISCOVERY on so hackrf_init works for a non-root app.
    3. With -RtlsdrSource: copies the librtlsdr sources out of it (never modified), applies rtlsdr-open-by-fd.patch,
       and builds librtlsdr.so the same way, for RTL-SDR dongles.
    4. Downloads the libopus release tarball (once, hash-checked) and builds libopus.so (float, NEON) with CMake.
       The Concentus Opus library finds it in the APK and uses it instead of its C# encoder, for the stations the
       probe codes as audio.
    5. Copies the libraries to out/<abi>/ and checks that libhackrf.so and librtlsdr.so export their open-by-fd
       function, have unversioned SONAMEs and link against libusb1.0.so, and that libopus.so exports the encoder.

    -OpusOnly builds only step 4 (no HackRF source needed). -RtlsdrOnly builds only steps 1 and 3.

    The .so files go in the APK's native library folder (lib/<abi>/). DllImport("hackrf") in
    RadioSignal/Hardware/LibHackrf.cs resolves to libhackrf.so there without code changes, and DllImport("rtlsdr")
    in LibRtlSdr.cs to librtlsdr.so.

.PARAMETER HackrfSource
    Root of the HackRF source release (the folder that contains host/), e.g. C:\Users\you\Downloads\hackrf-2026.01.3.
    Required unless -OpusOnly or -RtlsdrOnly.

.PARAMETER RtlsdrSource
    Root of the librtlsdr source (the folder that contains src/librtlsdr.c): the rtl-sdr-blog fork, tag V1.4.1, the
    same release as the Windows rtlsdr.dll. Optional: without it, librtlsdr.so is not built.

.PARAMETER RtlsdrOnly
    Build only libusb1.0.so and librtlsdr.so, leaving libhackrf.so and libopus.so in out/ as they are.

.PARAMETER OpusVersion
    libopus release to build (downloaded from downloads.xiph.org, SHA-256 checked for versions this script knows).

.PARAMETER OpusOnly
    Build only libopus.so, leaving libhackrf.so and libusb1.0.so in out/ as they are.

.PARAMETER NdkPath
    Android NDK root. Defaults to $env:ANDROID_NDK_HOME, $env:ANDROID_NDK_ROOT, or the newest ndk\<version> under
    $env:ANDROID_HOME, %LOCALAPPDATA%\Android\Sdk or C:\Program Files (x86)\Android\android-sdk.

.PARAMETER Abi
    Android ABI. arm64-v8a covers the Pixel 9 and every current phone.

.PARAMETER ApiLevel
    Minimum Android API level the libraries are built for.

.PARAMETER LibusbVersion
    libusb release to build. Must be 1.0.24 or newer (LIBUSB_OPTION_NO_DEVICE_DISCOVERY, libusb_wrap_sys_device).

.PARAMETER Ninja
    Path to ninja.exe. Defaults to ninja on PATH, the Android SDK's cmake\<version>\bin, or Visual Studio's bundled copy.

.EXAMPLE
    .\native\android\build-android.ps1 -HackrfSource C:\Users\Mark\Downloads\hackrf-2026.01.3
#>
[CmdletBinding()]
param(
    [string] $HackrfSource,
    [string] $RtlsdrSource,
    [switch] $RtlsdrOnly,
    [string] $OpusVersion = '1.5.2',
    [switch] $OpusOnly,
    [string] $NdkPath,
    [string] $Abi = 'arm64-v8a',
    [int] $ApiLevel = 26,
    [string] $LibusbVersion = '1.0.29',
    [string] $Ninja,
    [string] $WorkDir = (Join-Path $PSScriptRoot 'build'),
    [string] $OutDir = (Join-Path $PSScriptRoot 'out')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Native {
    param([string] $Exe, [string[]] $Arguments)
    Write-Host "> $Exe $($Arguments -join ' ')" -ForegroundColor DarkGray
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Exe failed with exit code $LASTEXITCODE" }
}

function Get-SdkRoots {
    @($env:ANDROID_HOME, $env:ANDROID_SDK_ROOT,
      (Join-Path $env:LOCALAPPDATA 'Android\Sdk'),
      'C:\Program Files (x86)\Android\android-sdk') | Where-Object { $_ -and (Test-Path $_) }
}

function Resolve-Ndk {
    if ($NdkPath) { return (Resolve-Path $NdkPath).Path }
    foreach ($candidate in @($env:ANDROID_NDK_HOME, $env:ANDROID_NDK_ROOT)) {
        if ($candidate -and (Test-Path $candidate)) { return (Resolve-Path $candidate).Path }
    }
    foreach ($sdk in Get-SdkRoots) {
        $ndkDir = Join-Path $sdk 'ndk'
        if (Test-Path $ndkDir) {
            $newest = Get-ChildItem $ndkDir -Directory |
                Sort-Object { try { [version]$_.Name } catch { [version]'0.0' } } -Descending |
                Select-Object -First 1
            if ($newest) { return $newest.FullName }
        }
    }
    throw @"
No Android NDK found. Install one (Android Studio > SDK Manager > SDK Tools > NDK (Side by side), or
  sdkmanager "ndk;29.0.14206865"
) and either set ANDROID_NDK_HOME or pass -NdkPath.
"@
}

function Resolve-Ninja {
    if ($Ninja) { return (Resolve-Path $Ninja).Path }
    $onPath = Get-Command ninja -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    foreach ($sdk in Get-SdkRoots) {
        $found = Get-ChildItem (Join-Path $sdk 'cmake') -Filter ninja.exe -Recurse -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($found) { return $found.FullName }
    }
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        foreach ($vs in & $vswhere -all -property installationPath) {
            $candidate = Join-Path $vs 'Common7\IDE\CommonExtensions\Microsoft\CMake\Ninja\ninja.exe'
            if (Test-Path $candidate) { return $candidate }
        }
    }
    throw 'ninja.exe not found. Install the Android SDK "CMake" package or pass -Ninja <path>.'
}

# Builds libopus.so (step 3) into the work folder and returns its path.
function Build-Opus {
    $opusDir = Join-Path $WorkDir "opus-$OpusVersion"
    if (-not (Test-Path $opusDir)) {
        $tarball = Join-Path $WorkDir "opus-$OpusVersion.tar.gz"
        if (-not (Test-Path $tarball)) {
            $url = "https://downloads.xiph.org/releases/opus/opus-$OpusVersion.tar.gz"
            Write-Host "Downloading $url"
            Invoke-WebRequest -Uri $url -OutFile $tarball
        }
        # Published hashes of releases this script has built from; any other version is accepted but only reported.
        $knownOpusHashes = @{
            '1.5.2' = '65C1D2F78B9F2FB20082C38CBE47C951AD5839345876E46941612EE87F9A7CE1'
        }
        $hash = (Get-FileHash $tarball -Algorithm SHA256).Hash
        Write-Host "SHA-256 $hash  $(Split-Path $tarball -Leaf)"
        if ($knownOpusHashes.ContainsKey($OpusVersion) -and $hash -ne $knownOpusHashes[$OpusVersion]) {
            Remove-Item $tarball
            throw "opus $OpusVersion tarball hash mismatch (expected $($knownOpusHashes[$OpusVersion])). Deleted it; re-run to download again."
        }
        Invoke-Native 'tar' @('-xzf', $tarball, '-C', $WorkDir) | Out-Host
    }

    $opusBuild = Join-Path $WorkDir "opus-$Abi"
    if (Test-Path $opusBuild) { Remove-Item -Recurse -Force $opusBuild }
    # Native tool output goes to the console, not into this function's return value
    # Float build (the C# side hands it floats); NEON is detected for arm64. CMake's Android platform leaves the
    # SONAME unversioned (libopus.so), which is the only kind Android loads from an APK.
    Invoke-Native $cmake @(
        '-S', $opusDir,
        '-B', $opusBuild,
        '-G', 'Ninja',
        "-DCMAKE_MAKE_PROGRAM=$ninjaExe",
        "-DCMAKE_TOOLCHAIN_FILE=$toolchain",
        "-DANDROID_ABI=$Abi",
        "-DANDROID_PLATFORM=android-$ApiLevel",
        '-DCMAKE_BUILD_TYPE=Release',
        '-DBUILD_SHARED_LIBS=ON',
        '-DOPUS_BUILD_SHARED_LIBRARY=ON',
        '-DOPUS_BUILD_TESTING=OFF',
        '-DOPUS_BUILD_PROGRAMS=OFF',
        '-DOPUS_INSTALL_PKG_CONFIG_MODULE=OFF',
        '-DOPUS_INSTALL_CMAKE_CONFIG_MODULE=OFF') | Out-Host
    Invoke-Native $cmake @('--build', $opusBuild, '--target', 'opus') | Out-Host
    $so = Get-ChildItem $opusBuild -Recurse -Filter 'libopus.so' | Select-Object -First 1
    if (-not $so) { throw "libopus build did not produce libopus.so under $opusBuild" }
    return $so.FullName
}

# Copies libopus.so to the output and checks it is one Android can load and Concentus can use.
function Publish-Opus([string] $opusSo, [string] $abiOut) {
    $outSo = Join-Path $abiOut 'libopus.so'
    Copy-Item $opusSo $outSo -Force
    $llvmBin = Get-ChildItem (Join-Path $ndk 'toolchains\llvm\prebuilt') -Directory | Select-Object -First 1
    $readelf = Join-Path $llvmBin.FullName 'bin\llvm-readelf.exe'
    $nm = Join-Path $llvmBin.FullName 'bin\llvm-nm.exe'
    $soname = (& $readelf -d $outSo | Select-String 'SONAME' | Select-Object -First 1).Line
    Write-Host "SONAME: $soname"
    if ($soname -notmatch '\[libopus\.so\]') { throw "Unexpected SONAME ($soname): Android only loads unversioned lib*.so names." }
    $exports = & $nm -D --defined-only $outSo
    foreach ($symbol in @('opus_encoder_create', 'opus_encode_float', 'opus_decode_float', 'opus_get_version_string')) {
        if (-not ($exports | Select-String "\b$symbol\b")) { throw "libopus.so does not export $symbol." }
    }
}

# Builds the patched librtlsdr.so (step 3) against the libusb1.0.so of step 1 and returns its path.
function Build-Rtlsdr {
    # Work on a copy in its own (empty) git repo, for the same reasons as libhackrf below.
    $rtlsdrCopy = Join-Path $WorkDir 'rtlsdr'
    if (Test-Path $rtlsdrCopy) { Remove-Item -Recurse -Force $rtlsdrCopy }
    New-Item -ItemType Directory -Force $rtlsdrCopy | Out-Null
    foreach ($part in @('CMakeLists.txt', 'cmake', 'include', 'src', 'librtlsdr.pc.in', 'rtl-sdr.rules')) {
        Copy-Item -Recurse (Join-Path $RtlsdrSource $part) $rtlsdrCopy
    }
    Invoke-Native $git @('init', '--quiet', $rtlsdrCopy) | Out-Host
    Invoke-Native $git @('-C', $rtlsdrCopy, 'apply', '--whitespace=nowarn', (Join-Path $PSScriptRoot 'rtlsdr-open-by-fd.patch')) | Out-Host

    $rtlsdrBuild = Join-Path $WorkDir "librtlsdr-$Abi"
    if (Test-Path $rtlsdrBuild) { Remove-Item -Recurse -Force $rtlsdrBuild }
    # No pkg-config: a host one would find the wrong libusb. The manual LIBUSB_* variables are used instead.
    # CMake's Android platform leaves the SONAME unversioned (librtlsdr.so).
    Invoke-Native $cmake @(
        '-S', $rtlsdrCopy,
        '-B', $rtlsdrBuild,
        '-G', 'Ninja',
        "-DCMAKE_MAKE_PROGRAM=$ninjaExe",
        "-DCMAKE_TOOLCHAIN_FILE=$toolchain",
        "-DANDROID_ABI=$Abi",
        "-DANDROID_PLATFORM=android-$ApiLevel",
        '-DCMAKE_BUILD_TYPE=Release',
        '-DCMAKE_DISABLE_FIND_PACKAGE_PkgConfig=ON',
        # Its version comes from git describe, which has no tags in the copy (it only names the pkg-config file)
        '-DCMAKE_DISABLE_FIND_PACKAGE_Git=ON',
        '-DDISABLE_USB_DEVICE_DISCOVERY=ON',
        "-DLIBUSB_INCLUDE_DIRS=$((Join-Path $libusbDir 'libusb') -replace '\\','/')",
        "-DLIBUSB_LIBRARIES=$($libusbSo -replace '\\','/')") | Out-Host
    Invoke-Native $cmake @('--build', $rtlsdrBuild, '--target', 'rtlsdr') | Out-Host
    $so = Get-ChildItem $rtlsdrBuild -Recurse -Filter 'librtlsdr.so' | Select-Object -First 1
    if (-not $so) { throw "librtlsdr build did not produce librtlsdr.so under $rtlsdrBuild" }
    return $so.FullName
}

# Copies a libusb-based library to the output and checks Android can load it and it can open a device by descriptor.
function Publish-FdLibrary([string] $so, [string] $name, [string] $openByFd, [string] $abiOut) {
    $outSo = Join-Path $abiOut $name
    Copy-Item $so $outSo -Force
    $llvmBin = Get-ChildItem (Join-Path $ndk 'toolchains\llvm\prebuilt') -Directory | Select-Object -First 1
    $dynamic = & (Join-Path $llvmBin.FullName 'bin\llvm-readelf.exe') -d $outSo
    $soname = ($dynamic | Select-String 'SONAME' | Select-Object -First 1).Line
    $needed = $dynamic | Select-String 'NEEDED' | ForEach-Object { $_.Line }
    $exports = & (Join-Path $llvmBin.FullName 'bin\llvm-nm.exe') -D --defined-only $outSo
    Write-Host ''
    Write-Host "$name SONAME: $soname"
    $needed | ForEach-Object { Write-Host "$name NEEDED: $_" }
    if (-not ($exports | Select-String "\b$openByFd\b")) { throw "$name does not export ${openByFd}: the patch did not take effect." }
    if ($soname -notmatch "\[$([regex]::Escape($name))\]") { throw "Unexpected SONAME ($soname): Android only loads unversioned lib*.so names." }
    if (-not ($needed -match 'libusb1\.0\.so')) { throw "$name does not link against libusb1.0.so." }
}

# --- Inputs ---------------------------------------------------------------------------------------------------------
if ($RtlsdrSource -or $RtlsdrOnly) {
    if (-not $RtlsdrSource) { throw 'Pass -RtlsdrSource with -RtlsdrOnly.' }
    $RtlsdrSource = (Resolve-Path $RtlsdrSource).Path
    if (-not (Test-Path (Join-Path $RtlsdrSource 'src\librtlsdr.c'))) {
        throw "$RtlsdrSource does not look like a librtlsdr source tree (no src\librtlsdr.c)."
    }
}
if (-not $OpusOnly -and -not $RtlsdrOnly) {
    if (-not $HackrfSource) { throw 'Pass -HackrfSource (or -OpusOnly to build just libopus, -RtlsdrOnly for librtlsdr).' }
    $HackrfSource = (Resolve-Path $HackrfSource).Path
    $libhackrfSrc = Join-Path $HackrfSource 'host\libhackrf'
    if (-not (Test-Path (Join-Path $libhackrfSrc 'src\hackrf.c'))) {
        throw "$HackrfSource does not look like a HackRF source tree (no host\libhackrf\src\hackrf.c)."
    }
}
if ([version]$LibusbVersion -lt [version]'1.0.24') { throw 'libusb 1.0.24 or newer is required.' }

$ndk = Resolve-Ndk
$ndkBuild = Join-Path $ndk 'ndk-build.cmd'
$toolchain = Join-Path $ndk 'build\cmake\android.toolchain.cmake'
foreach ($required in @($ndkBuild, $toolchain)) {
    if (-not (Test-Path $required)) { throw "NDK at $ndk is missing $required" }
}
$ninjaExe = Resolve-Ninja
$cmake = (Get-Command cmake -ErrorAction SilentlyContinue)?.Source
if (-not $cmake) { throw 'cmake not found on PATH.' }
Write-Host "NDK:    $ndk"
Write-Host "Ninja:  $ninjaExe"
Write-Host "ABI:    $Abi, API $ApiLevel"
New-Item -ItemType Directory -Force $WorkDir | Out-Null

if ($OpusOnly) {
    $abiOut = Join-Path $OutDir $Abi
    New-Item -ItemType Directory -Force $abiOut | Out-Null
    Publish-Opus (Build-Opus) $abiOut
    Write-Host ''
    Write-Host "Built $Abi libopus $OpusVersion in $abiOut" -ForegroundColor Green
    return
}

$git = (Get-Command git -ErrorAction SilentlyContinue)?.Source
if (-not $git) { throw 'git not found on PATH (used to apply the patch).' }

# --- 1. libusb --------------------------------------------------------------------------------------------------------
$libusbDir = Join-Path $WorkDir "libusb-$LibusbVersion"
if (-not (Test-Path $libusbDir)) {
    $tarball = Join-Path $WorkDir "libusb-$LibusbVersion.tar.bz2"
    if (-not (Test-Path $tarball)) {
        $url = "https://github.com/libusb/libusb/releases/download/v$LibusbVersion/libusb-$LibusbVersion.tar.bz2"
        Write-Host "Downloading $url"
        Invoke-WebRequest -Uri $url -OutFile $tarball
    }
    # Hashes of tarballs this script has built from; any other version is accepted but only reported.
    $knownLibusbHashes = @{
        '1.0.29' = '5977FC950F8D1395CCEA9BD48C06B3F808FD3C2C961B44B0C2E6E29FC3A70A85'
    }
    $hash = (Get-FileHash $tarball -Algorithm SHA256).Hash
    Write-Host "SHA-256 $hash  $(Split-Path $tarball -Leaf)"
    if ($knownLibusbHashes.ContainsKey($LibusbVersion) -and $hash -ne $knownLibusbHashes[$LibusbVersion]) {
        Remove-Item $tarball
        throw "libusb $LibusbVersion tarball hash mismatch (expected $($knownLibusbHashes[$LibusbVersion])). Deleted it; re-run to download again."
    }
    Invoke-Native 'tar' @('-xjf', $tarball, '-C', $WorkDir)
}

$libusbJni = Join-Path $libusbDir 'android\jni'
# libusb.mk builds only the library; Android.mk would also build the examples and tests.
$libusbMk = if (Test-Path (Join-Path $libusbJni 'libusb.mk')) { 'libusb.mk' } else { 'Android.mk' }
$libusbLibs = Join-Path $WorkDir "libusb-libs"
Invoke-Native $ndkBuild @(
    "NDK_PROJECT_PATH=$(Join-Path $libusbDir 'android')",
    "APP_BUILD_SCRIPT=$(Join-Path $libusbJni $libusbMk)",
    "NDK_APPLICATION_MK=$(Join-Path $libusbJni 'Application.mk')",
    "NDK_LIBS_OUT=$libusbLibs",
    "NDK_OUT=$(Join-Path $WorkDir 'libusb-obj')",
    "APP_ABI=$Abi",
    "APP_PLATFORM=android-$ApiLevel",
    '-j', [Environment]::ProcessorCount)
$libusbSo = Join-Path $libusbLibs "$Abi\libusb1.0.so"
if (-not (Test-Path $libusbSo)) { throw "libusb build did not produce $libusbSo" }

if ($RtlsdrOnly) {
    $abiOut = Join-Path $OutDir $Abi
    New-Item -ItemType Directory -Force $abiOut | Out-Null
    Copy-Item $libusbSo (Join-Path $abiOut 'libusb1.0.so') -Force
    Publish-FdLibrary (Build-Rtlsdr) 'librtlsdr.so' 'rtlsdr_open_by_fd' $abiOut
    Write-Host ''
    Write-Host "Built $Abi librtlsdr and libusb $LibusbVersion in $abiOut" -ForegroundColor Green
    return
}

# --- 2. Patched libhackrf -----------------------------------------------------------------------------------------------
# Work on a copy so the source release stays pristine (it may also be what your Windows hackrf.dll is built from).
$hackrfCopy = Join-Path $WorkDir 'hackrf'
if (Test-Path $hackrfCopy) { Remove-Item -Recurse -Force $hackrfCopy }
New-Item -ItemType Directory -Force (Join-Path $hackrfCopy 'host') | Out-Null
foreach ($part in @('libhackrf', 'cmake')) {
    Copy-Item -Recurse (Join-Path $HackrfSource "host\$part") (Join-Path $hackrfCopy 'host')
}
# The copy lives inside the RadioSignal repo, so make it its own (empty) git repo: otherwise "git apply" would
# resolve the patch paths against RadioSignal's root, and libhackrf's set_release.cmake would name the build after
# RadioSignal's latest commit instead of the HackRF release.
Invoke-Native $git @('init', '--quiet', $hackrfCopy)
$patch = Join-Path $PSScriptRoot 'hackrf-open-by-fd.patch'
Invoke-Native $git @('-C', $hackrfCopy, 'apply', '--whitespace=nowarn', $patch)

# Report the release as e.g. "2026.01.3+android-fd" (hackrf_library_release), so a patched build is recognizable.
$releaseMatch = Select-String -Path (Join-Path $hackrfCopy 'host\cmake\set_release.cmake') -Pattern 'set\(RELEASE "([^"]+)"\)' |
    Select-Object -First 1
$release = if ($releaseMatch) { $releaseMatch.Matches[0].Groups[1].Value } else { 'unknown' }
$release = "$release+android-fd"

$hackrfBuild = Join-Path $WorkDir "libhackrf-$Abi"
if (Test-Path $hackrfBuild) { Remove-Item -Recurse -Force $hackrfBuild }
$libusbInclude = Join-Path $libusbDir 'libusb'
Invoke-Native $cmake @(
    '-S', (Join-Path $hackrfCopy 'host\libhackrf'),
    '-B', $hackrfBuild,
    '-G', 'Ninja',
    "-DCMAKE_MAKE_PROGRAM=$ninjaExe",
    "-DCMAKE_TOOLCHAIN_FILE=$toolchain",
    "-DANDROID_ABI=$Abi",
    "-DANDROID_PLATFORM=android-$ApiLevel",
    '-DCMAKE_BUILD_TYPE=Release',
    '-DENABLE_STATIC_LIB=OFF',
    '-DENABLE_SHARED_LIB=ON',
    '-DDISABLE_USB_DEVICE_DISCOVERY=ON',
    "-DRELEASE=$release",
    "-DLIBUSB_INCLUDE_DIR=$($libusbInclude -replace '\\','/')",
    "-DLIBUSB_LIBRARIES=$($libusbSo -replace '\\','/')")
Invoke-Native $cmake @('--build', $hackrfBuild, '--target', 'hackrf')

$hackrfSo = Get-ChildItem $hackrfBuild -Recurse -Filter 'libhackrf.so' | Select-Object -First 1
if (-not $hackrfSo) { throw "libhackrf build did not produce libhackrf.so under $hackrfBuild" }

# --- 3. Patched librtlsdr ----------------------------------------------------------------------------------------------
$rtlsdrSo = if ($RtlsdrSource) { Build-Rtlsdr } else { $null }

# --- 4. libopus --------------------------------------------------------------------------------------------------------
$opusSo = Build-Opus

# --- 5. Output and checks -----------------------------------------------------------------------------------------------
$abiOut = Join-Path $OutDir $Abi
New-Item -ItemType Directory -Force $abiOut | Out-Null
Copy-Item $hackrfSo.FullName (Join-Path $abiOut 'libhackrf.so') -Force
Copy-Item $libusbSo (Join-Path $abiOut 'libusb1.0.so') -Force

$llvmBin = Get-ChildItem (Join-Path $ndk 'toolchains\llvm\prebuilt') -Directory | Select-Object -First 1
$readelf = Join-Path $llvmBin.FullName 'bin\llvm-readelf.exe'
$nm = Join-Path $llvmBin.FullName 'bin\llvm-nm.exe'
$outSo = Join-Path $abiOut 'libhackrf.so'

$dynamic = & $readelf -d $outSo
$soname = ($dynamic | Select-String 'SONAME' | Select-Object -First 1).Line
$needed = $dynamic | Select-String 'NEEDED' | ForEach-Object { $_.Line }
$exports = & $nm -D --defined-only $outSo
$hasFd = [bool]($exports | Select-String '\bhackrf_open_by_fd\b')

Write-Host ''
Write-Host "SONAME: $soname"
$needed | ForEach-Object { Write-Host "NEEDED: $_" }
if (-not $hasFd) { throw 'libhackrf.so does not export hackrf_open_by_fd: the patch did not take effect.' }
if ($soname -notmatch '\[libhackrf\.so\]') { throw "Unexpected SONAME ($soname): Android only loads unversioned lib*.so names." }
if (-not ($needed -match 'libusb1\.0\.so')) { throw 'libhackrf.so does not link against libusb1.0.so.' }
if ($rtlsdrSo) { Publish-FdLibrary $rtlsdrSo 'librtlsdr.so' 'rtlsdr_open_by_fd' $abiOut }
Publish-Opus $opusSo $abiOut

Write-Host ''
$rtlNote = if ($rtlsdrSo) { ', librtlsdr' } else { '' }
Write-Host "Built $Abi libraries (libhackrf $release$rtlNote, libusb $LibusbVersion, libopus $OpusVersion) in $abiOut" -ForegroundColor Green
Get-ChildItem $abiOut | ForEach-Object { Write-Host ("  {0,-16} {1,10:N0} bytes" -f $_.Name, $_.Length) }
