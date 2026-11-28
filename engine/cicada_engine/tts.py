"""Speech synthesis with cross-language voice cloning (Qwen3-TTS-12Hz-0.6B-Base).

Voice identity comes from a *clone prompt* (speaker x-vector, plus reference codec tokens and
transcript in ICL mode). Building one costs a speaker-encoder and codec-encoder pass, so prompts are
built once and cached in memory and on disk (`VoiceBank`), never per sentence.

Streaming: the open-source qwen-tts package returns whole utterances, so synthesis streams at
phrase granularity: the first phrase of a clause is kept short (3-6 words) so its audio is ready
quickly, the rest follow while the first is playing. Codec-token budget is bounded by the text
length, so the model can't run on and babble or repeat.
"""
from __future__ import annotations

import hashlib
import os
import re
import threading
import time
from dataclasses import dataclass

import numpy as np

from . import audio

QWEN_LANG = {"ru": "Russian", "en": "English"}


@dataclass
class Voice:
    id: str
    prompt: object              # list[VoiceClonePromptItem] for Qwen3-TTS
    mode: str                   # "icl" | "xvec"
    seconds: float
    prompt_x: object = None     # x-vector-only variant (short phrases: ICL clips them)


def split_phrases(text: str, first_max_words: int = 6, max_words: int = 14) -> list[str]:
    """Split a clause into speakable phrases: a short first one for fast first audio."""
    words = text.split()
    if len(words) <= first_max_words + 2:
        return [text] if text.strip() else []
    out: list[str] = []
    cur: list[str] = []
    limit = first_max_words
    for i, w in enumerate(words):
        cur.append(w)
        boundary = bool(re.search(r"[,.;:!?—–]$", w))
        remaining = len(words) - i - 1
        if (boundary and len(cur) >= 3) or len(cur) >= limit:
            if remaining >= 3 or remaining == 0:
                out.append(" ".join(cur))
                cur = []
                limit = max_words
    if cur:
        if out and len(cur) < 3:
            out[-1] += " " + " ".join(cur)
        else:
            out.append(" ".join(cur))
    return out


