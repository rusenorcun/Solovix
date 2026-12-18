# Solovix

[![CI](https://github.com/rusenorcun/Solovix/actions/workflows/ci.yml/badge.svg)](https://github.com/rusenorcun/Solovix/actions/workflows/ci.yml)
[![Release](https://img.shields.io/github/v/release/rusenorcun/Solovix)](https://github.com/rusenorcun/Solovix/releases/latest)
[![npm](https://img.shields.io/npm/v/solovix)](https://www.npmjs.com/package/solovix)
[![License](https://img.shields.io/badge/License-Solovix%20Attribution-blue.svg)](LICENSE)

**🇬🇧 [English](#english) · 🇹🇷 [Türkçe](#türkçe)**

**One endpoint for every local LLM engine on your Windows PC, and one model on the GPU at a time.**

Solovix puts Ollama, LM Studio, Strata, llama.cpp, vLLM and any OpenAI-compatible server behind `http://127.0.0.1:11111/v1` and makes sure they don't fight over VRAM. Before a request reaches an engine, whatever another engine is holding on the GPU is unloaded or parked in RAM. Desktop app, terminal UI and a `solovix` command for scripts and AI agents.

<p align="center"><img src="assets/demo.gif" alt="Two requests at once: Solovix queues them, loads gemma4 on Ollama, then unloads it and loads qwen4 on Strata" width="900"></p>

<p align="center"><img src="assets/solovix-architecture.svg" alt="Solovix architecture" width="900"></p>

---

## English

### Why

Run Ollama and LM Studio on one GPU and they get in each other's way: Ollama keeps its model loaded, LM Studio loads another, and the next request runs out of memory or crawls in shared memory. Each engine only manages its own models, so the usual fix is unloading by hand in one app before using the other.

Solovix sits in front of all of them. Your tools see one OpenAI/Ollama-compatible server listing every model from every engine; Solovix queues the requests, frees the GPU for the engine that needs it and loads the model.

### Quick start

Download `Solovix-Setup.exe` from [Releases](https://github.com/rusenorcun/Solovix/releases/latest) (or `npm install -g solovix` for the terminal edition), then:

```powershell
solovix status           # engines found, memory, gateway
solovix connect claude   # or vscode, continue, codex, opencode, aider
```

Any other OpenAI-compatible client: base URL `http://127.0.0.1:11111/v1`, any API key.

### How it compares

| | Solovix | [llama-swap](https://github.com/mostlygeek/llama-swap) | Engine settings (Ollama `keep_alive`, LM Studio auto-evict) |
|---|---|---|---|
| Works with engines you already run (Ollama, LM Studio, Strata) | Yes | No, it starts the servers in its config | Each engine, its own models only |
| Frees VRAM held by another engine | Yes | For the processes it started | No |
| One endpoint for OpenAI, Anthropic and Ollama clients | Yes | OpenAI and Anthropic | Per engine |
| Desktop app and tray | Yes | Web UI | Each app's own |
| Platforms | Windows | Linux, macOS, Windows | — |

llama-swap is the better fit for a Linux server where you define every model's command yourself. Solovix is for a Windows PC where you already use several engines and want them to share one GPU.

### Features
- **Pluggable Queue Scheduling:**
  - **Strict FIFO:** First-in, first-out request ordering.
  - **Loaded-Model Priority (Jump Ahead):** If a request arrives for the model currently resident in VRAM while another model is waiting, it jumps ahead to avoid redundant VRAM swaps—protected by a configurable **starvation limit (`MaxSkipCount`)**.
  - **Engine Affinity** & **Smallest Model First** modes.
- **Auto-Discovery + Manual Engines:** Automatically fingerprints local listening ports for Ollama, Strata, LM Studio, llama.cpp, vLLM, and OpenAI-compatible servers. Manually add engines with custom ports, models, and size estimates. Strata launch presets (`%LOCALAPPDATA%\Strata\launch\*.json`) are synced automatically—listed while offline, started on demand, and re-pointed when Strata moves them to another port. Mirror ports of the legacy `vram-proxy.py` are skipped.
- **RAM Parking & Safe Parking Memory Guard:**
  - Choose between **Full Unload** and **Park to RAM** (uses `num_gpu: 0` + `keep_alive` on Ollama; falls back to full unload on engines without native RAM parking such as Strata).
  - **Safe Parking Guard:** Prevents loading if `loaded_models_size + incoming_model_size > available_RAM + available_VRAM - safety_margin`, returning `HTTP 503` instead of crashing with OOM.
- A parked model goes back to the GPU with **Load to VRAM** on the Overview page or `solovix load`; **Unload from RAM** or `solovix unload` frees the RAM. `solovix ps` shows whether a model is in VRAM or RAM.
- **Gaming Mode & System Tray Service:**
  - Rejects all incoming inference requests immediately (`HTTP 503`) without waking any engine.
  - Pressing Close (`X`) minimizes Solovix to the **Windows system tray**, where Gaming Mode can be toggled anytime.
- **On-Demand Service Startup & Restore:** Configure a **Command** or **Windows Service** per engine. If offline when a request arrives, Solovix starts it, serves the request, and shuts down only services it started itself afterwards.
- **Connections:** VS Code (Copilot), Continue, Claude Code, Codex CLI, opencode and Aider are pointed at the gateway in one click, with a preview, a backup and undo. Short steps for other tools.
- **Direct Engine Port Takeover:** With the switch on the **Engines** page or `solovix takeover`, Ollama, Strata, LM Studio (`lms`) and Solovix-started manual engines move to a hidden port (`+10000`) while Solovix runs and listens on their well-known ports; stopping the daemon or uninstalling restores previous ports, while hand-made setups are left untouched.
- **Dual Local Audit Logs (`%APPDATA%\Solovix\logs\`):**
  - `requests-YYYY-MM-DD.jsonl`: Timestamp, client IP/app, model, engine, request summary, queue policy, prioritization status, latency, and HTTP outcome.
  - `lifecycle-YYYY-MM-DD.jsonl`: Time-ordered model load/park/unload, Safe Parking blocks, Gaming Mode toggles, and service start/stop events.
- **Native Windows 11 Experience:** Built with .NET 11 WPF Fluent theming + DWM Mica backdrop, instant TR/EN language switching, `Program Files\Solovix` installer (`Solovix-Setup.exe`), and standalone uninstaller (`Solovix.Uninstall.exe`).

### Installation
Files on the [Releases](../../releases) page:

| File | What for |
|---|---|
| `Solovix-Setup.exe` (~21 MB) | **Recommended.** Web installer: if the .NET 11 Desktop Runtime is missing it asks, downloads it from Microsoft's official site, verifies its signature and installs it; then opens the setup wizard. |
| `Solovix-Setup-Offline.exe` (~81 MB) | For machines without internet: carries the .NET 11 Desktop Runtime. |
| `Solovix-Portable-win-x64.zip` | No install (needs the .NET 11 Desktop Runtime). |
| `solovix-terminal-win-x64.zip` | Terminal only, no admin rights ([`terminal/README.md`](terminal/README.md)). |
| `SHA256SUMS.txt` | SHA-256 checksums of the files. |

1. Run `Solovix-Setup.exe` (default location: `C:\Program Files\Solovix`). The wizard asks for the install type: **GUI + Terminal**, **GUI only** or **Terminal only**. **Start with Windows** and **Add to PATH** are on by default; both can be changed later in Settings or with `solovix autostart` / `solovix path`. Start with Windows also runs the daemon before anyone signs in (Wake-on-LAN, a machine nobody signs in to): setup adds a scheduled task (`Solovix`) that runs as your account without a stored password. The GUI opens in the tray at sign-in and connects to that daemon.
2. To uninstall, use Windows **Settings → Apps** or run `Solovix.Uninstall.exe` in the install folder (`/quiet` for no UI).

**winget** (available once the first release has been accepted into the winget repository):

```powershell
winget install solovix
```

**npm** (terminal only: the `solovix` command, terminal UI and background service; no .NET needed):

```powershell
npm install -g solovix
```

**Silent install** (scripts, deployment tools): `/quiet` shows no window, `/silent` shows progress only. Options: `/type=full|gui|terminal`, `/dir="C:\Path"`, `/noautostart`, `/nopath`, `/nodesktop`, `/nostartmenu`, `/launch`. When silent and the .NET runtime is missing, setup stops with exit code 704; add `/installruntime` to let it download and install it. Log: `%TEMP%\Solovix-Setup.log`.

```powershell
.\Solovix-Setup.exe /quiet /type=terminal /nodesktop
```

### Connecting Clients
Point any OpenAI-compatible client (VS Code, Cursor, Android Studio, Claude Code, Cline, Continue, OpenWebUI, etc.) to the unified local endpoint:

- **Base URL:** `http://127.0.0.1:11111/v1`
- **Connections:** VS Code (Copilot), Continue, Claude Code, Codex CLI, opencode and Aider are set up in one step from the app's **Connections** page or with `solovix connect <tool>`. Every model is written with its engine tag (`gemma4:12b (ollama)`); VS Code and opencode get one provider per engine (`Ollama (Solovix)`, `Strata (Solovix)`). The change is shown first and the file is backed up; **Disconnect** puts the previous values back. Cline, Roo Code, JetBrains, Android Studio, Open WebUI, Zed and Cursor get short steps on the same page. `solovix disconnect <tool>` undoes what Solovix changed; `solovix connect reset <tool>` removes all Solovix settings from the tool.
- **Detailed per-client setup instructions:** [Client Setup Guide (`docs/clients.md`)](docs/clients.md)

### Terminal & CLI
Everything the app does can also be done from cmd or PowerShell. The desktop app, the terminal UI and the `solovix` command are all clients of one background service (`solovix-daemon.exe`).

```powershell
solovix                  # in-terminal UI
solovix status           # gateway, engines, memory
solovix list             # providers found (ls)
solovix list -p ollama   # only Ollama's models (-p oll works too)
solovix ps               # models in VRAM (loaded)
solovix load qwen4       # a short name is enough; if several match, the candidates are listed
solovix unload --all --yes
solovix config set queue.policy fifo
solovix connect claude   # point Claude Code at Solovix (undo with disconnect)
solovix takeover ollama  # route Ollama's port through Solovix while running (undo with release)
solovix --help
```

- Settings live as plain JSON in `%APPDATA%\Solovix`: `config.json`, `engines\*.json`, `pins.json`. Hand edits are hot-reloaded; an invalid file keeps the last good settings.
- The `list`, `ps`, `load`, `unload` and `park` shortcuts do the same as `solovix models …`. A model can be given by its full id or part of it (order: exact → case-insensitive → prefix → contains); if several models match, nothing is done and the candidates are listed (exit code 2).
- Every command supports `--json`. Guide for AI agents: [`skills/solovix/SKILL.md`](skills/solovix/SKILL.md).
- Terminal-only install (no admin): unzip `solovix-terminal-win-x64.zip` from Releases and run `install.ps1`. See [`terminal/README.md`](terminal/README.md).
- The installer asks for the install type (GUI + Terminal / GUI only / Terminal only); "Start with Windows" (also before sign-in) and "Add to PATH" are on by default and can be changed later in Settings or with `solovix autostart` / `solovix path`.

### Screenshots
> Placeholders below will be replaced once screenshots are added under `docs/screenshots/`.

| View | Description | Status |
|---|---|---|
| **Dashboard** | Live VRAM/RAM telemetry, resident model, and active request queue | _Coming soon_ |
| **Engines & Manual Config** | Auto-discovered engines, Strata presets, and on-demand service startup settings | _Coming soon_ |
| **Request & Lifecycle Logs** | Request traces, jump-ahead scheduling decisions, and model load/park events | _Coming soon_ |

<!--
![Solovix Dashboard](docs/screenshots/dashboard.png)
![Solovix Engines](docs/screenshots/engines.png)
![Solovix Logs](docs/screenshots/logs.png)
-->

### Building from Source
Requires **.NET 11 SDK** (`net11.0-windows`) and, for the NativeAOT publish of the daemon and CLI, the Visual Studio **"Desktop development with C++"** tools.

```bat
build.bat /nopause
```

Outputs: `output\Solovix-Setup.exe` (web installer), `output\Solovix-Setup-Offline.exe` (carries the .NET runtime, downloaded once into `.cache\`; skip with `/nooffline`), `output\portable\`, `output\terminal\solovix-terminal-win-x64.zip`. The installer launchers are NativeAOT too.

> See [Release & Code Signing Notes](docs/release.md) for SmartScreen and SHA-256 checksum verification details.

### Supported API Endpoints
- `GET /v1/models` — merged OpenAI model list from every discovered and manual engine
- `POST /v1/chat/completions`, `/v1/completions`, `/completion`, `/v1/messages`, `/v1/responses`, `/v1/embeddings`, `/v1/images/generations`, `/api/chat`, `/api/generate`, `/api/embed`
- `GET /health` — health, Gaming Mode and model summary
- `GET /status` — live memory (RAM/VRAM), queue and loaded models
- `POST /rescan` — scan ports now

---

## Türkçe

**Bilgisayarınızdaki tüm yerel LLM motorları için tek uç nokta; GPU'da aynı anda tek model.**

Solovix; Ollama, LM Studio, Strata, llama.cpp, vLLM ve OpenAI uyumlu sunucuları `http://127.0.0.1:11111/v1` arkasında birleştirir ve VRAM için birbirleriyle çakışmalarını önler. İstek bir motora gitmeden önce, başka bir motorun GPU'da tuttuğu model boşaltılır ya da RAM'e park edilir. Masaüstü uygulaması, terminal arayüzü ve betikler ile yapay zekâ ajanları için `solovix` komutu ile gelir.

### Neden

Ollama ve LM Studio aynı GPU'da çalışınca birbirinin önüne geçer: Ollama modelini yüklü tutar, LM Studio başka bir model yükler ve sıradaki istek bellek yetersizliğiyle düşer ya da paylaşılan bellekte çok yavaşlar. Her motor yalnızca kendi modellerini yönetir; bu yüzden genelde birini kullanmadan önce diğerinde modeli elle boşaltmak gerekir.

Solovix hepsinin önünde durur. Araçlarınız tüm motorların tüm modellerini listeleyen tek bir OpenAI/Ollama uyumlu sunucu görür; Solovix istekleri sıraya alır, GPU'yu ihtiyacı olan motor için boşaltır ve modeli yükler.

### Hızlı başlangıç

[Releases](https://github.com/rusenorcun/Solovix/releases/latest) sayfasından `Solovix-Setup.exe` dosyasını indirin (terminal sürümü için `npm install -g solovix`), ardından:

```powershell
solovix status           # bulunan motorlar, bellek, ağ geçidi
solovix connect claude   # ya da vscode, continue, codex, opencode, aider
```

Diğer OpenAI uyumlu istemciler: taban URL `http://127.0.0.1:11111/v1`, API anahtarı herhangi bir değer.

### Karşılaştırma

| | Solovix | [llama-swap](https://github.com/mostlygeek/llama-swap) | Motor ayarları (Ollama `keep_alive`, LM Studio auto-evict) |
|---|---|---|---|
| Zaten kullandığınız motorlarla çalışır (Ollama, LM Studio, Strata) | Evet | Hayır, yapılandırmasındaki sunucuları kendisi başlatır | Her motor yalnızca kendi modelleri |
| Başka motorun tuttuğu VRAM'i boşaltır | Evet | Kendi başlattığı süreçler için | Hayır |
| OpenAI, Anthropic ve Ollama istemcileri için tek uç nokta | Evet | OpenAI ve Anthropic | Motor başına |
| Masaüstü uygulaması ve tepsi | Evet | Web arayüzü | Her uygulamanın kendi arayüzü |
| Platformlar | Windows | Linux, macOS, Windows | — |

Her modelin komutunu kendiniz tanımladığınız bir Linux sunucusu için llama-swap daha uygundur. Solovix, zaten birkaç motor kullandığınız ve bunların tek GPU'yu paylaşmasını istediğiniz bir Windows bilgisayar içindir.

### Özellikler
- **Değiştirilebilir Kuyruk Stratejileri:**
  - **Katı FIFO:** İstekleri geliş sırasına göre işler.
  - **Yüklü Modele Öncelik (Araya Kaynak):** Kuyrukta başka model beklerken, o an VRAM'de yüklü olan modele gelen istek gereksiz model değişimini önlemek için öne geçer. **Açlık koruması (`MaxSkipCount`)** ile önde bekleyen istek sonsuza kadar ertelenmez.
  - **Motor Yakınlığı (Engine Affinity):** Aynı motordaki istekleri gruplar.
  - **Küçük Model Öncelikli:** Küçük (ör. embedding) modelleri öne alır.
- **Otomatik Keşif + Manuel Motor Ekleme:** Açık yerel TCP portlarını tarayarak Ollama, Strata, LM Studio, llama.cpp, vLLM ve OpenAI uyumlu sunucuları otomatik tanır. Bulunamayan veya uzak/özel portlardaki motorlar arayüzden manuel olarak eklenebilir.
  - **Strata ön ayar senkronu:** `%LOCALAPPDATA%\Strata\launch\*.json` okunur; her Strata sunucusu (ön ayar, port, model) kapalıyken de listelenir, istek gelince `strata launch` ile başlatılır ve Strata bir ön ayarı başka porta taşırsa port otomatik düzeltilir.
  - Eski `vram-proxy.py` köprüsünün ayna portları (ör. 8082→18082, 11434→11433) tanınır ve modeller iki kez listelenmez.
- **RAM'e Park Etme ve Güvenli Park Koruması:**
  - Model değişiminde **Tamamen Boşalt** veya **RAM'e Park Et** seçilebilir. Ollama modellerinde `num_gpu: 0` ile ağırlıklar sistem RAM'inde sıcak tutulur; RAM parkını desteklemeyen motorlarda (ör. Strata) otomatik olarak tam boşaltmaya düşülür ve yaşam döngüsü loguna kaydedilir.
  - **Güvenli Park Etme:** Açıkken `yüklü model + yüklenecek model > kullanılabilir RAM + VRAM - güvenlik payı` koşulu sağlanıyorsa model **kesinlikle yüklenmez** ve istemciye `HTTP 503` dönülür.
- RAM'e park edilmiş bir model, Genel Bakış'taki **VRAM'e yükle** düğmesiyle ya da `solovix load` ile GPU'ya geri alınır; **RAM'den boşalt** ya da `solovix unload` RAM'i boşaltır. `solovix ps` modelin VRAM'de mi RAM'de mi olduğunu gösterir.
- **Oyun Modu & Sistem Tepsisi Servisi:**
  - Oyun Modu açıldığında gelen tüm istekler anında `HTTP 503` ile reddedilir ve hiçbir motor başlatılmaz.
  - Kapat (`X`) tuşuna basıldığında uygulama kapanmak yerine **sistem tepsisine küçülür**. Oyun Modu sistem tepsisi menüsünden doğrudan açılıp kapatılabilir.
- **İsteğe Bağlı Servis Başlatma & Geri Yükleme:** Çevrimdışı olan bir manuel motor için **Komut** veya **Windows Servisi** tanımlanabilir. İstek geldiğinde motor kapalıysa Solovix başlatır, isteği işler ve iş bittikten sonra yalnızca kendi başlattığı servisi kapatarak sunucuyu eski haline getirir.
- **Bağlantılar:** VS Code (Copilot), Continue, Claude Code, Codex CLI, opencode ve Aider tek tıkla gateway'e bağlanır; önizleme, yedek ve geri alma ile. Diğer araçlar için kısa adımlar.
- **Doğrudan Motor Portlarını Devralma:** **Motorlar** sayfasındaki anahtarla ya da `solovix takeover` ile Ollama, Strata, LM Studio (`lms`) ve Solovix'in başlattığı manuel motorlar Solovix çalıştığı sürece gizli porta (`+10000`) taşınır ve bilinen portlarını Solovix dinler; servis durduğunda veya kaldırıldığında eski portlarına döner, elle yapılmış yönlendirmelere dokunulmaz.
- **İki Ayrı Yerel Log Sistemi (`%APPDATA%\Solovix\logs\`):**
  - `requests-YYYY-MM-DD.jsonl`: İstek zamanı, istemci IP/uygulama, model, motor, istek özeti, kuyruk stratejisi, araya kaynak durumu, bekleme/işlem süresi ve HTTP sonucu.
  - `lifecycle-YYYY-MM-DD.jsonl`: Zaman bazlı model yükleme, RAM park/boşaltma, güvenli park engelleri, oyun modu ve servis açılış/kapanış kayıtları.
- **Windows 11 Tasarım & Kurulum:** .NET 11 WPF yerleşik Fluent teması, Mica pencere arka planı, Türkçe/İngilizce anlık dil değiştirme, `C:\Program Files\Solovix` altına kurulum (`Solovix-Setup.exe`) ve bağımsız kaldırma programı (`Solovix.Uninstall.exe`).

### Kurulum
[Releases](../../releases) sayfasındaki dosyalar:

| Dosya | Ne için |
|---|---|
| `Solovix-Setup.exe` (~21 MB) | **Önerilen.** Web kurulumu: .NET 11 Desktop Runtime yoksa izninizi alıp Microsoft'un resmi sitesinden indirir, imzasını doğrular ve kurar; ardından kurulum sihirbazını açar. |
| `Solovix-Setup-Offline.exe` (~81 MB) | İnternetsiz bilgisayarlar için: .NET 11 Desktop Runtime içinde gelir. |
| `Solovix-Portable-win-x64.zip` | Kurulumsuz kullanım (.NET 11 Desktop Runtime gerekir). |
| `solovix-terminal-win-x64.zip` | Yalnızca terminal, yönetici izni istemez ([`terminal/README.md`](terminal/README.md)). |
| `SHA256SUMS.txt` | Dosyaların SHA-256 özetleri. |

1. `Solovix-Setup.exe` dosyasını çalıştırın (varsayılan konum: `C:\Program Files\Solovix`). Sihirbaz kurulum türünü sorar: **Arayüz + Terminal**, **Yalnızca arayüz** veya **Yalnızca terminal**. **Windows açılınca başlat** ve **PATH'e ekle** seçenekleri varsayılan olarak işaretlidir; ikisi de sonradan Ayarlar'dan ya da `solovix autostart` / `solovix path` komutlarıyla değiştirilebilir. Windows açılınca başlatma, daemon'u oturum açılmadan da çalıştırır (Wake-on-LAN, kimsenin oturum açmadığı bir makine): kurulum, sizin hesabınızla çalışan ve parola saklamayan bir zamanlanmış görev (`Solovix`) ekler. Arayüz oturum açınca tepside açılır ve bu daemon'a bağlanır.
2. Kaldırmak için Windows **Ayarlar → Uygulamalar** üzerinden veya kurulum klasöründeki `Solovix.Uninstall.exe` dosyasını çalıştırın (`/quiet` ile sessiz).

**winget** (ilk sürüm winget deposuna kabul edildikten sonra kullanılabilir olacak):

```powershell
winget install solovix
```

**npm** (yalnızca terminal: `solovix` komutu, terminal arayüzü ve arka plan servisi; .NET gerekmez):

```powershell
npm install -g solovix
```

**Sessiz kurulum** (betikler, dağıtım araçları): `/quiet` hiç pencere açmaz, `/silent` yalnızca ilerlemeyi gösterir. Seçenekler: `/type=full|gui|terminal`, `/dir="C:\Yol"`, `/noautostart`, `/nopath`, `/nodesktop`, `/nostartmenu`, `/launch`. Sessiz modda .NET runtime eksikse kurulum 704 koduyla durur; indirilip kurulmasına izin vermek için `/installruntime` ekleyin. Kayıt: `%TEMP%\Solovix-Setup.log`.

```powershell
.\Solovix-Setup.exe /quiet /type=terminal /nodesktop
```

> Windows SmartScreen uyarısı ve SHA-256 doğrulaması için [Sürüm ve Kod İmzalama Notları](docs/release.md) belgesine bakın.

### İstemci Bağlama
OpenAI uyumlu tüm istemcilerinizi (VS Code, Cursor, Android Studio, Claude Code, Cline, Continue, OpenWebUI vb.) tek uç noktaya yönlendirin:

- **Taban URL (Base URL):** `http://127.0.0.1:11111/v1`
- **Bağlantılar:** VS Code (Copilot), Continue, Claude Code, Codex CLI, opencode ve Aider, uygulamadaki **Bağlantılar** sayfasından ya da `solovix connect <araç>` ile tek adımda bağlanır. Her model motor etiketiyle (`gemma4:12b (ollama)`) yazılır; VS Code ve opencode motor başına ayrı sağlayıcı (`Ollama (Solovix)`, `Strata (Solovix)`) alır. Önce değişiklik gösterilir, dosya yedeklenir; **Bağlantıyı kaldır** önceki değerleri geri koyar. Cline, Roo Code, JetBrains, Android Studio, Open WebUI, Zed ve Cursor için sayfada kısa adımlar var. `solovix disconnect <araç>` Solovix'in değiştirdiklerini geri alır; `solovix connect reset <araç>` aracın Solovix ayarlarını tamamen temizler.
- **Ayrıntılı istemci yapılandırma örnekleri:** [İstemci Bağlama Rehberi (`docs/clients.md`)](docs/clients.md)

### Terminal ve Komut Satırı
Uygulamada yapılabilen her şey cmd veya PowerShell'den de yapılabilir. Masaüstü uygulaması, terminal arayüzü ve `solovix` komutu aynı arka plan servisine (`solovix-daemon.exe`) bağlanır.

```powershell
solovix                  # terminal içi arayüz
solovix status           # ağ geçidi, motorlar, bellek
solovix list             # bulunan sağlayıcılar (ls)
solovix list -p ollama   # yalnızca Ollama modelleri (-p oll de olur)
solovix ps               # VRAM'deki modeller (loaded)
solovix load qwen4       # kısa ad yeter; birden çok eşleşirse adaylar listelenir
solovix unload --all --yes
solovix config set queue.policy fifo
solovix connect claude   # Claude Code'u Solovix'e bağla (disconnect ile geri alınır)
solovix takeover ollama  # Ollama portunu Solovix çalıştığı sürece devral (release ile bırakılır)
solovix --help
```

- Ayarlar `%APPDATA%\Solovix` altında düz JSON dosyalarındadır: `config.json`, `engines\*.json`, `pins.json`. Elle düzenlenen dosyalar anında yeniden yüklenir; hatalı dosyada son geçerli ayar korunur.
- `list`, `ps`, `load`, `unload`, `park` kısayolları `solovix models …` komutlarıyla aynı işi yapar. Model adı olarak tam id ya da bir parçası verilebilir (sıra: tam eşleşme → büyük/küçük harf duyarsız → önek → içerir); birden çok model eşleşirse hiçbir şey yapılmaz ve adaylar listelenir (çıkış kodu 2).
- Her komut `--json` ile makinece okunabilir çıktı verir. Yapay zekâ ajanları için komut rehberi: [`skills/solovix/SKILL.md`](skills/solovix/SKILL.md).
- Yalnızca terminal kurulumu (yönetici gerektirmez): Releases'teki `solovix-terminal-win-x64.zip` dosyasını açıp `install.ps1` çalıştırın. Ayrıntılar: [`terminal/README.md`](terminal/README.md).
- PATH'e eklenmediyse komut yalnızca kurulum klasöründeki `bin\solovix.exe` ile çalışır; sonradan eklemek için `bin\add-to-path.cmd` ya da `solovix path add`.

### Ekran Görüntüleri
> Görseller `docs/screenshots/` altına eklendiğinde aşağıdaki yer tutucular güncellenecektir.

| Görünüm | Açıklama | Durum |
|---|---|---|
| **Ana Panel (Dashboard)** | Canlı VRAM/RAM kullanımı, aktif model ve kuyruk akışı | _Yakında eklenecek_ |
| **Motorlar & Manuel Yapılandırma** | Otomatik keşfedilen motorlar, Strata ön ayarları ve isteğe bağlı servis ayarları | _Yakında eklenecek_ |
| **İstek & Yaşam Döngüsü Logları** | İstek geçmişi, araya kaynak kararları ve model yükleme/park kayıtları | _Yakında eklenecek_ |

<!--
![Solovix Ana Panel](docs/screenshots/dashboard.png)
![Solovix Motorlar](docs/screenshots/engines.png)
![Solovix Loglar](docs/screenshots/logs.png)
-->

### Kaynaktan Derleme
Gereksinim: **.NET 11 SDK** (`net11.0-windows`) ve NativeAOT yayını (daemon ve CLI) için Visual Studio **"C++ ile masaüstü geliştirme"** araçları.

```bat
build.bat
```

Betik tüm testleri çalıştırır ve `output\` klasörüne şunları üretir:
- `output\Solovix-Setup.exe` (web kurulumu) ve `output\Solovix-Setup-Offline.exe` (.NET runtime içinde; `.cache\` altına bir kez indirilir, `/nooffline` ile atlanır). Kurulum başlatıcıları da NativeAOT'dir.
- `output\portable\Solovix.App.exe` (taşınabilir sürüm)
- `output\portable\Solovix.Uninstall.exe` (bağımsız kaldırıcı)
- `output\terminal\solovix-terminal-win-x64.zip` (yalnızca terminal paketi)


### Desteklenen API Uç Noktaları
- `GET /v1/models` — Tüm keşfedilen ve manuel motorlardaki birleşik OpenAI model listesi
- `POST /v1/chat/completions`, `/v1/completions`, `/completion`, `/v1/messages`, `/v1/responses`, `/v1/embeddings`, `/v1/images/generations`, `/api/chat`, `/api/generate`, `/api/embed`
- `GET /health` — Sağlık, Oyun Modu ve model özeti
- `GET /status` — Canlı bellek (RAM/VRAM), kuyruk ve yüklü model durumu
- `POST /rescan` — Anlık port taraması

---

## Lisans / License

**Solovix License (Attribution)** — Ayrıntılar için [LICENSE](LICENSE) dosyasına bakın.  
Ticari olmayan kullanım tamamen ücretsizdir. Kaynak kodun ticari amaçlar dahil herhangi bir amaçla kullanımı ise görünür referans verilmesi koşuluyla ücretsizdir:

```text
Based on Solovix by rusenorcun
https://github.com/rusenorcun/Solovix
```
