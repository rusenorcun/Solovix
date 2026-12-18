---
name: solovix
description: Control Solovix, the local LLM router and VRAM coordinator on this Windows PC, from the terminal. Use when the user asks to list, load, unload or park local models; check what is in VRAM; manage engines (Ollama, Strata, llama.cpp, LM Studio, vLLM, OpenAI-compatible); pinned ports; queue or eviction policy; gaming mode; Solovix logs; or to start/stop the Solovix daemon. Every command has `--json` for machine-readable output.
---

# Solovix CLI

Solovix puts every local LLM engine behind one OpenAI/Ollama-compatible gateway
(default `http://127.0.0.1:11111/v1`) and makes sure only one model holds the GPU at a time.
A background **daemon** (`solovix-daemon.exe`) runs the gateway; the CLI, the terminal UI and the
desktop app are all clients of it over a per-user named pipe.

- `solovix` with no arguments opens the terminal UI (only in a real console). Agents should always use subcommands.
- Add `--json` to any command for JSON on stdout. Errors then come as JSON too (see *Errors*).
- `--quiet` prints data only, `--no-color` disables colors, `--lang tr|en` picks the language.
- Model ids are as the gateway shows them: `name (engine)`, e.g. `"gpt-oss:20b (ollama)"`. Quote them.
- **Short names work everywhere a model is expected:** `solovix load qwen4` picks the one model whose id is
  exactly that, then case-insensitively, then starts with it, then contains it. If several match, nothing is
  done: exit 2, `error.code = "ambiguous_model"` and `error.candidates` lists the full ids. Retry with one of them.

## Quick commands (use these first)

| Command | Same as | What it does |
|---|---|---|
| `solovix list` (`ls`) | — | Providers found → `[{ provider, name, engines, engines_online, models, state }]` (`state`: online/partial/offline). |
| `solovix list -p ollama` | `models list -p ollama` | Only that provider's models. Case-insensitive, a prefix is enough (`-p oll`). |
| `solovix ps` (`loaded`) | `models loaded` | What is in VRAM / parked in RAM (`WHERE` column: VRAM or RAM). |
| `solovix load <model>` | `models load` | Load now (queue and VRAM rules apply). A model parked in RAM goes back to VRAM. |
| `solovix unload <model>` / `solovix unload --all [--yes]` | `models unload` | Free VRAM; a parked model is removed from RAM. |
| `solovix park <model>` | `models park` | Move an Ollama model from VRAM to RAM. |

Same output, `--json` and exit codes as the `models` commands. Unknown provider for `-p` → exit 4.

## When to use

| The user wants to… | Run |
|---|---|
| see what is running / loaded | `solovix status --json` |
| see which providers/engines exist | `solovix list --json` |
| list usable model ids | `solovix models list --json` (one provider: `solovix list -p ollama --json`) |
| load / unload a model | `solovix load qwen4` / `solovix unload qwen4` |
| free the GPU | `solovix unload --all --yes` |
| switch the queue policy | `solovix policy queue smallest` |
| block all inference (gaming) | `solovix gaming on` |
| add an engine | `solovix engine add <id> --type llamacpp --port 8080` |
| see why a request failed | `solovix logs requests --outcome error --tail 20 --json` |
| point Claude Code / Codex / VS Code … at Solovix | `solovix connect claude --model qwen4 --yes` |

## Exit codes

| Code | Meaning |
|---|---|
| 0 | OK |
| 1 | Error, or the user declined a confirmation |
| 2 | Usage error (bad arguments, unknown key, invalid value) |
| 3 | Daemon not running → run `solovix start` |
| 4 | Not found (model, engine, pin, config key) |
| 5 | Upstream engine error |
| 6 | Config files invalid (`solovix config validate`) |

## Errors (`--json`)

With `--json`, errors are printed as JSON on **stdout** (nothing on stderr) and the exit code is set:

```json
{ "ok": false, "exit_code": 3, "error": { "code": "daemon_not_running", "message": "The Solovix daemon is not running.", "hint": "Start it with: solovix start", "candidates": null } }
```

`candidates` is set for `ambiguous_model` (exit 2) and for an unknown `-p` provider (the providers found).

`daemon_unreachable` (exit 3) means the daemon runs but this shell cannot open its pipe, usually because the
daemon was started as administrator. Do not run `solovix start`; ask the user to exit Solovix from the tray and
start it normally.

## Service