class QwenTTS:
    rate = 24000

    def __init__(self, model_path: str, device: str = "auto", dtype: str = "auto", seed: int = 1234):
        import torch  # type: ignore
        from qwen_tts import Qwen3TTSModel  # type: ignore
        if device == "auto":
            device = "cuda:0" if torch.cuda.is_available() else "cpu"
        if dtype == "auto":
            # bf16 on GPUs that support it (RTX 30xx+): Qwen3-TTS's recommended dtype, no fp16 overflow.
            if device.startswith("cuda"):
                dt = torch.bfloat16 if torch.cuda.is_bf16_supported() else torch.float16
            else:
                dt = torch.float32
        else:
            dt = getattr(torch, dtype)
        kw = {"device_map": device, "dtype": dt}
        if device.startswith("cuda"):
            try:
                import flash_attn  # type: ignore  # noqa: F401
                kw["attn_implementation"] = "flash_attention_2"
            except Exception:
                kw["attn_implementation"] = "sdpa"
        self.torch = torch
        self.device = device
        self.model = Qwen3TTSModel.from_pretrained(model_path, **kw)
        self.lock = threading.Lock()
        self.seed = seed
        self.name = "qwen3-tts-0.6b"
        if not device.startswith("cuda"):
            torch.set_num_threads(max(1, (os.cpu_count() or 4) - 1))

    def make_voice(self, wav: np.ndarray, rate: int, transcript: str | None, voice_id: str) -> Voice:
        trimmed = audio.trim_silence(wav, rate)
        wav = trimmed if len(trimmed) >= rate else wav
        if len(wav) < int(0.5 * rate):
            raise ValueError("reference audio too short for a voice")
        wav = audio.normalize_loudness(wav, -20)
        mode = "icl" if transcript else "xvec"
        with self.lock, self.torch.inference_mode():
            prompt = self.model.create_voice_clone_prompt(
                ref_audio=(wav.astype(np.float32), rate), ref_text=transcript or None,
                x_vector_only_mode=(mode == "xvec"))
        return Voice(voice_id, prompt, mode, len(wav) / rate, self._xvec_variant(prompt))

    @staticmethod
    def _xvec_variant(prompt):
        try:
            from qwen_tts.inference.qwen3_tts_model import VoiceClonePromptItem  # type: ignore
            return [VoiceClonePromptItem(ref_code=None, ref_spk_embedding=it.ref_spk_embedding, x_vector_only_mode=True,
                                         icl_mode=False, ref_text=None) for it in prompt]
        except Exception:
            return None

    def synthesize(self, text: str, lang: str, voice: Voice | None, speed: float = 1.0,
                   pitch: float = 0.0) -> np.ndarray:
        if voice is None:
            raise ValueError("Qwen3-TTS Base needs a voice prompt")
        n_words = max(1, len(text.split()))
        # 12.5 codec frames a second; ~2.5 words a second spoken, generous x2 margin.
        budget = int(12.5 * (n_words / 2.5 * 2 + 1.5))
        prompt = voice.prompt_x if (voice.mode == "icl" and n_words < 4 and voice.prompt_x) else voice.prompt
        last: Exception | None = None
        for attempt in range(3):
            try:
                with self.lock, self.torch.inference_mode():
                    self.torch.manual_seed(self.seed + attempt)
                    wavs, sr = self.model.generate_voice_clone(
                        text=text, language=QWEN_LANG.get(lang, "Auto"), voice_clone_prompt=prompt,
                        max_new_tokens=budget, do_sample=True, temperature=0.7 + 0.1 * attempt, top_k=30, top_p=0.95,
                        subtalker_temperature=0.7, subtalker_top_k=30, repetition_penalty=1.1)
                if len(wavs[0]) >= 0.15 * sr:
                    break
                last = RuntimeError("synthesized audio too short")
            except RuntimeError as e:   # e.g. decoder kernel larger than a too-short code sequence
                if "out of memory" in str(e).lower():
                    raise
                last = e
        else:
            raise RuntimeError(f"synthesis failed after retries: {last}")
        x = np.asarray(wavs[0], dtype=np.float32)
        if sr != self.rate:
            x = audio.resample(x, sr, self.rate)
        x = audio.trim_silence(x, self.rate, keep_ms=30)
        if speed and abs(speed - 1) > 0.02:
            x = audio.time_stretch(x, self.rate, speed)
        if pitch:
            x = audio.pitch_shift(x, self.rate, pitch)
        return audio.limit(audio.fade_edges(audio.normalize_loudness(x, -18), self.rate))

    def embedding(self, wav: np.ndarray, rate: int) -> np.ndarray:
        """The model's own speaker x-vector (ECAPA-style encoder) for similarity checks."""
        sr = self.model.model.speaker_encoder_sample_rate
        x = audio.resample(wav.astype(np.float32), rate, sr)
        with self.lock, self.torch.inference_mode():
            e = self.model.model.extract_speaker_embedding(audio=x, sr=sr)
        return np.asarray(e.float().cpu() if hasattr(e, "cpu") else e, dtype=np.float32).reshape(-1)

    def similarity(self, ref: np.ndarray, ref_rate: int, out: np.ndarray, out_rate: int) -> float:
        a, b = self.embedding(ref, ref_rate), self.embedding(out, out_rate)
        return float(np.dot(a, b) / (np.linalg.norm(a) * np.linalg.norm(b) + 1e-9))

    def save_voice(self, voice: Voice, path: str) -> None:
        self.torch.save({"id": voice.id, "prompt": voice.prompt, "mode": voice.mode, "seconds": voice.seconds,
                         "engine": self.name}, path)

    def load_voice(self, path: str) -> Voice | None:
        d = self.torch.load(path, map_location=self.device, weights_only=False)
        if d.get("engine", self.name) != self.name:
            return None   # made by another synthesizer: VoiceBank rebuilds it from the reference
        return Voice(d["id"], d["prompt"], d["mode"], d["seconds"], self._xvec_variant(d["prompt"]))


