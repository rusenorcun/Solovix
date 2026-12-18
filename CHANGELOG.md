# Changelog

All notable changes to **Solovix** will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [1.0.1] - 2026-12-18

### Fixed
- A request to an engine that Solovix starts on demand (such as a Strata preset) now frees VRAM before the engine starts. Before, Strata loaded its model while another engine still held the GPU, which made the switch several times slower. The same applies to `solovix load`.
- When Ollama reports a loaded model as smaller than its file on disk (Ollama 0.40 shows gemma4:12b, 7.5 GB, as 1.5 GB), Solovix uses the file size. Loaded models, `solovix ps` and the Safe Parking check no longer count such a model as much smaller than it is.

### Changed
- Settings: the Save button moved from the top of the page to a bar at the bottom that appears once a setting changes, with Discard next to it.
- Overview: the model of the request in progress shows under "Loaded models" as "Loading" until the engine reports it (Ollama lists a model only once it has finished loading).

## [1.0.0] - 2026-12-17

First public release.

### Gateway and scheduling
- **Unified OpenAI-compatible gateway (`http://127.0.0.1:11111/v1`):**
  - Routes `/v1/models`, `/v1/chat/completions`, `/v1/completions`, `/completion`, `/v1/messages`, `/v1/responses`, `/v1/embeddings`, `/v1/images/generations`, `/api/chat`, `/api/generate` and `/api/embed`.
  - Operational endpoints: `GET /health`, `GET /status` and `POST /rescan`.
- **Queue policies:** strict FIFO, loaded-model priority (jump-ahead with starvation protection via `MaxSkipCount`), engine affinity and smallest model first.
- **Engine discovery and manual engines:**
  - Fingerprints local listening ports for Ollama, Strata, LM Studio, llama.cpp, vLLM and OpenAI-compatible servers.
  - Strata launch preset sync (`%LOCALAPPDATA%\Strata\launch\*.json`), including offline listing, on-demand launch and port re-mapping.
  - Legacy `vram-proxy.py` mirror ports are detected so models are not listed twice.
  - Manual engines with on-demand **Command** or **Windows Service** startup and automatic restore afterwards.
- **Pinned ports** (e.g. 8082 → Strata 18082, 11434 → Ollama 11433) so existing clients keep working.
- **Engine port takeover (`solovix takeover` / `solovix release`):** while Solovix runs, moves Ollama (`OLLAMA_HOST`), Strata (`launch\*.json`), LM Studio (`lms`) and Solovix-started manual engines (`--port`) to a hidden port (`+10000`) and listens on their default port; restores previous values on daemon stop, Windows sign-out or uninstall, preserves hand-made setups, and reports external port holders (`port_in_use`) without touching them.
- **RAM parking and Safe Parking guard:**
  - Unload strategy: **Full Unload** or **Park to RAM** (e.g. Ollama `num_gpu: 0` + `keep_alive`, falling back to a full unload on engines that cannot park).
  - Safe Parking (`HTTP 503`) prevents running out of memory when `loaded + incoming > available RAM + VRAM - safety margin`.
  - A parked model goes back to VRAM on the next request or with "Load to VRAM" (`solovix load`); Solovix drops the RAM copy first, because Ollama keeps serving a model loaded with `num_gpu: 0` from the CPU. "Unload from RAM" (`solovix unload`) frees it, and `solovix ps` shows VRAM or RAM.
