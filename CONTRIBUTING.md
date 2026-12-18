# Solovix'e Katkıda Bulunma / Contributing to Solovix

**🇹🇷 [Türkçe](#türkçe) · 🇬🇧 [English](#english)**

---

## Türkçe

Solovix'e katkıda bulunmayı düşündüğünüz için teşekkürler! Hata bildirimleri, dokümantasyon iyileştirmeleri ve kod katkıları memnuniyetle karşılanır.

### Gereksinimler
- Windows 10 veya Windows 11 (x64)
- **.NET 11 SDK** (`net11.0-windows` hedef çerçevesi)
- Visual Studio **"C++ ile masaüstü geliştirme"** araçları (`build.bat`, daemon'u ve CLI'yi NativeAOT olarak yayınlar)
- İsteğe bağlı: Yerel test ve doğrulama için Ollama, Strata, LM Studio, llama.cpp veya vLLM

### Depo Yapısı
- `src/Solovix.Core` — Motor keşfi, kuyruk zamanlayıcıları, RAM park/güvenli park mantığı, oyun modu, HTTP ağ geçidi ve JSONL loglama
- `src/Solovix.App` — .NET 11 WPF Fluent/Mica masaüstü arayüzü ve sistem tepsisi servisi
- `src/Solovix.Setup` — Windows kurulum sihirbazı (`Solovix-Setup.exe`)
- `src/Solovix.Uninstall` — Bağımsız kaldırma aracı (`Solovix.Uninstall.exe`)
- `tests/Solovix.Core.Tests` — Birim ve uçtan uca test paketi
- `docs/` — İstemci bağlantı rehberleri ve sürüm notları

### Yerel Derleme ve Test
```bat
dotnet restore Solovix.sln
dotnet test Solovix.sln -c Release
```

Tam paketleme (testler + kurulum sihirbazı + taşınabilir sürüm) için:
```bat
build.bat /nopause
```

### Pull Request Kuralları
1. **Küçük ve odaklı PR'lar açın:** Her PR tek bir hata düzeltmesine veya özelliğe odaklansın.
2. **Test ekleyin:** `Solovix.Core` davranışını değiştiren her katkı için `tests/Solovix.Core.Tests` altında ilgili testleri ekleyin veya güncelleyin.
3. **TR/EN yerelleştirmeyi senkron tutun:** Arayüz metinlerini veya belgeleri değiştiriyorsanız hem Türkçe hem İngilizce karşılıklarını güncelleyin.
4. **Kişisel veri ve gizli bilgi bırakmayın:** Kodda veya örneklerde yerel makine yolları, kullanıcı adları, API anahtarları veya özel log içerikleri bulunmadığından emin olun.
5. **Büyük değişiklikler için önce Issue açın:** Mimari bir değişiklik veya yeni kuyruk/motor stratejisi planlıyorsanız geliştirme öncesi tartışma için bir Feature Request açın.

### Lisans
Bu depoya gönderilen tüm katkılar, kök dizindeki [LICENSE](LICENSE) dosyasında belirtilen **Solovix License (Attribution)** koşulları kapsamında kabul edilir.

---

## English

Thank you for your interest in contributing to Solovix! Bug reports, documentation improvements, and pull requests are welcome.

### Prerequisites
- Windows 10 or Windows 11 (x64)
- **.NET 11 SDK** (`net11.0-windows` target framework)
- Visual Studio **"Desktop development with C++"** tools (`build.bat` publishes the daemon and the CLI as NativeAOT)
- Optional: One or more local LLM engines (Ollama, Strata, LM Studio, llama.cpp, vLLM) for manual integration testing

### Repository Layout
- `src/Solovix.Core` — Engine discovery, queue schedulers, RAM/Safe Parking memory guard, Gaming Mode, OpenAI-compatible gateway, and JSONL logging
- `src/Solovix.App` — .NET 11 WPF Fluent/Mica desktop UI and system tray host
- `src/Solovix.Setup` — Windows installer (`Solovix-Setup.exe`)
- `src/Solovix.Uninstall` — Standalone uninstaller (`Solovix.Uninstall.exe`)
- `tests/Solovix.Core.Tests` — Unit and end-to-end test suite
- `docs/` — Client setup guides and release documentation

### Local Build & Testing
```bat
dotnet restore Solovix.sln
dotnet test Solovix.sln -c Release
```

To run the full packaging pipeline (tests + installer + portable build):
```bat
build.bat /nopause
```

### Pull Request Guidelines
1. **Keep PRs small and focused:** Target one bug fix or feature per pull request.
2. **Include tests:** Changes to `Solovix.Core` should include or update tests in `tests/Solovix.Core.Tests`.
3. **Keep TR/EN strings in sync:** If you add or modify UI strings or user-facing docs, update both Turkish and English versions.
4. **No personal paths or secrets:** Never commit local machine paths, usernames, API keys, or unredacted log dumps.
5. **Discuss major changes first:** Open a Feature Request issue before implementing large architectural changes.

### License
By contributing to this repository, you agree that your contributions will be licensed under the **Solovix License (Attribution)** in [LICENSE](LICENSE).
