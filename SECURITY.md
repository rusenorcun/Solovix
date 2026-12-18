# Güvenlik Politikası / Security Policy

**🇹🇷 [Türkçe](#türkçe) · 🇬🇧 [English](#english)**

---

## Türkçe

### Desteklenen Sürümler

| Sürüm | Destek Durumu |
|---|---|
| `1.0.x` | :white_check_mark: Destekleniyor |
| `< 1.0.0` (arşiv Python prototipi) | :x: Desteklenmiyor |

### Güvenlik Açığı Bildirme
Lütfen güvenlik açıklarını **herkese açık GitHub Issue olarak açmayın**.

Bunun yerine GitHub'ın **Private Vulnerability Reporting** (Özel Güvenlik Açığı Bildirimi) kanalını kullanın:
- https://github.com/rusenorcun/Solovix/security/advisories/new

Bildiriminizde mümkünse şunları paylaşın:
- Etkilenen sürüm ve bileşen (`Solovix.App`, `Solovix.Core`, `Solovix.Setup` vb.)
- Sorunu yeniden üretme adımları veya kavram kanıtı (PoC)
- Olası etki ve varsa önerilen düzeltme

İlk yanıt genellikle **72 saat** içinde verilir; doğrulanan açıklar için yama ve sürüm notu koordineli şekilde yayınlanır.

### Güvenlik Modeli ve Kullanım Notları
- **Yerel Bağlama (Localhost):** Solovix varsayılan olarak yalnızca `127.0.0.1:11111` adresini dinler ve telemetri veya dış ağ çağrısı yapmaz. Uç noktayı yerel ağa (`0.0.0.0`) açarsanız önünde kimlik doğrulama / güvenlik duvarı katmanı olmadan internete veya güvenilmeyen ağlara maruz bırakmayın.
- **İsteğe Bağlı Servis Başlatma:** Manuel motorlar için yapılandırılan komutlar ve Windows servis kontrolleri yerel kullanıcı (veya mevcut oturum) yetkileriyle çalışır; yalnızca güvendiğiniz komutları tanımlayın.
- **İndirme Doğrulaması:** Sürüm dosyalarını (`Solovix-Setup.exe`, taşınabilir ZIP) yalnızca resmi GitHub Releases sayfasından indirin ve `SHA256SUMS.txt` ile doğrulayın. Ayrıntılar için [Sürüm ve Kod İmzalama Notları](docs/release.md) dosyasına bakın.

---

## English

### Supported Versions

| Version | Supported |
|---|---|
| `1.0.x` | :white_check_mark: Supported |
| `< 1.0.0` (archived Python prototype) | :x: Not supported |

### Reporting a Vulnerability
Please **do not report security vulnerabilities through public GitHub issues**.

Instead, submit a report privately via **GitHub Private Vulnerability Reporting**:
- https://github.com/rusenorcun/Solovix/security/advisories/new

Please include as much of the following as possible:
- Affected version and component (`Solovix.App`, `Solovix.Core`, `Solovix.Setup`, etc.)
- Step-by-step reproduction instructions or proof of concept
- Potential impact and suggested remediation (if any)

You can expect an initial acknowledgment within **72 hours**, followed by coordinated remediation and disclosure once verified.

### Security Model & Deployment Notes
- **Local-First Binding:** Solovix binds to `127.0.0.1:11111` by default and includes zero telemetry. If you bind to a LAN interface, do not expose the gateway to untrusted networks without an authenticating reverse proxy and firewall rules.
- **On-Demand Engine Execution:** Configured startup commands and Windows service controls run under the local user's privileges; only configure trusted executables and commands.
- **Binary Verification:** Download binaries (`Solovix-Setup.exe`, portable ZIP) strictly from official GitHub Releases and verify checksums against `SHA256SUMS.txt`. See [Release & Code Signing Notes](docs/release.md).
