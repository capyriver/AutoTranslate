"""Fast voice: Piper (VITS, ONNX) speaks the sentence in ~tens of ms, then OpenVoice V2's tone-colour
converter re-voices it with the speaker's timbre in one non-autoregressive pass.

Why: Qwen3-TTS generates speech autoregressively (12.5 frames/s x a 16-codebook sub-talker), which
on a laptop GPU costs seconds per phrase. Piper + conversion is a single forward pass each, so a
phrase is ready in a fraction of its own duration even on a CPU. The trade-off is voice similarity
(timbre, not full prosody cloning) — this is the ULTRA FAST voice; Qwen3-TTS remains for quality.

Models (MIT): rhasspy/piper-voices (ru_RU-denis/irina, en_US-ryan/lessac, medium);
myshell-ai/OpenVoiceV2 converter (vendored model code in cicada_engine/vc, MIT).
"""
from __future__ import annotations

import json
import os
import threading
import time

import numpy as np

from . import audio
from .tts import Voice

PIPER_VOICES = {
    # language -> (male, female) piper voice ids
    "ru": ("ru_RU-denis-medium", "ru_RU-irina-medium"),
    "en": ("en_US-ryan-medium", "en_US-lessac-medium"),
}


class _Hps(dict):
    def __getattr__(self, k):
        v = self[k]
        return _Hps(v) if isinstance(v, dict) else v


class ToneConverter:
    """OpenVoice V2 converter: speaker embedding from 22.05 kHz spectrograms, timbre transfer."""

    def __init__(self, folder: str, device: str = "cpu"):
        import torch  # type: ignore

        from .vc.mel_processing import spectrogram_torch
        from .vc.models import SynthesizerTrn
        self.torch, self.spec = torch, spectrogram_torch
        hps = _Hps(json.load(open(os.path.join(folder, "config.json"), encoding="utf-8")))
        self.hps = hps
        m = SynthesizerTrn(len(getattr(hps, "symbols", []) if "symbols" in hps else []), hps.data.filter_length // 2 + 1,
                           n_speakers=hps.data.n_speakers, **hps.model).to(device)
        ck = torch.load(os.path.join(folder, "checkpoint.pth"), map_location=device, weights_only=False)
        m.load_state_dict(ck["model"], strict=False)
        m.eval()
        self.model, self.device = m, device
        self.rate = hps.data.sampling_rate
        self.lock = threading.Lock()

    def _spec(self, x: np.ndarray):
        h = self.hps.data
        y = self.torch.from_numpy(np.clip(x, -1.0, 1.0).astype(np.float32)).to(self.device).unsqueeze(0)
        return self.spec(y, h.filter_length, h.sampling_rate, h.hop_length, h.win_length, center=False)

    def embedding(self, wav: np.ndarray, rate: int):
        x = audio.resample(wav, rate, self.rate)
        with self.lock, self.torch.inference_mode():
            s = self._spec(x)
            return self.model.ref_enc(s.transpose(1, 2)).unsqueeze(-1)

    def convert(self, wav: np.ndarray, rate: int, src_se, tgt_se, tau: float = 0.3) -> np.ndarray:
        x = audio.resample(wav, rate, self.rate)
        with self.lock, self.torch.inference_mode():
            s = self._spec(x)
            lengths = self.torch.LongTensor([s.size(-1)]).to(self.device)
            y = self.model.voice_conversion(s, lengths, sid_src=src_se, sid_tgt=tgt_se, tau=tau)[0][0, 0]
            return y.float().cpu().numpy()