class SilentFallbackTTS:
    """No neural TTS available: tells the client to speak with the Windows voice instead."""
    rate = 24000
    name = "system"

    def make_voice(self, wav, rate, transcript, voice_id):
        return Voice(voice_id, None, "none", len(wav) / rate)

    def synthesize(self, text, lang, voice, speed=1.0, pitch=0.0):
        return None


class VoiceBank:
    """Voice prompts by id, cached in memory and on disk (`<dir>/<id>.pt`)."""

    def __init__(self, tts, folder: str):
        self.tts, self.folder = tts, folder
        os.makedirs(folder, exist_ok=True)
        self.voices: dict[str, Voice] = {}
        self.lock = threading.Lock()

    def _path(self, voice_id: str, ext: str) -> str:
        return os.path.join(self.folder, f"{safe_id(voice_id)}{ext}")

    def get(self, voice_id: str) -> Voice | None:
        with self.lock:
            if voice_id in self.voices:
                return self.voices[voice_id]
        p = self._path(voice_id, ".pt")
        v = None
        if os.path.exists(p) and hasattr(self.tts, "load_voice"):
            try:
                v = self.tts.load_voice(p)
            except Exception:  # noqa: BLE001 - unreadable or from another engine version
                v = None
        if v is None and os.path.exists(self._path(voice_id, ".wav")) and hasattr(self.tts, "make_voice"):
            # The profile was made for another synthesizer (e.g. Qwen3-TTS vs the fast voice):
            # rebuild it from the consented reference recording kept next to it.
            from . import audio as _audio
            wav, sr = _audio.read_wav(self._path(voice_id, ".wav"))
            tp = self._path(voice_id, ".txt")
            transcript = open(tp, encoding="utf-8").read().strip() if os.path.exists(tp) else None
            v = self.create(voice_id, wav, sr, transcript, persist=True)
        if v is not None:
            with self.lock:
                self.voices[voice_id] = v
        return v

    def create(self, voice_id: str, wav: np.ndarray, rate: int, transcript: str | None, persist: bool = True,
               keep_reference: bool = False) -> Voice:
        t0 = time.perf_counter()
        v = self.tts.make_voice(wav, rate, transcript, voice_id)
        with self.lock:
            self.voices[voice_id] = v
        if persist and hasattr(self.tts, "save_voice") and v.prompt is not None:
            self.tts.save_voice(v, self._path(voice_id, ".pt"))
        if keep_reference:
            from . import audio as _audio
            with open(self._path(voice_id, ".wav"), "wb") as f:
                f.write(_audio.wav_bytes(wav, rate))
            if transcript:
                with open(self._path(voice_id, ".txt"), "w", encoding="utf-8") as f:
                    f.write(transcript)
        v.build_seconds = time.perf_counter() - t0  # type: ignore[attr-defined]
        return v

    def delete(self, voice_id: str) -> bool:
        with self.lock:
            self.voices.pop(voice_id, None)
        found = False
        for ext in (".pt", ".wav", ".txt"):
            p = self._path(voice_id, ext)
            if os.path.exists(p):
                os.remove(p)
                found = True
        return found

    def delete_all(self) -> int:
        n = 0
        with self.lock:
            self.voices.clear()
        for f in os.listdir(self.folder):
            if f.endswith((".pt", ".wav", ".txt")):
                os.remove(os.path.join(self.folder, f))
                n += 1
        return n


def safe_id(s: str) -> str:
    clean = re.sub(r"[^A-Za-z0-9_-]", "_", s)[:48]
    return clean if clean == s else clean + "-" + hashlib.sha1(s.encode()).hexdigest()[:8]
