<#
.SYNOPSIS
Prints the version to stamp a probe build with.

.DESCRIPTION
The probe's version is <Version> in RadioSignalProbe.Host.csproj. With -Release the build is that version exactly (the
release workflow uses it). Otherwise it is a local pre-release of it, stamped with the UTC build time and the commit,
"-dirty" with uncommitted changes: 1.0.0-dev.202612181530+abc1234. RadioSignal.Remote.ProbeVersion orders them.

.EXAMPLE
$version = & .\RadioSignalProbe.Host\image\probe-version.ps1
#>
param(
    [switch]$Release
)
$ErrorActionPreference = "Stop"

$repo = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$csproj = Join-Path $repo "RadioSignalProbe.Host/RadioSignalProbe.Host.csproj"
$version = ([xml](Get-Content -Raw $csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw "RadioSignalProbe.Host.csproj has no <Version>major.minor.patch</Version> (found '$version')." }
if ($Release) { return $version }

$commit = (git -C $repo rev-parse --short HEAD).Trim()
if (git -C $repo status --porcelain --untracked-files=no) { $commit += "-dirty" }
# One numeric identifier (yyyyMMddHHmm never starts with 0), so dev builds of one version order by time
"{0}-dev.{1:yyyyMMddHHmm}+{2}" -f $version, (Get-Date).ToUniversalTime(), $commit
