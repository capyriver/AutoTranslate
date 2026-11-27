<p align="center"><img src="docs/brand/capytranslate-512.png" width="160" alt="CapyTranslate"></p>

# CapyTranslate — local real-time voice translator for Windows

Two people, two languages, one button. You speak Russian; the other side hears English **in your
cloned voice**. They speak English; you hear Russian **in theirs**. Both directions at once, fully on
your PC: no cloud, no API keys, no accounts, no usage limits, no telemetry.

Works with any Windows voice app (Discord, Telegram, Zoom, Google Meet, Teams, browser calls,
Roblox and other games). The other side installs nothing. Your translated voice reaches the call
through a virtual microphone (VB-Cable).

This is a fork of [wquguru/cicada](https://github.com/wquguru/cicada) (Apache-2.0). Upstream's
Windows tray/notes app is kept as `windows/src/CicadaNotes`, and its UI-free core is reused. The
dependency on the paid Ling cloud API is replaced by a local inference engine.

## How it works

```
 Microphone ──WASAPI (communications DSP: AEC/NS)──┐                      ┌── CABLE Input ─▶ call app's mic
  10 ms frames, AGC                                ▼                      │   (your cloned voice, English)
                                        ┌──────────────────────────┐      │
                                        │  cicada_engine (local)   │──────┤
                                        │ Silero VAD               │      │
 Call app audio ──process loopback──────▶ faster-whisper (streaming│      └── Headphones
  (never CapyTranslate's own output)           │  LocalAgreement-2)       │          (their cloned voice, Russian)
                                        │ clause MT: Qwen3-4B /    │
                                        │  opus-mt (per direction) │
                                        │ Qwen3-TTS voice cloning  │
                                        └──────────────────────────┘
                                         127.0.0.1 only · per-launch token
```

- **`CapyTranslate.exe`** (.NET 10 WPF, UI in code, self-contained single file). It handles the audio
  engine (WASAPI capture/render, process loopback, per-app session volume, jitter buffers,
  limiter, crossfades), the one-button lifecycle, the UI and setup. Every child process runs in a
  **Job Object with kill-on-close**: closing, crashing or killing CapyTranslate ends the engine and
  `llama-server` too.
- **`cicada_engine`** (Python, private embedded runtime). It runs two independent streaming
  pipelines that share three scheduling lanes (ASR / MT / TTS), so recognition of the next clause
  overlaps translation and synthesis of the previous one.
  - **Streaming ASR.** The growing utterance is re-decoded about every 0.3–0.7 s. Words are
    committed when two passes agree. Committed words are cut into clauses at sentence and
    punctuation boundaries, and at connectives when the translator has context. Only committed
    text is translated or spoken. Unstable text is shown grey.
  - **Translation guards.** Speech is wrapped as data ("translate, never answer"), at temperature 0
    with no reasoning mode. Replies are rejected if they add phrases, are much too long, come back
    in the wrong language, or lose a number. A rejected reply falls back to the other model, and is
    never spoken unverified.
  - **Noise guards.** Whisper's subtitle hallucinations, music, noise and repetition loops are
    dropped. A feedback guard drops any recognized text that matches something CapyTranslate itself just
    synthesized.
  - **Voices.** Your Voice Studio profile, or an automatic clone built from your first sentences.
    The remote speaker is cloned from their own speech. Clone prompts are cached, never rebuilt per
    sentence.
  - **No growing delay.** When playback backlog grows, speech speeds up (×1.12 / ×1.2) and partial
    decodes thin out. Nothing is dropped.
- OpenAI-compatible endpoints (`/v1/chat/completions`, `/v1/audio/transcriptions`,
  `/v1/audio/speech`) plus `/v1/stream` (WebSocket), `/v1/metrics`, `/v1/voices`. The upstream
  provider registry gets a local provider (`Cicada.Core/AIProviders.cs`).

## Model choice — measured
Measured on FLEURS RU/EN (30 sentences per language for ASR and MT, 6 for TTS), on the 4-core
x86-64 sandbox CPU this project was built on. Full data: `dist/reports/benchmark-cpu.json`.

| Task | Candidate | Quality | Speed (CPU) | Decision |
|---|---|---|---|---|
| ASR ru | Whisper large-v3-turbo | **WER 5.7%** | RTF 0.70 | GPU default |
| ASR ru | Whisper medium | WER 7.8% | RTF 0.53 | fallback |
| ASR ru | Whisper small | WER 12.8% | RTF 0.23 | CPU-only machines |
| ASR en | turbo / medium / small | WER 6.6% / 6.1% / 6.2% | | |
| MT ru→en | **Qwen3-4B-Instruct Q4_K_M** | **chrF++ 58.2**, BLEU 30.1 | 5.3 s | ru→en primary |
| MT ru→en | opus-mt (CT2 int8) | chrF++ 56.0 | **0.38 s** | ULTRA FAST, fallback |
| MT en→ru | **opus-mt** | **chrF++ 51.8**, BLEU 27.0 | **0.43 s** | en→ru primary |
| MT en→ru | Qwen3-4B | chrF++ 47.1 (more paraphrase) | 7.2 s | en→ru fallback |
| MT | Qwen2.5-3B | 42.3 en→ru; emitted Chinese tokens, mixed scripts, answered a question | | **rejected** |
| TTS | Qwen3-TTS-0.6B, x-vector clone | speaker similarity **0.948**, re-recognized WER 2.1% | RTF 5.8 (CPU) | default |
| TTS | Qwen3-TTS-0.6B, ICL clone | similarity 0.946, WER 9.4% | RTF 6.8 (CPU) | not default (clips short phrases) |

Speaker similarity is the cosine of Qwen3-TTS's own speaker-encoder x-vectors (reference speech vs
cross-language synthesized speech), so it is optimistic compared with an independent verifier.

