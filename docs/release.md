# Sürüm, SmartScreen ve Kod İmzalama Notları / Release, SmartScreen & Code Signing Notes

**🇹🇷 [Türkçe](#türkçe) · 🇬🇧 [English](#english)**

---

## Türkçe

### Windows SmartScreen Uyarısı
Resmi sürümlerdeki `Solovix-Setup.exe` ve `Solovix.App.exe` ikili dosyaları henüz bir Authenticode kod imzalama sertifikasıyla imzalanmadığı için Windows Defender SmartScreen ilk çalıştırmada **"Windows bilgisayarınızı korudu"** uyarısı gösterebilir. Bu durum, imzasız yeni GitHub sürüm dosyaları için beklenen bir davranıştır.

Kullanıcıların güvenli doğrulama adımları:
1. Dosyaları yalnızca resmi [GitHub Releases](https://github.com/rusenorcun/Solovix/releases) sayfasından indirin.
2. İndirdiğiniz dosyanın SHA-256 özetini sürümdeki `SHA256SUMS.txt` dosyası ile karşılaştırın:
   ```powershell
   Get-FileHash .\Solovix-Setup.exe -Algorithm SHA256
   ```
3. İsterseniz doğrudan kaynaktan derleyin: `build.bat /nopause`.
4. Doğrulamadan sonra SmartScreen penceresinde **Ek bilgi → Yine de çalıştır** seçeneği ile kuruluma devam edin.

### Kod İmzalama (Code Signing) Seçenekleri (Bakımcılar İçin)
SmartScreen uyarısını kaldırmak ve yayımcı kimliğini doğrulamak için aşağıdaki yöntemlerden biri sürüm hattına eklenebilir:
- **Azure Trusted Signing:** Microsoft'un bulut tabanlı kod imzalama servisi. GitHub Actions ile doğrudan entegre olur ve SmartScreen itibarını hızlıca oluşturur.
- **SignPath.io:** Uygun açık kaynak projeler için ücretsiz OSS planı sunan, GitHub Actions uyumlu bulut imzalama platformu.
- **Standart OV / EV Authenticode Sertifikası:** Güncel CA/B Forum kuralları gereği donanım token (USB HSM) veya bulut HSM üzerinde saklanan ticari kod imzalama sertifikası.

**İmzalama sırası notu:** `build.bat` önce `stage\app\` dosyalarını (`Solovix.App.exe`, `Solovix.Uninstall.exe`, `bin\*.exe`) `payload.zip` içine koyar, sonra sihirbazı (`stage\wizard\Solovix-Setup-Wizard.exe`), en son başlatıcıları (`Solovix-Setup.exe`, `Solovix-Setup-Offline.exe`) üretir. Tam imza kapsamı için bu sırayla, her adımda bir RFC 3161 zaman damgası sunucusu ile imzalanmalıdır.

### Sürüm Yayınlama Akışı
- `v*` biçiminde bir Git etiketi (ör. `v1.0.0`) gönderildiğinde [`.github/workflows/release.yml`](../.github/workflows/release.yml) otomatik olarak `build.bat /nopause` çalıştırır.
- Etiketteki sürüm (`v1.2.3` → `1.2.3`) `SOLOVIX_VERSION` ile tüm derlemelere ve Programlar ve Özellikler kaydındaki `DisplayVersion` değerine yazılır.
- Release'e eklenenler: `Solovix-Setup.exe` (web kurulumu), `Solovix-Setup-Offline.exe` (.NET 11 Desktop Runtime içinde, 100 MB sınırı iş akışında denetlenir), `Solovix-Portable-win-x64.zip`, `solovix-terminal-win-x64.zip` ve `SHA256SUMS.txt`. Doldurulmuş winget manifestleri iş akışı çıktısı (`winget-manifests`) olarak saklanır; hiçbir yere gönderilmez.
- Uygulama ve sihirbaz framework-dependent'tır; **.NET 11 Desktop Runtime**'ı web kurulumu indirir, çevrimdışı kurulum içinde taşır. `build.bat /nopause /selfcontained` çalışma zamanını uygulamanın içine gömer.

### Kurulum Paketlerinin Yapısı
- `Solovix-Setup.exe` / `Solovix-Setup-Offline.exe`: .NET gerektirmeyen NativeAOT başlatıcı (`src/Solovix.Bootstrapper`). `HKLM\SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App` altında (ve `Program Files\dotnet\shared`) 11.x arar. Eksikse web sürümü `https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe` adresinden indirir (yalnızca `*.microsoft.com` hedefi kabul edilir), Authenticode imzasını (Microsoft Corporation, Microsoft Code Signing PCA) doğrular, `/install /quiet /norestart` ile kurar. 3010 = yeniden başlatma gerekli; kurulum devam eder ve sonuç 3010 döner.
- İçindeki WPF sihirbazı (`Solovix-Setup-Wizard.exe`) geçici klasöre açılır, aynı argümanlarla çalışır, sonra silinir. Runtime yalnızca bir kez taşınır: çevrimdışı pakette resmi kurulum dosyası olarak (sisteme kurulur, uygulama da onu kullanır).
- Çıkış kodları: 0 tamam, 3010 yeniden başlatma, 1602 kullanıcı iptal etti, 1603 hata, 87 geçersiz argüman, 704 runtime eksik (sessiz ve `/installruntime` yok), 705 indirme başarısız, 706 imza geçersiz.
- Test kancaları: `SOLOVIX_SETUP_FAKE_RUNTIME=missing|present` algılamayı geçersiz kılar; `SOLOVIX_SETUP_DRYRUN=1` runtime kurulum dosyasını çalıştırmadan hemen önce durur (1602). `__COMPAT_LAYER=RunAsInvoker` ile yönetici izni istemeden sihirbazın açıldığı görülebilir (kurulum yapılamaz).

### winget
Manifest şablonları `packaging/winget/` altındadır (PackageIdentifier `rusenorcun.Solovix`, Moniker `solovix`, bağımlılık `Microsoft.DotNet.DesktopRuntime.11`, sessiz anahtarlar `/quiet` ve `/silent`).

Sürüm yayınlandıktan sonra winget-pkgs'e gönderme adımları (elle; bu depo hiçbir şeyi kendisi göndermez):
1. Manifestleri gerçek SHA256 ile doldurun:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\tools\winget\update-manifest.ps1 -Version 1.2.3 -Validate
   ```
   (`-InstallerPath .\output\Solovix-Setup.exe` yerel dosyayı kullanır; verilmezse Release'teki dosya indirilir. Özet `SHA256SUMS.txt` ile aynı olmalı.) Çıktı: `packaging\winget\out\manifests\r\rusenorcun\Solovix\1.2.3\`.
2. İsterseniz yerelde deneyin (gerçek kurulum yapar, yönetici ister):
   ```powershell
   winget settings --enable LocalManifestFiles   # yönetici olarak bir kez
   winget install --manifest .\packaging\winget\out\manifests\r\rusenorcun\Solovix\1.2.3 --silent
   ```
3. GitHub'da `microsoft/winget-pkgs` deposunu fork'layın, klasörü fork'ta `manifests/r/rusenorcun/Solovix/1.2.3/` yoluna kopyalayın, bir dal açıp commit'leyin ve `microsoft/winget-pkgs`'e PR açın. PR şablonundaki onay kutularını doldurun; otomatik doğrulama (validation pipeline) yorumlarını takip edin.
4. Sonraki sürümlerde `wingetcreate` de kullanılabilir: `powershell -ExecutionPolicy Bypass -File .\tools\winget\update-manifest.ps1 -Version 1.2.4 -UseWingetCreate` (gönderim yapmaz; göndermek için `wingetcreate submit` elle çalıştırılır).

Kabulden sonra `winget install solovix` çalışır; `winget upgrade` yeni sürümü Programlar ve Özellikler'deki `DisplayVersion` ile tanır.

### npm

Sürüm iş akışı `solovix-<sürüm>.tgz` paketini `npm-package` artifact'ı olarak saklar; hiçbir şey yayınlamaz. Paket, terminal zip'indeki `solovix.exe` ve `solovix-daemon.exe`'yi içerir, kurulumda betik çalıştırmaz ve yalnızca `win32`/`x64`'te kurulur.
. Paketi üretin (`-ZipPath` verilmezse Release'teki terminal zip'i indirilir):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\tools\npm\build-npm.ps1 -Version 1.2.3
   ```. Yayınlayın (npmjs.com hesabı ve iki adımlı doğrulama gerekir):
   ```powershell
   npm login
   npm publish .\output\npm\solovix-1.2.3.tgz
   ```

---

## English

### Windows SmartScreen Warning
Because `Solovix-Setup.exe` and `Solovix.App.exe` in initial releases are not yet signed with an Authenticode code-signing certificate, Windows Defender SmartScreen may display **"Windows protected your PC"** on first launch. This is expected for newly published unsigned Windows binaries.

Recommended user verification steps:
1. Download release binaries only from the official [GitHub Releases](https://github.com/rusenorcun/Solovix/releases) page.
2. Verify the SHA-256 hash against the `SHA256SUMS.txt` file attached to the release:
   ```powershell
   Get-FileHash .\Solovix-Setup.exe -Algorithm SHA256
   ```
3. Alternatively, build directly from source using `build.bat /nopause`.
4. After verifying the checksum, click **More info → Run anyway** on the SmartScreen prompt.

### Code Signing Options (For Maintainers)
To eliminate SmartScreen warnings and establish publisher identity, one of the following can be integrated into the release workflow:
- **Azure Trusted Signing:** Microsoft's cloud signing service with native GitHub Actions support and fast SmartScreen reputation building.
- **SignPath.io:** Cloud code-signing platform offering a free plan for eligible open-source projects with GitHub Actions integration.
- **Commercial OV / EV Authenticode Certificate:** Requires a hardware token or cloud HSM per current CA/B Forum baseline requirements.

**Signing order note:** `build.bat` packs the `stage\app\` files (`Solovix.App.exe`, `Solovix.Uninstall.exe`, `bin\*.exe`) into `payload.zip`, then builds the wizard (`stage\wizard\Solovix-Setup-Wizard.exe`), then the launchers (`Solovix-Setup.exe`, `Solovix-Setup-Offline.exe`). For complete coverage sign them in that order, each with an RFC 3161 timestamp server.

### Release Workflow Summary
- Pushing a `v*` tag (e.g., `v1.0.0`) triggers [`.github/workflows/release.yml`](../.github/workflows/release.yml), which runs `build.bat /nopause`.
- The tag's version (`v1.2.3` → `1.2.3`) goes through `SOLOVIX_VERSION` into every build and into the Programs and Features `DisplayVersion`.
- Attached to the release: `Solovix-Setup.exe` (web installer), `Solovix-Setup-Offline.exe` (carries the .NET 11 Desktop Runtime; the workflow enforces the 100 MB limit), `Solovix-Portable-win-x64.zip`, `solovix-terminal-win-x64.zip` and `SHA256SUMS.txt`. Filled-in winget manifests are kept as the `winget-manifests` workflow artifact; nothing is submitted.
- The app and the wizard are framework-dependent; the web installer downloads the **.NET 11 Desktop Runtime**, the offline one carries it. `build.bat /nopause /selfcontained` bundles the runtime into the app instead.

### Installer Layout
- `Solovix-Setup.exe` / `Solovix-Setup-Offline.exe`: a NativeAOT launcher that needs no .NET (`src/Solovix.Bootstrapper`). It looks for 11.x under `HKLM\SOFTWARE\WOW6432Node\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App` (and `Program Files\dotnet\shared`). If missing, the web launcher downloads `https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe` (only a `*.microsoft.com` final host is accepted), verifies its Authenticode signature (Microsoft Corporation, Microsoft Code Signing PCA) and runs it with `/install /quiet /norestart`. 3010 = reboot required; setup continues and returns 3010.
- The WPF wizard inside (`Solovix-Setup-Wizard.exe`) is unpacked to a temp folder, run with the same arguments and deleted afterwards. The runtime is carried once: in the offline package as Microsoft's installer (installed system-wide, then used by the app too).
- Exit codes: 0 OK, 3010 reboot required, 1602 cancelled by the user, 1603 failure, 87 invalid argument, 704 runtime missing (silent without `/installruntime`), 705 download failed, 706 invalid signature.
- Test hooks: `SOLOVIX_SETUP_FAKE_RUNTIME=missing|present` overrides detection; `SOLOVIX_SETUP_DRYRUN=1` stops right before running the runtime installer (1602). With `__COMPAT_LAYER=RunAsInvoker` the wizard can be opened without elevation (installing then fails).

### winget
Manifest templates live in `packaging/winget/` (PackageIdentifier `rusenorcun.Solovix`, Moniker `solovix`, dependency `Microsoft.DotNet.DesktopRuntime.11`, silent switches `/quiet` and `/silent`).

Submitting to winget-pkgs after a release (by hand; this repository never submits anything itself):
1. Fill in the manifests with the real SHA256:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\tools\winget\update-manifest.ps1 -Version 1.2.3 -Validate
   ```
   (`-InstallerPath .\output\Solovix-Setup.exe` hashes a local file; otherwise the release file is downloaded. The hash must match `SHA256SUMS.txt`.) Output: `packaging\winget\out\manifests\r\rusenorcun\Solovix\1.2.3\`.
2. Optionally try it locally (this really installs and needs admin):
   ```powershell
   winget settings --enable LocalManifestFiles   # once, as admin
   winget install --manifest .\packaging\winget\out\manifests\r\rusenorcun\Solovix\1.2.3 --silent
   ```
3. Fork `microsoft/winget-pkgs` on GitHub, copy the folder to `manifests/r/rusenorcun/Solovix/1.2.3/` in the fork, commit on a branch and open a PR against `microsoft/winget-pkgs`. Fill in the PR template checklist and follow the validation pipeline's comments.
4. For later releases `wingetcreate` works too: `powershell -ExecutionPolicy Bypass -File .\tools\winget\update-manifest.ps1 -Version 1.2.4 -UseWingetCreate` (does not submit; run `wingetcreate submit` yourself to send it).

Once accepted, `winget install solovix` works and `winget upgrade` detects new versions by the Programs and Features `DisplayVersion`.

### npm

The release workflow keeps `solovix-<version>.tgz` as the `npm-package` artifact; it publishes nothing. The package holds `solovix.exe` and `solovix-daemon.exe` from the terminal zip, runs no install scripts and installs on `win32`/`x64` only.
. Build it (without `-ZipPath` the release's terminal zip is downloaded):
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\tools\npm\build-npm.ps1 -Version 1.2.3
   ```. Publish it (needs an npmjs.com account with two-factor authentication):
   ```powershell
   npm login
   npm publish .\output\npm\solovix-1.2.3.tgz
   ```
