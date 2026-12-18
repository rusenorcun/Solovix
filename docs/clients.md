# İstemci Bağlama / Connecting Clients

**🇹🇷 [Türkçe](#türkçe) · 🇬🇧 [English](#english)**

---

## Türkçe

Solovix iki şekilde kullanılabilir:

| Yol | Adres | Ne zaman |
|---|---|---|
| **Birleşik uç nokta** | `http://127.0.0.1:11111/v1` | Yeni kurulumlar. Tüm motorların modelleri tek listede, model adına göre doğru motora gider. |
| **Sabitlenmiş port** | ör. `http://127.0.0.1:8082` | Bir motorun kendi portuna ayarlı eski istemciler. Ayar değiştirmeden çalışır, yine de Solovix kuyruğundan geçer. |

Her iki yolda da çıkarım istekleri aynı kuyruktan geçer, gerekirse diğer modeller VRAM'den boşaltılır, Oyun Modu açıkken `503` döner ve her şey loglanır.

### Model adları

`GET /v1/models` modelleri motor etiketiyle listeler: `gpt-oss:20b (ollama)`, `qwen4-35b-a3b-ud-q4_k_xl (strata)`. İsteklerde etiketli ya da etiketsiz ad kullanılabilir; Solovix etiketi motora göndermeden önce kaldırır. Etiketleri **Ayarlar**'dan kapatabilirsiniz.

### Bağlantılar: araçları tek tıkla bağlama

Uygulamadaki **Bağlantılar** sayfası ya da `solovix connect`, kurulu araçların kendi ayar dosyasına Solovix adresini yazar. Yalnızca ilgili anahtarlar değişir; yorumlar ve diğer ayarlar kalır.

| Araç | Dosya | Yazılanlar |
|---|---|---|
| VS Code / VS Code Insiders (Copilot) | `%APPDATA%\Code\User\chatLanguageModels.json` (Insiders: `Code - Insiders`) | `Solovix` grubu: `vendor: customendpoint`, `apiType: chat-completions`, her model için `url: http://127.0.0.1:11111/v1/chat/completions` |
| Continue | `%USERPROFILE%\.continue\config.yaml` | `models:` altında `# solovix:begin` / `# solovix:end` arasında `provider: openai`, `apiBase`, `apiKey: solovix` |
| Claude Code | `%USERPROFILE%\.claude\settings.json` (`CLAUDE_CONFIG_DIR`) | `env.ANTHROPIC_BASE_URL` (`/v1` olmadan), `env.ANTHROPIC_MODEL` ve `ANTHROPIC_DEFAULT_OPUS/SONNET/HAIKU_MODEL`; anahtar yoksa `env.ANTHROPIC_AUTH_TOKEN: solovix` |
| Codex CLI | `%USERPROFILE%\.codex\config.toml` (`CODEX_HOME`) | `[model_providers.solovix]` (`base_url`, `wire_api = "responses"`), `model`, `model_provider = "solovix"` |
| opencode | `%USERPROFILE%\.config\opencode\opencode.json` ya da `.jsonc` (`OPENCODE_CONFIG`) | `provider.solovix` (`@ai-sdk/openai-compatible`, `options.baseURL`, `models`), `model: solovix/<model>` |
| Aider | `%USERPROFILE%\.aider.conf.yml` | `openai-api-base`, `model: openai/<model>`; anahtar yoksa `openai-api-key: solovix` |

- **Önizleme:** her değişiklik uygulanmadan önce `anahtar: eski → yeni` olarak gösterilir (`--dry-run` yalnızca gösterir).
- **Yedek:** var olan dosya önce `%APPDATA%\Solovix\backups\connect\<araç>\<zaman>\` altına kopyalanır. Değiştirilen eski değerler `%APPDATA%\Solovix\connections.json` içinde tutulur.
- **Bağlantıyı kaldır:** yalnızca Solovix'in yazdığı ve hâlâ aynı duran değerleri siler, öncekileri geri koyar. Solovix'in açtığı dosya boş kalırsa silinir.
- **Sıfırla** (Claude Code, Codex, opencode, Aider): Solovix'ten bağımsız olarak base URL, model ve sağlayıcı ayarlarını kaldırır; araç kendi varsayılan modeline döner. Onay ister, önce yedek alır.
- Ayrıştırılamayan dosyaya hiçbir şey yazılmaz. API anahtarlarına ve diğer sağlayıcı ayarlarına dokunulmaz.
- Araç açıksa değişikliğin geçmesi için yeniden başlatılması gerekir; uygulama ve komut bunu söyler.
- Model gerektiren araçlarda model `/v1/models` listesinden seçilir (uygulamada üstteki **Model** kutusu, komutta `--model`; kısa ad yeter).

```powershell
solovix connect                     # araçlar ve durumları
solovix connect claude -m qwen4     # Claude Code'u bağla
solovix connect --all -m qwen4 --yes
solovix disconnect claude
solovix connect reset codex         # Codex'i kendi varsayılanına döndür
solovix connect guide cline         # elle bağlanan araç için adımlar
```

**Elle bağlanan araçlar:** Cline, Roo Code, JetBrains AI Assistant, Android Studio (Gemini), Open WebUI, Zed, Cursor ve VSCodium'un ayarları bir veritabanında ya da arayüzde durur; Solovix bunlara yazmaz. Sayfanın altında (ve `solovix connect guide`) kısa adımlar ile kopyalanabilir URL ve API anahtarı (`solovix`, herhangi bir değer olur) vardır. Android Studio yalnızca port sorar ve Ollama API'si konuşur; ona sabitlenmiş Ollama portunu verin.

### Sabitlenmiş portlar

**Motorlar** sayfasındaki **Sabitlenmiş Portlar** bölümünden eklenir, düzenlenir, silinir veya kapatılıp açılır; kaydedince gateway yeniden başlar ve her portun durumu (Dinliyor / Dolu) orada ve **Genel Bakış**'ta görünür. Aynı ayar `%APPDATA%\Solovix\settings.json` içinde `pinnedListeners` olarak saklanır:

```json
"pinnedListeners": [
  { "name": "Strata qwen4",           "port": 8082,  "targetHost": "127.0.0.1", "targetPort": 18082, "enabled": true },
  { "name": "Strata qwen4-sansursuz", "port": 8083,  "targetHost": "127.0.0.1", "targetPort": 18083, "enabled": true },
  { "name": "Ollama",                 "port": 11434, "targetHost": "127.0.0.1", "targetPort": 11433, "enabled": true }
]
```

- Çıkarım istekleri (`/v1/chat/completions`, `/v1/messages`, `/api/chat`, `/api/generate`, `/v1/embeddings`, ... ve Strata'nın `/load`'u) kuyruğa girer.
- Diğer her şey (`/health`, `/unload`, `/api/ps`, `/api/tags`, `/v1/models`, ...) motora olduğu gibi iletilir.
- Tek modelli bir motorda (Strata sunucusu) istekteki `model` adı değiştirilmeden iletilir; Claude Code'un gönderdiği `claude-...` adları sorun olmaz.
- Ollama'nın boşaltma isteği (`keep_alive: 0`, boş prompt) kuyruğa girmez ve başka modelleri boşaltmaz.
- Port doluysa (ör. Ollama hâlâ 11434'te çalışıyorsa) yalnızca o port atlanır; nedeni yaşam döngüsü loguna (`pinned_listener_failed`) yazılır.
- Ollama'yı 11434'te sabitlemek için önce Ollama'yı başka bir porta taşıyın (ör. `OLLAMA_HOST=127.0.0.1:11433`).
- **Otomatik devralma (`solovix takeover`):** Bunu elle yapmak yerine **Motorlar** sayfasındaki **"Doğrudan istekleri Solovix'ten geçir"** anahtarını açabilir, **Bağlantılar** sayfasından **"Tüm motorları Solovix'e al"** düğmesini kullanabilir ya da terminalde `solovix takeover <motor>|--all` çalıştırabilirsiniz. Solovix çalıştığı sürece motor gizli porta (`+10000`) taşınır ve eski portu sabitlenir; Solovix kapandığında veya `solovix release <motor>|--all` çalıştırıldığında önceki ayarlar `%APPDATA%\Solovix\takeover.json` üzerinden geri yüklenir. Önceden elle yapılmış yönlendirmeler korunur.

### VS Code (Copilot Chat, custom endpoint)

`%APPDATA%\Code\User\chatLanguageModels.json` içinde, birleşik uç noktayla:

```json
{
  "id": "gpt-oss:20b",
  "name": "gpt-oss 20B (Solovix)",
  "url": "http://127.0.0.1:11111/v1/chat/completions"
}
```

Sabitlenmiş portla (Strata, mevcut ayarlarınız değişmeden):

```json
{
  "id": "qwen4-35b-a3b-ud-q4_k_xl",
  "url": "http://127.0.0.1:8082/v1/chat/completions"
}
```

### Claude Code

Strata Anthropic Messages API'sini (`/v1/messages`) konuşur. En kolayı sabitlenmiş port:

```powershell
$env:ANTHROPIC_BASE_URL = "http://127.0.0.1:8082"
$env:ANTHROPIC_AUTH_TOKEN = "local"   # yerel motorlar anahtar istemez; boş olmayan bir değer yeter
claude
```

Birleşik uç noktayı kullanmak isterseniz model adını açıkça verin, çünkü Solovix modeli adından bulur:

```powershell
$env:ANTHROPIC_BASE_URL = "http://127.0.0.1:11111"
$env:ANTHROPIC_MODEL = "qwen4-35b-a3b-ud-q4_k_xl"
$env:ANTHROPIC_SMALL_FAST_MODEL = "qwen4-35b-a3b-ud-q4_k_xl"
claude
```

### Cursor, Continue ve diğer OpenAI uyumlu istemciler

- Base URL: `http://127.0.0.1:11111/v1`
- API key: herhangi bir değer (ör. `local`)
- Model: `GET /v1/models` listesindeki ad

### Open WebUI

- **OpenAI bağlantısı:** `http://host.docker.internal:11111/v1` (Docker içinde) ya da `http://127.0.0.1:11111/v1`. Tüm motorların modelleri görünür.
- **Ollama bağlantısı:** sabitlenmiş Ollama portu, ör. `http://host.docker.internal:11434`. Yalnızca Ollama modelleri görünür.

Open WebUI istekleri kendi sunucusundan gönderdiği için tarayıcı origin kısıtına takılmaz.

### Tarayıcıdan doğrudan çağıran uygulamalar

Solovix, başka bir siteden gelen tarayıcı isteklerini `403` ile reddeder (localhost sayfaları serbesttir). Kendi web arayüzünüzü başka bir adreste çalıştırıyorsanız **Ayarlar → Ağ Geçidi → İzin Verilen Siteler** alanına ekleyin (virgülle ayırın) ya da `settings.json` içinde izin verin:

```json
"allowedOrigins": [ "https://chat.ornek.com" ]
```

### Hızlı deneme

```powershell
curl http://127.0.0.1:11111/v1/models
curl http://127.0.0.1:11111/v1/chat/completions -H "Content-Type: application/json" `
  -d '{"model":"gpt-oss:20b","messages":[{"role":"user","content":"Merhaba"}]}'
curl http://127.0.0.1:11111/status
```

---

## English

Solovix can be used two ways:

| Way | Address | When |
|---|---|---|
| **Unified endpoint** | `http://127.0.0.1:11111/v1` | New setups. All engines' models in one list, routed by model name. |
| **Pinned port** | e.g. `http://127.0.0.1:8082` | Existing clients configured for one engine's own port. They keep working unchanged and still go through Solovix's queue. |

Either way, inference requests share one queue, other models are evicted from VRAM when needed, Gaming Mode answers `503`, and everything is logged.

### Model names

`GET /v1/models` lists models tagged with their engine, e.g. `gpt-oss:20b (ollama)`. Tagged and untagged names both work; the tag is stripped before the request reaches the engine. Tags can be turned off in **Settings**.

### Connections: one-click setup

The app's **Connections** page, or `solovix connect`, writes the Solovix address into each installed tool's own settings file. Only the relevant keys change; comments and other settings stay.

| Tool | File | What is written |
|---|---|---|
| VS Code / VS Code Insiders (Copilot) | `%APPDATA%\Code\User\chatLanguageModels.json` (Insiders: `Code - Insiders`) | a `Solovix` group: `vendor: customendpoint`, `apiType: chat-completions`, `url: http://127.0.0.1:11111/v1/chat/completions` per model |
| Continue | `%USERPROFILE%\.continue\config.yaml` | under `models:`, between `# solovix:begin` / `# solovix:end`: `provider: openai`, `apiBase`, `apiKey: solovix` |
| Claude Code | `%USERPROFILE%\.claude\settings.json` (`CLAUDE_CONFIG_DIR`) | `env.ANTHROPIC_BASE_URL` (no `/v1`), `env.ANTHROPIC_MODEL` and `ANTHROPIC_DEFAULT_OPUS/SONNET/HAIKU_MODEL`; `env.ANTHROPIC_AUTH_TOKEN: solovix` when no key is set |
| Codex CLI | `%USERPROFILE%\.codex\config.toml` (`CODEX_HOME`) | `[model_providers.solovix]` (`base_url`, `wire_api = "responses"`), `model`, `model_provider = "solovix"` |
| opencode | `%USERPROFILE%\.config\opencode\opencode.json` or `.jsonc` (`OPENCODE_CONFIG`) | `provider.solovix` (`@ai-sdk/openai-compatible`, `options.baseURL`, `models`), `model: solovix/<model>` |
| Aider | `%USERPROFILE%\.aider.conf.yml` | `openai-api-base`, `model: openai/<model>`; `openai-api-key: solovix` when no key is set |

- **Preview:** every change is shown as `key: old → new` before it is applied (`--dry-run` only shows it).
- **Backup:** an existing file is copied to `%APPDATA%\Solovix\backups\connect\<tool>\<time>\` first. Replaced values are kept in `%APPDATA%\Solovix\connections.json`.
- **Disconnect** removes only what Solovix wrote and is still unchanged, and puts the previous values back. A file Solovix created is deleted when it ends up empty.
- **Reset** (Claude Code, Codex, opencode, Aider) removes base URL, model and provider overrides whoever set them, so the tool goes back to its own default model. It asks first and takes a backup.
- A file that cannot be parsed is not written. API keys and other provider settings are not touched.
- A tool that is open has to be restarted to pick up the change; the app and the command say so.
- Tools that need a model get one from `/v1/models` (the **Model** box at the top of the page, `--model` on the command line; a short name is enough).

```powershell
solovix connect                     # tools and their state
solovix connect claude -m qwen4     # connect Claude Code
solovix connect --all -m qwen4 --yes
solovix disconnect claude
solovix connect reset codex         # back to Codex's own defaults
solovix connect guide cline         # steps for a tool set up by hand
```

**Tools set up by hand:** Cline, Roo Code, JetBrains AI Assistant, Android Studio (Gemini), Open WebUI, Zed, Cursor and VSCodium keep their settings in a database or in their UI; Solovix does not write to them. The bottom of the page (and `solovix connect guide`) has short steps plus the URL and API key to copy (`solovix`; any value works). Android Studio asks only for a port and speaks the Ollama API; give it the pinned Ollama port.

### Pinned ports

Add, edit, delete or switch them off under **Pinned Ports** on the **Engines** page; saving restarts the gateway, and each port's state (Listening / In use) is shown there and on **Overview**. They are stored under `pinnedListeners` in `%APPDATA%\Solovix\settings.json` (see the Turkish section for an example).

- Inference requests (and Strata's `/load`) are queued; everything else (`/health`, `/unload`, `/api/ps`, `/api/tags`, `/v1/models`, ...) is forwarded as is.
- On a single-model engine (a Strata server) the request's `model` is forwarded untouched, so Claude Code's `claude-...` names work.
- An Ollama unload request (`keep_alive: 0`, empty prompt) is not queued and evicts nothing else.
- A busy port (e.g. Ollama still on 11434) is skipped on its own and logged as `pinned_listener_failed`. Move Ollama first, e.g. `OLLAMA_HOST=127.0.0.1:11433`.
- **Automatic port takeover (`solovix takeover`):** Instead of moving ports by hand, turn on **"Route direct requests through Solovix"** on the **Engines** page, click **"Route all engines through Solovix"** on **Connections**, or run `solovix takeover <engine>|--all`. While Solovix runs, the engine moves to a hidden port (`+10000`) and Solovix listens on its well-known port; stopping Solovix or running `solovix release <engine>|--all` restores the previous settings from `%APPDATA%\Solovix\takeover.json`, while hand-made setups are kept untouched.

### VS Code, Claude Code, Cursor, Continue, Open WebUI

- **VS Code custom endpoint:** `"url": "http://127.0.0.1:11111/v1/chat/completions"` (or a pinned port).
- **Claude Code:** `ANTHROPIC_BASE_URL=http://127.0.0.1:8082` (pinned Strata port), or `http://127.0.0.1:11111` together with `ANTHROPIC_MODEL=<model id>`. Set `ANTHROPIC_AUTH_TOKEN` to any non-empty value.
- **OpenAI-compatible clients:** base URL `http://127.0.0.1:11111/v1`, any API key.
- **Open WebUI:** OpenAI connection to `.../11111/v1` for all engines, or an Ollama connection to the pinned Ollama port.

### Browser apps

Browser requests from other sites are rejected with `403` (localhost pages are allowed). Allow your own origin in **Settings → Gateway → Allowed Origins** (comma-separated), or with `"allowedOrigins": ["https://chat.example"]` in `settings.json`.