## Latency — what is actually measured
- **On CPU (sandbox, 4 cores), end to end, streamed in real time:** speech end → first translated
  audio, median **21.7 s**, P95 28.3 s, P99 29.0 s per utterance (n = 8, both directions). This is
  dominated by neural voice cloning at about 6× slower than real time. Speech end → translated text
  (Windows-voice path) is a few seconds on the same CPU
  (`dist/reports/benchmark-cpu-windows-voice-path.json`). **This is why CapyTranslate uses the Windows
  voice when there is no NVIDIA GPU.**
- **On the RTX 3050 8 GB target: not measured.** No GPU was available while building. The
  < 500 ms / < 1 s goals are targets, not claims. To measure your own PC, use AI Models › Run
  benchmark; the Performance page then shows live median / P95 / P99 during calls. Every figure
  shown in the app is a measurement; "—" means no data yet.

## VRAM plan (RTX 3050 8 GB, BALANCED)
| Model | Approx. VRAM | Note |
|---|---|---|
| Whisper large-v3-turbo int8_float16 | ~1.1 GB | |
| Qwen3-4B Q4_K_M, 2k context | ~3.0 GB | llama-server, CUDA |
| Qwen3-TTS 0.6B fp16 | ~2.3 GB | |
| opus-mt int8 | ~0.2 GB | |
| CUDA contexts | ~0.5 GB | |
| **Total** | **≈ 7.1 GB** | within the 90 % budget |

These per-model figures are planning estimates (`hw.VRAM_MB`), not measurements on a 3050. A
planner checks the budget before loading. On CUDA out-of-memory it degrades step by step:
Qwen2.5-3B, then no LLM, then Whisper medium, then TTS on CPU, then the Windows voice. ULTRA FAST
skips the LLM.

## Build
```bash
# Linux or Windows (Git Bash). Needs .NET 10 SDK, NSIS (makensis), Python 3.
./scripts/build-app.sh                       # dist/out/CapyTranslate.exe, dist/out/CapyTranslate-Setup-x64.exe
python packaging/build_package.py --out dist/pkg [--offline --split --opus-ct2 DIR]   # on Windows
```
The `windows` GitHub Actions workflow builds everything and tests it on a clean `windows-latest`
runner. A commit containing `[release]` also builds the offline package and publishes a release.

## Tests
```bash
cd engine && pytest -q tests                                   # 28 unit tests: guards, agreement, scheduler, pipeline
CICADA_TEST_MODELS=... CICADA_TEST_FLEURS=... pytest -q tests/test_e2e.py   # 7 tests with real models
cd windows && dotnet run --project tests/Cicada.Realtime.Tests  # 16 C# tests (+3 with a real engine)
cd windows && dotnet run --project tests/Cicada.Tests           # upstream's 221 tests
```
Reports are in `dist/reports/`.

## Status: verified vs. not verified
**Verified here (Linux sandbox, CPU, real models).**
- Both directions run START → recognized → translated → spoken in cloned voices → STOP, three
  times in a row. The C# controller drives the real engine, and the engine process is gone after
  each STOP.
- Silence, music and noise produce no speech.
- Prompt-injection text gets translated, not obeyed.
- Engine shutdown and parent-death cleanup work.
- `CapyTranslate.exe` and `CapyTranslate-Setup-x64.exe` build.

**Verified on a clean Windows runner** (GitHub Actions `windows-latest`, Windows Server 2025, no GPU;
run #14, reports and screenshots in `dist/reports/windows-ci/`):
- 17 + 221 unit tests pass.
- The pinned manifest builds: 136 components, each with an official URL and SHA-256.
- `CapyTranslate.exe` and `CapyTranslate-Setup-x64.exe` build. Silent per-user install and uninstall work.
- `CapyTranslate.exe --provision` installs 128 components with SHA-256 checks. pip runs offline, and the
  OPUS-MT models are converted locally.
- **Both directions, real engine, 2× START/STOP:**
  - RU→EN: "After that, he was moved to Adenbrook Hospital in Kembreng." This is the CPU recognizer
    mishearing "Кембридже".
  - EN→RU: «Термин «жучок» используется энтомологами в формальном смысле для этой группы насекомых.»
  - The synthesized speech was re-recognized: WER 0.0 for Russian, 0.1–0.2 for English.
  - The engine process is gone 5–13 ms after STOP.
- Force-killing `CapyTranslate.exe` leaves no child processes, via the Job Object.
- Screenshots of all 7 pages, the setup wizard and the CPU/GPU installer render.

**Not verified (no hardware available).**
- RTX 3050 latency and VRAM.
- A live Discord/Zoom/Telegram call.
- A real microphone with acoustic echo cancellation through speakers.
- The VB-Cable driver install on a physical PC.
- Thermal behavior.

## Privacy
All processing is local. The engine binds 127.0.0.1 with a random per-launch token. Recordings and
transcripts are not stored unless you enable it. Voice profiles live in
`%LOCALAPPDATA%\CapyTranslate\data\voices` and can be deleted in one click. Logs contain timings and states,
never what was said.

## Licenses
Apache-2.0 (see `LICENSE`, `NOTICE`). Models and runtime components keep their own licenses: see
`THIRD_PARTY_NOTICES.md`.
