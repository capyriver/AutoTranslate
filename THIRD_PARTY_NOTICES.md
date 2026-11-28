# Third-party notices

CapyTranslate is distributed under the Apache License 2.0 (see `LICENSE`). It is a modified
fork of **Cicada** by wquguru (https://github.com/wquguru/cicada, Apache-2.0); see `NOTICE`.

Nothing below is bundled inside `CapyTranslate.exe` unless marked *bundled*. The private AI runtime and
model files are installed by CapyTranslate's setup from the offline package or from the official sources
listed here, and each file is verified by SHA-256 before use.

## Bundled in CapyTranslate.exe

| Component | License | Source |
|---|---|---|
| .NET 10 runtime (self-contained) | MIT | https://github.com/dotnet/runtime |
| Geist / Geist Mono fonts (*bundled*) | SIL Open Font License 1.1 (`windows/src/Cicada/Assets/Fonts/OFL-Geist.txt`) | https://github.com/vercel/geist-font |
| CapyTranslate engine source (*bundled*) | Apache-2.0 | this repository, `engine/` |
| Two FLEURS speech samples (*bundled*, benchmark/self-test) | CC BY 4.0 | https://huggingface.co/datasets/google/fleurs |
| Upstream Cicada Core (VB-Cable constants, provider registry) | Apache-2.0 | https://github.com/wquguru/cicada |

## Installed by setup (offline package or official download)

| Component | License | Source |
|---|---|---|
| CPython 3.12 embeddable | PSF-2.0 | https://www.python.org |
| PyTorch 2.6 (CUDA 12.4 build) incl. NVIDIA CUDA runtime/cuBLAS/cuDNN redistributables | BSD-3-Clause; NVIDIA redistributable EULA | https://pytorch.org, https://pypi.nvidia.com |
| CTranslate2, faster-whisper | MIT | https://github.com/OpenNMT/CTranslate2, https://github.com/SYSTRAN/faster-whisper |
| Silero VAD v6 (ONNX, shipped inside faster-whisper) | MIT | https://github.com/snakers4/silero-vad |
| Transformers, Accelerate, huggingface_hub | Apache-2.0 | https://github.com/huggingface |
| qwen-tts | Apache-2.0 | https://github.com/QwenLM/Qwen3-TTS |
| ONNX Runtime | MIT | https://github.com/microsoft/onnxruntime |
| FastAPI, Uvicorn, websockets, python-multipart, psutil, numpy, scipy, librosa, soundfile, sentencepiece, einops | MIT / BSD / ISC / Apache-2.0 | PyPI |
| llama.cpp `llama-server` (CUDA 12.4 Windows build) and its CUDA runtime DLLs | MIT; NVIDIA redistributable EULA | https://github.com/ggml-org/llama.cpp |
| Whisper large-v3-turbo / small (CTranslate2 conversions) | MIT (OpenAI Whisper weights) | https://huggingface.co/mobiuslabsgmbh/faster-whisper-large-v3-turbo, https://huggingface.co/Systran/faster-whisper-small |
| Qwen3-4B-Instruct-2507 (GGUF Q4_K_M) | Apache-2.0 | https://huggingface.co/unsloth/Qwen3-4B-Instruct-2507-GGUF (base: Qwen/Qwen3-4B-Instruct-2507) |
| Qwen3-TTS-12Hz-0.6B-Base | Apache-2.0 | https://huggingface.co/Qwen/Qwen3-TTS-12Hz-0.6B-Base |
| Piper TTS (`piper-tts` 1.8.0, includes espeak-ng data) | GPL-3.0-or-later (installed as a separate package; Apache-2.0 code may be combined with GPLv3) | https://github.com/OHF-Voice/piper1-gpl |
| Piper voices ru_RU-denis/irina, en_US-ryan/lessac (medium) | MIT | https://huggingface.co/rhasspy/piper-voices |
| OpenVoice V2 tone-colour converter (checkpoint; model code vendored in `engine/cicada_engine/vc`, `LICENSE-OpenVoice`) | MIT © MyShell.ai | https://github.com/myshell-ai/OpenVoice, https://huggingface.co/myshell-ai/OpenVoiceV2 |
| OPUS-MT ru-en / en-ru (converted to CTranslate2 int8) | CC BY 4.0 — Helsinki-NLP, Tiedemann & Thottingal, "OPUS-MT — Building open translation services for the World", EAMT 2020 | https://huggingface.co/Helsinki-NLP |

## Not redistributed

| Component | Why | How it is installed |
|---|---|---|
| VB-Audio Virtual Cable (virtual microphone driver) | Donationware; VB-Audio does not permit redistribution | Downloaded from vb-audio.com on request, SHA-256 pinned, installed by VB-Audio's own signed setup with Windows' UAC prompt |