- **Gaming mode:** instant `HTTP 503` without waking engines while it is on.
- **Local JSONL logs** (`%APPDATA%\Solovix\logs\`): `requests-YYYY-MM-DD.jsonl` (requests, queue decisions, latency, status) and `lifecycle-YYYY-MM-DD.jsonl` (load/park/unload, Safe Parking blocks, gaming mode, service start/stop).

### Background service, terminal and configuration
- **Background daemon** (`solovix-daemon.exe`) hosting the gateway; the desktop app, the terminal UI and the CLI are all clients over a per-user named pipe.
- **`solovix` command** for cmd/PowerShell covering everything the desktop app does (service, models, engines, pinned ports, config, policy, gaming mode, logs, Strata), with `--json` output and stable exit codes. Typing just `solovix` opens an in-terminal UI.
- **Short LLM commands:** `solovix list` (`ls`) shows providers, `list -p <provider>` their models; `ps` (`loaded`), `load`, `unload`, `park`.
- **Short model names:** part of a model id is enough (exact → case-insensitive → prefix → contains); an ambiguous name does nothing and exits 2 with `ambiguous_model` and the candidates. Tab completion offers real model ids and providers.
- **Plain JSON config** in `%APPDATA%\Solovix` (`config.json`, `engines\*.json`, `pins.json`) with JSON schemas and hot reload; an invalid file keeps the last good settings.
- **Agent guide** `skills/solovix/SKILL.md` for AI coding agents.

### Connections
- **Connections page and `solovix connect`:** point coding tools at the gateway by editing their own settings file.
  - Automatic: VS Code and VS Code Insiders (Copilot custom endpoint, `chatLanguageModels.json`), Continue (`config.yaml`), Claude Code (`settings.json` env), Codex CLI (`config.toml`), opencode (`opencode.json[c]`), Aider (`.aider.conf.yml`).
  - Every connected model carries its engine tag (`gemma4:12b (ollama)`); VS Code and opencode group models per engine (`Ollama (Solovix)`, `Strata (Solovix)`, opencode keys `solovix-<engine>`).
  - Only the relevant keys change; comments and other settings stay, and a file that cannot be parsed is not written. A preview comes first and a backup goes to `%APPDATA%\Solovix\backups\connect\<tool>\<time>\`.
  - Disconnect puts the previous values back. Reset (Claude Code, Codex, opencode, Aider) removes base URL / model / provider overrides so the tool goes back to its own defaults.
  - Step-by-step guides for tools connected by hand: Cline, Roo Code, JetBrains AI Assistant, Android Studio (Gemini), Open WebUI, Zed, Cursor, VSCodium.
  - CLI: `solovix connect [tool] [--model] [--all]`, `solovix disconnect <tool>|--all`, `solovix connect reset <tool>`, `solovix connect guide [tool]`, all with `--json`, `--yes` and `--dry-run`.

### Desktop app
- .NET 11 WPF app with Fluent theming, Mica backdrop and instant TR/EN switching.
- Closing the window hides Solovix to the tray; tray "Exit Solovix" stops the daemon too.
- "Start with Windows" and "Add to PATH" can be changed in Settings at any time.

### Low memory use
Measured in use, private bytes / working set:

| Process | MB |
|---|---|
| Daemon (after 5 minutes) | 22 / 42 |
| One CLI command | 11 / 28 |
| Terminal UI | 29 / 49 |
| App in the tray | 48 / 24 |
| App with the window open | 63 / 136 (most of the working set is shared .NET/WPF system pages) |

The daemon and the CLI are NativeAOT: one native exe each, no .NET runtime needed.

### Installation
- **Web installer** `Solovix-Setup.exe` (~21 MB, needs no .NET): checks for the .NET 11 Desktop Runtime and, with your OK, downloads it from Microsoft, verifies its signature and installs it before opening the wizard.
- **Offline installer** `Solovix-Setup-Offline.exe` (~81 MB) carrying the .NET 11 Desktop Runtime.
- Install types: GUI + Terminal / GUI only / Terminal only, with "Start with Windows" and "Add to PATH" (both on by default).
- **Start before sign-in**: "Start with Windows" also adds a boot task that runs the daemon as your account before anyone signs in (Wake-on-LAN, headless use), without storing a password. The app opens in the tray at sign-in and connects to it; signing out does not stop it. Settings has "Run before sign-in"; `solovix autostart on --sign-in-only` leaves it out.
- **Silent install** for scripts and winget: `/quiet`, `/type=full|gui|terminal`, `/dir=...`, `/noautostart`, `/nopath`, `/nodesktop`, `/nostartmenu`, `/launch`, `/installruntime`; MSI-style exit codes and `%TEMP%\Solovix-Setup.log`.
- **Terminal-only package** `solovix-terminal-win-x64.zip` (no admin, no .NET needed), portable build and standalone uninstaller.
- **winget manifests** in `packaging/winget/` (`winget install solovix` once published).
