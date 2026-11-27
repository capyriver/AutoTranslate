"""Speech recognition backends. faster-whisper (CTranslate2) is the default: int8/fp16 kernels,
word timestamps and per-word probabilities (needed for agreement and uncertainty marks)."""
from __future__ import annotations

import time
from dataclasses import dataclass, field

import numpy as np

from .streaming import Word


@dataclass
class AsrResult:
    words: list[Word]
    text: str
    language: str
    avg_logprob: float
    no_speech_prob: float
    seconds: float                         # compute time
    segments: list[dict] = field(default_factory=list)
    covered: int = 0                       # samples of audio this decode saw


class WhisperAsr:
    def __init__(self, model_path: str, device: str = "auto", compute_type: str = "auto", cpu_threads: int = 0,
                 beam_size: int = 1):
        from faster_whisper import WhisperModel  # type: ignore
        if device == "auto":
            device = "cuda" if _cuda_ok() else "cpu"
        if compute_type == "auto":
            compute_type = "int8_float16" if device == "cuda" else "int8"
        self.device, self.compute_type, self.beam_size = device, compute_type, beam_size
        self.model = WhisperModel(model_path, device=device, compute_type=compute_type, cpu_threads=cpu_threads)
        self.name = model_path

    def transcribe(self, audio: np.ndarray, language: str | None, prompt: str | None = None,
                   beam_size: int | None = None) -> AsrResult:
        t0 = time.perf_counter()
        segments, info = self.model.transcribe(
            audio.astype(np.float32),
            language=language,
            beam_size=beam_size or self.beam_size,
            best_of=1,
            temperature=0.0,                       # deterministic; no temperature fallback loops
            condition_on_previous_text=False,      # avoids runaway repetition
            initial_prompt=prompt,
            word_timestamps=True,
            vad_filter=False,                      # our own streaming VAD already gated it
            without_timestamps=False,
            no_speech_threshold=0.6,
            log_prob_threshold=-1.0,
            compression_ratio_threshold=2.4,
            suppress_blank=True,
        )
        words: list[Word] = []
        segs = []
        lp, ns, n = 0.0, 0.0, 0
        for s in segments:
            segs.append({"text": s.text, "start": s.start, "end": s.end, "avg_logprob": s.avg_logprob,
                         "no_speech_prob": s.no_speech_prob})
            lp += s.avg_logprob
            ns = max(ns, s.no_speech_prob) if n == 0 else min(ns, s.no_speech_prob)
            n += 1
            # A segment Whisper itself thinks is silence and is unsure of is dropped.
            if s.no_speech_prob > 0.6 and s.avg_logprob < -0.8:
                continue
            for w in (s.words or []):
                if w.word.strip():
                    words.append(Word(w.word.strip(), float(w.start), float(w.end), float(w.probability)))
        text = " ".join(w.text for w in words)
        return AsrResult(words, text, info.language, lp / n if n else -10.0, ns if n else 1.0,
                         time.perf_counter() - t0, segs)


def _cuda_ok() -> bool:
    try:
        import ctranslate2  # type: ignore
        return ctranslate2.get_cuda_device_count() > 0
    except Exception:
        return False