| Command | What it does |
|---|---|
| `solovix start` | Start the daemon (no window) and wait until it answers. No-op if already running. |
| `solovix stop [--force]` | Stop the daemon gracefully (engines it started are restored). `--force` kills it if it hangs. |
| `solovix restart` | Stop, then start. |
| `solovix status` | Gateway URL, gaming mode, policies, VRAM/RAM, active request, queue, loaded models, engines, pinned ports, config errors. Works without the daemon (reports it as stopped). |
| `solovix daemon [--background]` | Run the daemon in this console (Ctrl+C stops it). `--background` = `solovix start`. |
| `solovix autostart on [--daemon] [--sign-in-only]` / `solovix autostart off` / `solovix autostart status` | Start Solovix with Windows. Adds a boot task (`Solovix`, S4U, no stored password) that starts the daemon before sign-in, which asks for administrator permission once, plus the HKCU Run value `Solovix` for sign-in (the desktop app if installed, else the daemon; `--daemon` forces the daemon). `--sign-in-only` skips the boot task. |
| `solovix path add` / `solovix path remove` / `solovix path status` | Add or remove the folder of `solovix.exe` in the user PATH (new terminals see it). |
| `solovix doctor` | Checks install, PATH, autostart, daemon, gateway port, config files, engines. |

`status --json` shape:

```json
{
  "daemon": { "running": true, "pid": 1234, "version": "1.0.0", "started_at": "…", "pipe": "…", "config_dir": "…" },
  "gateway": { "running": true, "host": "127.0.0.1", "port": 11111, "url": "http://127.0.0.1:11111/v1", "error": null },
  "gaming_mode": false, "queue_policy": "loaded_model_priority", "eviction_policy": "full_unload", "safe_parking": true,
  "memory": { "total_vram_mb": 16376, "used_vram_mb": 2100, "available_ram_mb": 19000, "gpu": "…" },
  "active": null, "queue": [],
  "loaded": [ { "model": "gemma4:12b", "id": "gemma4:12b (ollama)", "engine": "ollama", "port": 11433, "residency": "vram", "vram_mb": 7650 } ],
  "backends": [ { "engine": "ollama", "host": "127.0.0.1", "port": 11433, "online": true, "manual": false, "models": ["gemma4:12b"] } ],
  "pins": [ { "name": "strata", "port": 8082, "target": "127.0.0.1:18082", "enabled": true, "listening": true, "error": null } ],
  "config_errors": []
}
```

## Models (daemon required)

| Command | What it does |
|---|---|
| `solovix models list [--refresh] [-p PROVIDER]` | All models of all engines → `[{ id, raw_id, engine, host, port, online, auto_start, size_mb }]`. `id` is what clients send to the gateway. |
| `solovix models loaded` | Models in VRAM or parked in RAM → `[{ model, id, engine, port, residency, size_mb, vram_mb }]`. |
| `solovix models load <model>` | Load now, through the queue and VRAM rules (other models are evicted as needed). |
| `solovix models unload <model>` / `solovix models unload --all [--yes]` | Free VRAM; a parked model is removed from RAM. |
| `solovix models park <model>` | Move an Ollama model from VRAM to RAM. |

Actions return `{ "ok": true, "message": "…", "data": … }`.

## Engines

Manual engines live in `engines\<id>.json`; discovered engines (scanned ports) appear in `engine list` too.
Changes work with or without the daemon (without it they are written to the files).

| Command | What it does |
|---|---|
| `solovix engine list` | `[{ id, name, type, host, port, manual, enabled, online, managed_running, auto_start, models }]` |
| `solovix engine show <id>` | The engine's file. |
| `solovix engine add <id> --port N [--type T] [--host H] [--name N] [--models a,b] [--size-mb N] [--auto-start] [--cmd C] [--args A] [--cwd D] [--service S] [--startup-timeout SEC] [--restore] [--enabled]` | Add. Types: `ollama strata lmstudio llamacpp vllm openai`. |
| `solovix engine edit <id> [same options]` | Change only the given fields. |
| `solovix engine remove <id> [--yes]` | Delete the engine and its file. |
| `solovix engine enable <id>` / `solovix engine disable <id>` | Toggle. |
| `solovix engine test <id>` | Check it answers (daemon). |
| `solovix engine start <id>` / `solovix engine stop <id>` | Start with its start command / stop what Solovix started (daemon). |

## Pinned ports

A pinned port forwards everything to one engine (e.g. `8082 → 127.0.0.1:18082` for Strata).

| Command | What it does |
|---|---|
| `solovix pin list` | `[{ name, port, target, enabled, listening, error }]` |
| `solovix pin add <port> <host:port> [--name N]` | Add. |
| `solovix pin remove <port>` / `solovix pin enable <port>` / `solovix pin disable <port>` | Change. |

## Engine takeover (only when the user explicitly asks)