class FastTTS:
    """Same interface as QwenTTS (make_voice / synthesize / save_voice / load_voice / similarity)."""
    rate = 24000
    name = "piper+openvoice"

    def __init__(self, piper_dir: str, converter_dir: str, device: str = "cpu"):
        from piper import PiperVoice  # type: ignore
        self.voices = {}
        for lang, ids in PIPER_VOICES.items():
            for vid in ids:
                path = self._find(piper_dir, vid)
                if path:
                    self.voices[vid] = PiperVoice.load(path, use_cuda=False)
        if not self.voices:
            raise FileNotFoundError("no Piper voices installed")
        self.conv = ToneConverter(converter_dir, device)
        self.device = device
        self._src_se: dict[str, object] = {}
        self.lock = threading.Lock()

    @staticmethod
    def _find(root: str, vid: str) -> str | None:
        for r, _, fs in os.walk(root):
            if vid + ".onnx" in fs:
                return os.path.join(r, vid + ".onnx")
        return None

    def _piper(self, text: str, vid: str, speed: float = 1.0) -> tuple[np.ndarray, int]:
        v = self.voices[vid]
        cfg = None
        if speed and abs(speed - 1) > 0.02:
            # Piper's own duration control: natural speech at any speed (no time-stretch artifacts).
            from piper import SynthesisConfig  # type: ignore
            base = getattr(v.config, "length_scale", 1.0) or 1.0
            cfg = SynthesisConfig(length_scale=base / speed)
        chunks = [c.audio_float_array for c in v.synthesize(text, syn_config=cfg)]
        x = np.concatenate(chunks) if chunks else np.zeros(0, np.float32)
        return x.astype(np.float32), v.config.sample_rate

    def _base_voice(self, lang: str, pitch_hz: float | None) -> str:
        male, female = PIPER_VOICES.get(lang, PIPER_VOICES["en"])
        pick = female if (pitch_hz or 0) > 165 else male
        return pick if pick in self.voices else next(v for v in self.voices if v.startswith(lang) or True)

    def _base_se(self, vid: str):
        if vid not in self._src_se:
            sample = {"ru": "Это короткая фраза для настройки голоса. Мы говорим спокойно и ясно.",
                      "en": "This is a short sentence to calibrate the voice. We speak calmly and clearly."}[vid[:2]]
            x, sr = self._piper(sample, vid)
            self._src_se[vid] = self.conv.embedding(x, sr)
        return self._src_se[vid]

    def make_voice(self, wav: np.ndarray, rate: int, transcript: str | None, voice_id: str) -> Voice:
        trimmed = audio.trim_silence(wav, rate)
        wav = trimmed if len(trimmed) >= rate else wav
        if len(wav) < int(0.5 * rate):
            raise ValueError("reference audio too short for a voice")
        se = self.conv.embedding(audio.normalize_loudness(wav, -20), rate)
        return Voice(voice_id, {"se": se, "pitch": median_pitch(wav, rate)}, "openvoice", len(wav) / rate)

    def synthesize(self, text: str, lang: str, voice: Voice | None, speed: float = 1.0, pitch: float = 0.0) -> np.ndarray:
        vid = self._base_voice(lang, (voice.prompt or {}).get("pitch") if voice else None)
        x, sr = self._piper(text, vid, speed or 1.0)
        if voice is not None and voice.prompt is not None:
            x = self.conv.convert(x, sr, self._base_se(vid), voice.prompt["se"])
            sr = self.conv.rate
        x = audio.resample(x, sr, self.rate)
        x = audio.trim_silence(x, self.rate, keep_ms=30)
        if pitch:
            x = audio.pitch_shift(x, self.rate, pitch)
        return audio.limit(audio.fade_edges(audio.normalize_loudness(x, -18), self.rate))

    def save_voice(self, voice: Voice, path: str) -> None:
        import torch  # type: ignore
        torch.save({"id": voice.id, "prompt": voice.prompt, "mode": voice.mode, "seconds": voice.seconds, "engine": self.name}, path)

    def load_voice(self, path: str) -> Voice | None:
        import torch  # type: ignore
        d = torch.load(path, map_location=self.device, weights_only=False)
        if d.get("engine") != self.name:
            return None
        return Voice(d["id"], d["prompt"], d["mode"], d["seconds"])

    def similarity(self, ref: np.ndarray, ref_rate: int, out: np.ndarray, out_rate: int) -> float:
        a = self.conv.embedding(ref, ref_rate).flatten().float().cpu().numpy()
        b = self.conv.embedding(out, out_rate).flatten().float().cpu().numpy()
        return float(np.dot(a, b) / (np.linalg.norm(a) * np.linalg.norm(b) + 1e-9))


def median_pitch(wav: np.ndarray, rate: int) -> float:
    """Rough speaker F0 (autocorrelation over voiced 40 ms frames): picks a male/female base voice."""
    x = audio.resample(wav, rate, 16000)
    win, hop = 640, 320
    f0 = []
    for i in range(0, len(x) - win, hop):
        fr = x[i:i + win] - x[i:i + win].mean()
        if np.sqrt(np.mean(fr ** 2)) < 0.01:
            continue
        ac = np.correlate(fr, fr, "full")[win - 1:]
        lo, hi = 16000 // 400, 16000 // 70
        k = lo + int(np.argmax(ac[lo:hi]))
        if ac[k] > 0.3 * ac[0]:
            f0.append(16000 / k)
    return float(np.median(f0)) if f0 else 0.0
