<#
.SYNOPSIS
  Removes the Solovix terminal edition: stops the daemon, removes the PATH entry and the sign-in start, deletes the files.
  Solovix terminal sürümünü kaldırır: servisi durdurur, PATH ve oturum açılış kaydını siler, dosyaları siler.
.PARAMETER RemoveData
  Also delete settings and logs (%APPDATA%\Solovix, %LOCALAPPDATA%\Solovix). / Ayarları ve logları da sil.
#>
param([switch]$RemoveData)
$ErrorActionPreference = 'Continue'
$bin = $PSScriptRoot
$cli = Join-Path $bin 'solovix.exe'

if (Test-Path $cli) {
    & $cli release --all --yes --quiet
    & $cli stop --quiet
    & $cli autostart off --quiet
    & $cli path remove --quiet
}
if ($RemoveData) {
    Remove-Item -Recurse -Force (Join-Path $env:APPDATA 'Solovix') -ErrorAction SilentlyContinue
    Remove-Item -Recurse -Force (Join-Path $env:LOCALAPPDATA 'Solovix') -ErrorAction SilentlyContinue
}

# This script runs from the folder it deletes: finish from a separate process.
$root = Split-Path $bin -Parent
$target = if ((Split-Path $bin -Leaf) -eq 'bin' -and (Split-Path $root -Leaf) -eq 'Solovix') { $root } else { $bin }
Start-Process -WindowStyle Hidden cmd.exe -ArgumentList '/c', "ping 127.0.0.1 -n 3 > nul & rd /s /q `"$target`""
Write-Host "Solovix removed. / Solovix kaldırıldı."