Moves an engine off its well-known port (`port + 10000`, e.g. `11434 → 21434`, `8082 → 18082`) while the Solovix daemon runs and listens on the old port as a pinned port, so tools talking straight to the engine still go through Solovix's queue. Stopping the daemon (`solovix stop`) or uninstalling puts the previous settings and ports back from `%APPDATA%\Solovix\takeover.json`.

**Important for agents:** Only run `takeover` or `release` when the user explicitly asks for it, because they restart running engines and interrupt in-flight requests.

| Command | What it does |
|---|---|
| `solovix takeover status` | Takeover state of all engines (`not_installed`, `direct`, `through_solovix`, `port_in_use`, `incompatible`). Same as `solovix takeover` with no arguments. |
| `solovix takeover <engine> [--yes] [--dry-run]` / `solovix takeover --all [--yes] [--dry-run]` | Preview, then move the engine to a hidden port and pin its old port (daemon required). Short names work (`oll`, `str`, `lms`, `llama`). If another program holds the default port, Solovix does not touch it and exits 5 with `error.code = "port_in_use"` plus `port`, `pid`, `process` (and `task`/`service` when applicable). |
| `solovix release <engine> [--yes] [--dry-run]` / `solovix release --all [--yes] [--dry-run]` | Restore changes recorded in `takeover.json` (manual setups created by the user are never modified). Works without the daemon too, for crash recovery. |

## Settings

| Command | What it does |
|---|---|
| `solovix config path` | Config folder and files. |
| `solovix config keys` | Every key with its kind and allowed values. |
| `solovix config show [config\|pins\|<engine-id>]` | The files' content. |
| `solovix config get [key]` | One value (or all as an object with `--json`). |
| `solovix config set <key> <value>` | Validated; a running daemon applies it at once (gateway restarts itself if host/port change). |
| `solovix config edit [config\|pins\|<engine-id>]` | Opens `$EDITOR` (else Notepad), then validates. |
| `solovix config validate` | Exit 6 and `{ ok:false, errors:[{file,message}] }` if any file is invalid. Invalid files are never overwritten; the last good version stays in use. |
| `solovix config reset [--yes]` | All settings back to defaults (engines and pins removed). |

Keys: `gateway.host gateway.port gateway.refresh_sec gateway.unload_timeout_sec gateway.unload_settle_sec
gateway.upstream_timeout_sec gateway.tag_models gateway.ignore_ports gateway.allowed_origins
gateway.auto_sync_strata_presets queue.policy queue.max_skip memory.eviction memory.safe_parking
memory.safety_margin_mb memory.unknown_size_policy memory.default_model_size_mb memory.ollama_park_keep_alive
gaming.enabled logs.retention_days logs.prompt_preview ui.language ui.theme ui.minimize_to_tray ui.start_minimized`.
Booleans accept `on/off/true/false/yes/no`; lists accept a JSON array or `a,b,c`.

### Shortcuts

| Command | Same as |
|---|---|
| `solovix policy queue [fifo\|loaded\|affinity\|smallest]` | `config get/set queue.policy` |
| `solovix policy eviction [unload\|park]` | `config get/set memory.eviction` |
| `solovix gaming on` / `solovix gaming off` / `solovix gaming status` | gaming mode (refuses all inference while on) |
| `solovix safepark on` / `solovix safepark off` / `solovix safepark status` | `memory.safe_parking` |
| `solovix origin list` / `solovix origin add <origin>` / `solovix origin remove <origin>` | `gateway.allowed_origins` (CORS) |
| `solovix ignore-port list` / `solovix ignore-port add <port>` / `solovix ignore-port remove <port>` | `gateway.ignore_ports` |
| `solovix scan` | Rescan engines now (daemon). |

Changing commands return `{ ok, key, value, changed, daemon: "running"|"offline" }`.

## Logs

| Command | What it does |
|---|---|
| `solovix logs requests [--tail N] [--follow] [--filter TEXT] [--outcome O]` | Gateway requests: time, status, outcome, model, engine, duration, client. |
| `solovix logs lifecycle [--tail N] [--follow] [--filter TEXT] [--outcome EVENT]` | Load/unload/park/engine/gateway/config events. |
| `solovix logs path` | Log folder (`requests-YYYY-MM-DD.jsonl`, `lifecycle-YYYY-MM-DD.jsonl`). |

Entries come oldest first (the newest `--tail` of them). `--outcome` matches exactly (`success`, `rejected_gaming_mode`, `blocked_memory`, `upstream_http_500`, …); `--outcome error` = every request with HTTP status ≥ 400. For lifecycle it is the event type (`model_loaded`, `gaming_mode_on`, …).
`--follow --json` prints one JSON object per line (needs the daemon). Without the daemon, logs are read from the files.

