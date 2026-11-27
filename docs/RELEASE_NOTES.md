CapyTranslate — local, bidirectional speech-to-speech translation for Windows (RU ⇄ EN).

**Downloads**
- `CapyTranslate-Setup-x64.exe`: per-user installer (no admin rights).
- `CapyTranslate.exe`: the same app as a standalone executable.
- `CapyTranslate-Offline-Package.zip.NNN` + `.sha256`: every model and runtime file, for setup without internet. Put all parts next to the installer.
- `manifest.json`: the exact components (official URLs, SHA-256, sizes) setup installs.

See `INSTALL.md`. Everything runs on your PC: no accounts, no API keys, no cloud, no telemetry.

**Measured, not claimed**: latency figures in this release were measured on CPU runners and a 4-core
Linux sandbox (see `dist/reports` in the repository); the RTX 3050 numbers come from the in-app
benchmark on your machine (AI Models › Run benchmark). Known limits are listed in the README.
