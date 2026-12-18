# Solovix — terminal edition / terminal sürümü

Local LLM router & VRAM coordinator, without the desktop app.
Yerel LLM yönlendiricisi ve VRAM koordinatörü, masaüstü uygulaması olmadan.

## Install / Kurulum

```powershell
powershell -ExecutionPolicy Bypass -File .\install.ps1            # PATH + start at sign-in
powershell -ExecutionPolicy Bypass -File .\install.ps1 -NoPath    # no PATH change / PATH'e dokunma
powershell -ExecutionPolicy Bypass -File .\install.ps1 -NoAutostart
```

Files go to `%LOCALAPPDATA%\Programs\Solovix\bin` (no admin). Only the user PATH (HKCU) and the
`HKCU\...\Run` value `Solovix` are changed.
Dosyalar `%LOCALAPPDATA%\Programs\Solovix\bin` klasörüne kopyalanır (yönetici gerekmez). Yalnızca kullanıcı
PATH'i (HKCU) ve `HKCU\...\Run` altındaki `Solovix` değeri değişir.

## Use / Kullanım

```powershell
solovix                 # terminal UI / terminal arayüzü
solovix status          # gateway URL, engines, memory
solovix models list --json
solovix --help
```

Without PATH: run `<install>\bin\solovix.exe`, or add it later with `bin\add-to-path.cmd` / `solovix path add`.
PATH olmadan: `<kurulum>\bin\solovix.exe` ile çalıştırın ya da sonra `bin\add-to-path.cmd` / `solovix path add`.

## Uninstall / Kaldırma

```powershell
powershell -ExecutionPolicy Bypass -File "$env:LOCALAPPDATA\Programs\Solovix\bin\uninstall.ps1"   # -RemoveData: settings too
```
