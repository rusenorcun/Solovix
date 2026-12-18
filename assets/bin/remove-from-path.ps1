# Removes this folder (the one holding solovix.exe) from the current user's PATH.
# Bu klasörü kullanıcı PATH'inden çıkarır. Yalnızca HKCU\Environment değişir.
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'solovix.exe') path remove
exit $LASTEXITCODE
