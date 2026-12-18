# solovix

Local LLM router and VRAM coordinator for Windows. Puts Ollama, Strata, LM Studio, llama.cpp and vLLM behind one
OpenAI/Ollama-compatible gateway (`http://127.0.0.1:11111/v1`) and keeps one model on the GPU at a time.

This package installs the terminal part: the `solovix` command, its terminal UI and the background service.
Windows x64 only; no .NET needed.

```powershell
npm install -g solovix
solovix start
solovix status
solovix tui
```

The desktop app comes with the installer: `winget install solovix` or
[GitHub Releases](https://github.com/rusenorcun/Solovix/releases). Install Solovix one way only, so there is a
single `solovix` on PATH.

Documentation: https://github.com/rusenorcun/Solovix
