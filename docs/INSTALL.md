# Installing CapyTranslate (Windows 10/11 x64)

## Requirements
- Windows 10 2004 (build 19041) or newer, x64. Windows 11 adds controllable echo cancellation.
- Recommended: NVIDIA GPU with ≥ 6 GB VRAM (tuned for RTX 3050 8 GB) and driver ≥ 528 (CUDA 12.4).
  Without an NVIDIA GPU CapyTranslate still runs (CPU recognition and translation, Windows' voice speaks).
- About 14 GB free disk space (runtime + models), 16 GB RAM recommended.

## Option A — Installer (recommended)
1. Download `CapyTranslate-Setup-x64.exe` and run it. It installs for your user only (no admin rights) into
   `%LOCALAPPDATA%\Programs\CapyTranslate` with Start-menu and desktop shortcuts.
2. CapyTranslate opens its setup wizard on first launch:
   - **Hardware**: GPU, driver and disk check.
   - **AI components**: the private Python runtime, CUDA libraries and models. If the offline
     package (below) is next to the installer or in Downloads, nothing is downloaded. Otherwise the
     wizard asks before downloading from the official sources (python.org, PyPI, pytorch.org,
     huggingface.co, github.com/ggml-org). Every file is checked against its SHA-256 first.
   - **Audio**: installs VB-Cable (the virtual microphone; VB-Audio's own signed driver, Windows
     shows one UAC prompt), and lets you pick the microphone and headphones.
   - **Your voice** (optional) and a short **benchmark** that recommends a performance mode.
3. In Discord / Zoom / Telegram / Teams / Meet / a game, choose **CABLE Output** as the microphone.
4. Press **START TRANSLATION**.

## Option B — Standalone `CapyTranslate.exe`
Put `CapyTranslate.exe` anywhere and double-click it. It behaves the same as the installed copy and keeps
everything in `%LOCALAPPDATA%\CapyTranslate`.

## Offline package
Download every `CapyTranslate-Offline-Package.zip.NNN` part plus `CapyTranslate-Offline-Package.sha256` into the
same folder as the installer (or into Downloads). The setup wizard verifies each part, unpacks the
package and installs from it: no internet is needed. After setup CapyTranslate never needs the internet.

## Silent / scripted install
```
CapyTranslate-Setup-x64.exe /S
"%LOCALAPPDATA%\Programs\CapyTranslate\CapyTranslate.exe" --provision --report provision.json
```
`--provision` uses the same verified installer code as the wizard (`--offline <dir>` to point at an
unpacked offline package, `--groups core,asr,llm,tts,mt-src,llama` to limit what is installed).

## Uninstall
Settings › Apps › CapyTranslate, or `Uninstall.exe`. The optional "Remove AI runtime, models, voice
profiles and settings" component deletes `%LOCALAPPDATA%\CapyTranslate`. VB-Cable is removed from its own
entry in Settings › Apps.

## Where things are
| Path | What |
|---|---|
| `%LOCALAPPDATA%\CapyTranslate\runtime` | private Python 3.12 and packages (not on PATH, isolated) |
| `%LOCALAPPDATA%\CapyTranslate\models` | ASR, translation and voice models |
| `%LOCALAPPDATA%\CapyTranslate\data\voices` | your voice profiles (delete anytime in Voice Studio) |
| `%LOCALAPPDATA%\CapyTranslate\logs` | timing/state logs (never transcripts or audio) |
| `%LOCALAPPDATA%\CapyTranslate\settings.json` | settings |
