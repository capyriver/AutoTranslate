# AGENTS.md (Windows)

- `src/Cicada` — **Cicada.exe**, the real-time translator (WPF in code, no XAML, no NuGet packages).
  `App.cs` (entry, single instance, Job Object, `--selftest`, `--provision`), `WindowsAudio.cs` (WASAPI),
  `MainWindow.cs` + `Pages.cs` + `SetupWizard.cs` (UI), `Theme.cs`/`Controls.cs`/`Orb.cs` (design system).
- `src/Cicada.Realtime.Core` — UI-free, builds and tests on Linux: engine host/protocol, lifecycle
  (`TranslatorController`), jitter buffer, DSP, config, provisioning, RU/EN strings.
- `src/Cicada.Core`, `src/CicadaNotes` — upstream Cicada (Apache-2.0). Core is reused (VB-Cable
  constants, providers incl. the new local provider); the tray/notes app still builds but isn't shipped.
- The engine is `../engine` (Python). Its source is zipped into Cicada.exe by `../scripts/build-app.sh`.
- Verify: `dotnet run --project tests/Cicada.Realtime.Tests` (set `CICADA_TEST_PYTHON/ENGINE/MODELS/FLEURS`
  for the real-engine tests), upstream `tests/Cicada.Tests`, and the `windows` GitHub workflow for a clean
  Windows machine. Never report a Windows behavior as verified unless that workflow (or a person) ran it.
- Every child process must be adopted by the Job Object (`IProcessGuard.Adopt`) right after it starts.
