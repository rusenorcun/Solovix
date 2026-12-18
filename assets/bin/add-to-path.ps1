# Adds this folder (the one holding solovix.exe) to the current user's PATH.
# Only HKCU\Environment is changed (no admin needed); new terminals see it.
# Bu klasörü (solovix.exe'nin bulunduğu) kullanıcı PATH'ine ekler. Yalnızca HKCU\Environment değişir.
$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'solovix.exe') path add
exit $LASTEXITCODE