## Strata

| Command | What it does |
|---|---|
| `solovix strata list` | Strata launch presets on this PC (`preset, port, model, engine_id`). |
| `solovix strata sync` | Add/update them as engines (daemon). |
| `solovix strata <args…>` | Passed to `strata.cmd`, e.g. `solovix strata monitor`. |

## Connecting tools

Edits the tool's own settings file so it uses the gateway (`http://127.0.0.1:<port>/v1`, Anthropic tools the root URL).
Only the relevant keys change; comments and other settings stay. A backup goes to `%APPDATA%\Solovix\backups\connect\<tool>\<time>\`
before every write, and the values Solovix replaced are kept in `%APPDATA%\Solovix\connections.json`.
Tools: `vscode`, `vscode-insiders` (Copilot custom endpoint), `continue`, `claude`, `codex`, `opencode`, `aider`; short names work.
Model ids are always written with their engine tag (`<model> (<engine>)`, e.g. `gemma4:12b (ollama)`), independent of `gateway.tag_models`; VS Code and opencode get one provider per engine (`Ollama (Solovix)`, opencode keys `solovix-<engine>`).

| Command | What it does |
|---|---|
| `solovix connect` | Tools and state → `{ port, tools: [{ id, name, state, file, running, error, needs_model, can_reset }], guides }`; `state`: not_installed / not_connected / connected / other_address. |
| `solovix connect <tool> [--model M] [--yes] [--dry-run]` | Preview, then connect. `claude`, `codex`, `aider` need a model (short name resolved like `load`). Without a TTY or with `--json`: `--yes` applies, `--dry-run` only shows. |
| `solovix connect --all [--model M] [--yes]` | Every installed tool; tools that cannot be done are listed under `skipped`. |
| `solovix disconnect <tool>` / `solovix disconnect --all` `[--yes]` | Remove what Solovix added, put the previous values back. |
| `solovix connect reset <tool> [--yes]` | `claude`, `codex`, `opencode`, `aider`: remove base URL / model / provider overrides (also ones Solovix did not set); the tool goes back to its own defaults. |
| `solovix connect guide [tool]` | Steps for tools connected by hand (Cline, Roo Code, JetBrains AI, Android Studio, Open WebUI, Zed, Cursor, VSCodium). |

Result (`--json`): `{ ok, applied, results: [{ tool, action, file, changed, changes: [{ key, old, new }], backup, running }], skipped }`.
A file that cannot be parsed is never written (exit 1, `client_config`). `running: true`: restart the tool.

## Other

| Command | What it does |
|---|---|
| `solovix monitor [--interval SEC]` | Live read-only dashboard (humans; agents use `status --json`). |
| `solovix ui` | Open the desktop app if installed. |
| `solovix skill show` / `solovix skill path [--target T]` / `solovix skill install --target claude\|codex\|opencode` | This file; install it for an agent. |
| `solovix completion powershell` | Tab completion: `solovix completion powershell \| Out-String \| Invoke-Expression` |
| `solovix version` | Version. |

## Workflows

**Free the GPU before a game:** `solovix unload --all --yes && solovix gaming on` — later `solovix gaming off`.

**Use a model from a client:** `solovix start`, then `solovix models list --json` and send the chosen `id`
to `status.gateway.url` (OpenAI `/v1/chat/completions` or Ollama `/api/chat`).

**Daemon not running (exit 3):** run `solovix start`, then retry. If it fails, `solovix doctor --json`.

**Bad config (exit 6):** `solovix config validate --json` lists file + message; fix with `solovix config set` or edit the file.

## Files

```
%APPDATA%\Solovix\config.json        gateway, queue, memory, gaming, logs, ui ("$schema": "./schema/config.schema.json")
%APPDATA%\Solovix\pins.json          pinned ports
%APPDATA%\Solovix\takeover.json      active/enabled engine port takeovers and previous values to restore
%APPDATA%\Solovix\engines\<id>.json  one manual engine per file (file name = id)
%APPDATA%\Solovix\schema\            JSON schemas (editors validate and complete with them)
%APPDATA%\Solovix\logs\              request and lifecycle logs
%LOCALAPPDATA%\Solovix\run\daemon.json  pid, version, pipe, gateway URL of the running daemon
```

Hand edits are picked up live by the daemon. `SOLOVIX_DATA_DIR`, `SOLOVIX_RUN_DIR` and `SOLOVIX_PIPE` point the CLI at another config folder / daemon.
