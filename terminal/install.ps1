<#
.SYNOPSIS
  Installs the Solovix terminal edition for the current user (no admin needed).
  Solovix terminal sürümünü geçerli kullanıcı için kurar (yönetici gerekmez).
.PARAMETER Destination
  Install folder. Default: %LOCALAPPDATA%\Programs\Solovix. solovix.exe goes to <Destination>\bin.
.PARAMETER NoPath
  Do not add solovix to the user PATH. / solovix'i PATH'e ekleme.
.PARAMETER NoAutostart
  Do not start the Solovix daemon at sign-in. / Oturum açınca servisi başlatma.
#>
param(
    [string]$Destination = (Join-Path $env:LOCALAPPDATA 'Programs\Solovix'),
    [switch]$NoPath,
    [switch]$NoAutostart
)
$ErrorActionPreference = 'Stop'
$bin = Join-Path $Destination 'bin'
$existing = Join-Path $bin 'solovix.exe'

# A running daemon from an earlier install keeps its files open: stop it first.
if (Test-Path $existing) { & $existing stop --quiet 2>$null | Out-Null }

New-Item -ItemType Directory -Force -Path $bin | Out-Null
$files = 'solovix.exe', 'solovix-daemon.exe', 'add-to-path.ps1', 'add-to-path.cmd', 'remove-from-path.ps1', 'remove-from-path.cmd', 'uninstall.ps1', 'README.md'
foreach ($f in $files) {
    $src = Join-Path $PSScriptRoot $f
    if (Test-Path $src) { Copy-Item -Force $src (Join-Path $bin $f) }
}
$cli = Join-Path $bin 'solovix.exe'

if ($NoPath) {
    Write-Host "PATH unchanged. Run '$cli' directly, or later: $bin\add-to-path.cmd"
    Write-Host "PATH değişmedi. '$cli' ile çalıştırın ya da sonra: $bin\add-to-path.cmd"
} else {
    & $cli path add
}
if ($NoAutostart) { & $cli autostart off --quiet } else { & $cli autostart on --daemon }

& $cli start
Write-Host ''
Write-Host "Solovix installed to $bin. Try: solovix status   (new terminals only)"
Write-Host "Solovix $bin klasörüne kuruldu. Deneyin: solovix status   (yalnızca yeni terminallerde)"
