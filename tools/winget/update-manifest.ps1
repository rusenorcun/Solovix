<#
.SYNOPSIS
  Fills the winget manifest templates in packaging\winget for a published release.

.DESCRIPTION
  Writes the four manifests (version, installer, en-US, tr-TR) with the release version, the GitHub Releases
  URL of Solovix-Setup.exe and its SHA256 into the winget-pkgs folder layout:
    packaging\winget\out\manifests\r\rusenorcun\Solovix\<version>\
  Copy that folder into your fork of microsoft/winget-pkgs and open a PR (see docs\release.md).
  Nothing is uploaded or submitted by this script.

  The SHA256 comes from -InstallerPath if given (e.g. output\Solovix-Setup.exe of the release build), else the
  published file is downloaded from GitHub Releases. Both should match the release's SHA256SUMS.txt.

.PARAMETER Version
  Release version without "v", e.g. 1.2.0 (the tag is v1.2.0).

.PARAMETER InstallerPath
  Local Solovix-Setup.exe to hash instead of downloading it.

.PARAMETER Validate
  Run `winget validate` on the result.

.PARAMETER UseWingetCreate
  Instead of the templates, let wingetcreate update the manifests already in winget-pkgs (works from the
  second release on; needs wingetcreate on PATH). It is run without --submit: nothing is sent.

.EXAMPLE
  .\tools\winget\update-manifest.ps1 -Version 1.2.0 -InstallerPath .\output\Solovix-Setup.exe -Validate
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidatePattern('^\d+\.\d+\.\d+$')] [string] $Version,
    [string] $InstallerPath,
    [string] $Repository = 'rusenorcun/Solovix',
    [switch] $Validate,
    [switch] $UseWingetCreate
)
$ErrorActionPreference = 'Stop'

$root = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$templates = Join-Path $root 'packaging\winget'
$url = "https://github.com/$Repository/releases/download/v$Version/Solovix-Setup.exe"
$notes = "https://github.com/$Repository/releases/tag/v$Version"

if ($UseWingetCreate) {
    if (-not (Get-Command wingetcreate -ErrorAction SilentlyContinue)) {
        throw 'wingetcreate is not on PATH (winget install Microsoft.WingetCreate).'
    }
    $out = Join-Path $root 'packaging\winget\out'
    & wingetcreate update rusenorcun.Solovix --version $Version --urls $url --out $out
    if ($LASTEXITCODE -ne 0) { throw "wingetcreate failed ($LASTEXITCODE)." }
    Write-Host "Manifests written under $out (not submitted)."
    return
}

if ($InstallerPath) {
    $file = (Resolve-Path $InstallerPath).Path
} else {
    $file = Join-Path ([IO.Path]::GetTempPath()) "Solovix-Setup-$Version.exe"
    Write-Host "Downloading $url ..."
    Invoke-WebRequest -Uri $url -OutFile $file -UseBasicParsing
}
$sha = (Get-FileHash -Path $file -Algorithm SHA256).Hash.ToUpperInvariant()
Write-Host "SHA256 $sha"

$dest = Join-Path $root "packaging\winget\out\manifests\r\rusenorcun\Solovix\$Version"
New-Item -ItemType Directory -Force -Path $dest | Out-Null

Get-ChildItem $templates -Filter 'rusenorcun.Solovix*.yaml' | ForEach-Object {
    $lines = Get-Content $_.FullName -Encoding utf8 | Where-Object { $_ -notmatch '^# Template:' }
    $text = ($lines -join "`n")
    $text = $text -replace '(?m)^PackageVersion: .*$', "PackageVersion: $Version"
    $text = $text -replace '(?m)^(\s+DisplayVersion): .*$', "`$1: $Version"
    $text = $text -replace '(?m)^(\s+InstallerUrl): .*$', "`$1: $url"
    $text = $text -replace '(?m)^(\s+InstallerSha256): .*$', "`$1: $sha"
    $text = $text -replace '(?m)^ReleaseNotesUrl: .*$', "ReleaseNotesUrl: $notes"
    # winget-pkgs expects UTF-8 without BOM.
    [IO.File]::WriteAllText((Join-Path $dest $_.Name), $text.TrimStart("`n") + "`n", [Text.UTF8Encoding]::new($false))
}
Write-Host "Manifests: $dest"

if ($Validate) {
    & winget validate --manifest $dest
    if ($LASTEXITCODE -ne 0) { throw "winget validate failed ($LASTEXITCODE)." }
}
