"""Streaming voice activity detection with Silero VAD (ONNX, CPU, ~0.1 ms per 32 ms window).

Silero tells speech from music, noise and silence far better than an energy gate; an energy gate is
kept only as a fallback when the model can't be loaded. Hysteresis (onset/offset thresholds, a
minimum speech length and an adaptive hangover) turns frame probabilities into utterances.
"""
from __future__ import annotations

import os
from dataclasses import dataclass

import numpy as np

WINDOW = 512          # Silero v5/v6 at 16 kHz takes exactly 512 samples (32 ms)
RATE = 16000


def default_model_path() -> str | None:
    try:
        import faster_whisper  # type: ignore
        p = os.path.join(os.path.dirname(faster_whisper.__file__), "assets", "silero_vad_v6.onnx")
        return p if os.path.exists(p) else None
    except Exception:
        return None


class SileroModel:
    """Silero ONNX with its recurrent state kept between windows (one instance per stream)."""

    def __init__(self, path: str):
        import onnxruntime as ort  # type: ignore
        so = ort.SessionOptions()
        so.inter_op_num_threads = 1
        so.intra_op_num_threads = 1
        so.log_severity_level = 3
        self.sess = ort.InferenceSession(path, so, providers=["CPUExecutionProvider"])
        self.inputs = {i.name: i for i in self.sess.get_inputs()}
        self.reset()

    def reset(self) -> None:
        # Two exports exist: the official one (input, state[2,1,128], sr) and faster-whisper's
        # (input[.,576] = 64 context + 512, h, c). Both are handled.
        self.state = np.zeros((2, 1, 128), dtype=np.float32)
        self.h = np.zeros((1, 1, 128), dtype=np.float32)
        self.c = np.zeros((1, 1, 128), dtype=np.float32)
        self.context = np.zeros((1, 64), dtype=np.float32)

    def __call__(self, window: np.ndarray) -> float:
        x = np.concatenate([self.context, window.reshape(1, -1).astype(np.float32)], axis=1)
        self.context = x[:, -64:]
        if "h" in self.inputs:
            out, self.h, self.c = self.sess.run(None, {"input": x, "h": self.h, "c": self.c})[:3]
        else:
            feeds = {"input": x, "state": self.state, "sr": np.array(RATE, dtype=np.int64)}
            feeds = {k: v for k, v in feeds.items() if k in self.inputs}
            out, self.state = self.sess.run(None, feeds)[:2]
        return float(np.asarray(out).reshape(-1)[-1])


class EnergyModel:
    """Fallback: adaptive noise floor + 9 dB margin, returned as a pseudo-probability."""

    def __init__(self):
        self.floor = 1e-3

    def reset(self) -> None:
        self.floor = 1e-3

    def __call__(self, window: np.ndarray) -> float:
        r = float(np.sqrt(np.mean(window ** 2)) + 1e-9)
        self.floor = min(r, self.floor * 1.002 + 1e-6) if r > self.floor else 0.95 * self.floor + 0.05 * r
        return float(np.clip((20 * np.log10(r / self.floor) - 3) / 12, 0, 1))


@dataclass
class VadEvent:
    kind: str        # "start" | "end"
    sample: int      # absolute sample index in the stream


class StreamingVad:
    def __init__(self, model=None, onset: float = 0.5, offset: float = 0.35,
                 min_speech_ms: int = 160, hangover_ms: int = 380, max_hangover_ms: int = 700):
        if model is None:
            p = default_model_path()
            try:
                model = SileroModel(p) if p else EnergyModel()
            except Exception:
                model = EnergyModel()
        self.model = model
        self.kind = "silero" if isinstance(model, SileroModel) else "energy"
        self.onset, self.offset = onset, offset
        self.min_speech = min_speech_ms * RATE // 1000
        self.hangover = hangover_ms * RATE // 1000
        self.base_hangover = self.hangover
        self.max_hangover = max_hangover_ms * RATE // 1000
        self.buf = np.zeros(0, dtype=np.float32)
        self.pos = 0                   # samples consumed by the model
        self.speaking = False
        self.candidate = None          # sample where speech might be starting
        self.last_voice = 0
        self.prob = 0.0
        self.voiced_in_utt = 0

    def reset(self) -> None:
        self.model.reset()
        self.buf = np.zeros(0, dtype=np.float32)
        self.speaking, self.candidate, self.prob = False, None, 0.0

    def feed(self, x: np.ndarray) -> list[VadEvent]:
        """Feed any number of samples; returns start/end events in order."""
        events: list[VadEvent] = []
        self.buf = np.concatenate([self.buf, x.astype(np.float32)])
        while len(self.buf) >= WINDOW:
            w, self.buf = self.buf[:WINDOW], self.buf[WINDOW:]
            p = self.model(w)
            self.prob = p
            here = self.pos
            self.pos += WINDOW
            if not self.speaking:
                if p >= self.onset:
                    if self.candidate is None:
                        self.candidate = here
                    if self.pos - self.candidate >= self.min_speech:
                        self.speaking = True
                        self.last_voice = self.pos
                        self.voiced_in_utt = self.pos - self.candidate
                        # Start a little before the onset so the first phoneme isn't clipped.
                        events.append(VadEvent("start", max(0, self.candidate - 3 * WINDOW)))
                        self.candidate = None
                elif p < self.offset:
                    self.candidate = None
            else:
                if p >= self.offset:
                    self.last_voice = self.pos
                    self.voiced_in_utt += WINDOW
                elif self.pos - self.last_voice >= self.hangover:
                    self.speaking = False
                    events.append(VadEvent("end", self.last_voice + WINDOW))
        return events

    def adapt_hangover(self, words_per_second: float) -> None:
        """Slow, pausing speakers get a longer hangover so a breath doesn't split a sentence."""
        if words_per_second <= 0:
            return
        extra = 0 if words_per_second >= 2.5 else int((2.5 - words_per_second) * 0.12 * RATE)
        self.hangover = min(self.max_hangover, self.base_hangover + extra)
