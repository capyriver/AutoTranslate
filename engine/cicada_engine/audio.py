"""Small DSP helpers: PCM conversion, resampling, loudness, limiter, crossfades, WAV I/O."""
from __future__ import annotations

import io
import math
import struct
import wave

import numpy as np

RATE = 16000  # everything the engine hears is 16 kHz mono


def pcm16_to_float(b: bytes) -> np.ndarray:
    return np.frombuffer(b, dtype="<i2").astype(np.float32) / 32768.0


def float_to_pcm16(x: np.ndarray) -> bytes:
    return (np.clip(x, -1.0, 1.0) * 32767.0).astype("<i2").tobytes()


def resample(x: np.ndarray, src: int, dst: int) -> np.ndarray:
    """Band-limited resampling by polyphase-free FFT method; fine for speech chunks."""
    if src == dst or len(x) == 0:
        return x.astype(np.float32)
    n = int(round(len(x) * dst / src))
    try:
        from scipy.signal import resample_poly  # type: ignore
        g = math.gcd(src, dst)
        return resample_poly(x, dst // g, src // g).astype(np.float32)
    except Exception:
        # Linear interpolation fallback (only used without scipy).
        t = np.linspace(0, len(x) - 1, n)
        return np.interp(t, np.arange(len(x)), x).astype(np.float32)


def rms(x: np.ndarray) -> float:
    return float(np.sqrt(np.mean(np.square(x)))) if len(x) else 0.0


def dbfs(x: np.ndarray) -> float:
    r = rms(x)
    return 20 * math.log10(r) if r > 1e-9 else -120.0


def normalize_loudness(x: np.ndarray, target_dbfs: float = -20.0, max_gain_db: float = 18.0) -> np.ndarray:
    """Gentle AGC for one utterance: bring speech toward target level, never more than max gain."""
    cur = dbfs(x)
    if cur <= -90:
        return x
    gain_db = max(-12.0, min(max_gain_db, target_dbfs - cur))
    return x * (10 ** (gain_db / 20))


def limit(x: np.ndarray, ceiling: float = 0.89) -> np.ndarray:
    """Soft limiter: no hard clipping, transparent below the knee."""
    knee = ceiling * 0.8
    y = x.copy()
    over = np.abs(y) > knee
    if np.any(over):
        s = np.sign(y[over])
        a = np.abs(y[over]) - knee
        y[over] = s * (knee + (ceiling - knee) * np.tanh(a / (ceiling - knee)))
    return y


def fade_edges(x: np.ndarray, rate: int, ms: float = 5.0) -> np.ndarray:
    """Short raised-cosine fades so consecutive fragments join without clicks."""
    n = min(len(x) // 2, int(rate * ms / 1000))
    if n <= 0:
        return x
    w = 0.5 - 0.5 * np.cos(np.linspace(0, np.pi, n, dtype=np.float32))
    y = x.copy()
    y[:n] *= w
    y[-n:] *= w[::-1]
    return y


def trim_silence(x: np.ndarray, rate: int, threshold_db: float | None = None, keep_ms: float = 40.0) -> np.ndarray:
    """Drop leading/trailing silence. The threshold is relative to the clip's loudest 10 ms
    (35 dB below it, floor -65 dBFS), so quiet recordings aren't trimmed away entirely."""
    if len(x) == 0:
        return x
    win = max(1, int(rate * 0.01))
    frames = len(x) // win
    if frames == 0:
        return x
    lv = np.array([dbfs(x[i * win:(i + 1) * win]) for i in range(frames)])
    if threshold_db is None:
        threshold_db = max(-65.0, float(lv.max()) - 35.0)
    voiced = np.where(lv > threshold_db)[0]
    if len(voiced) == 0:
        return x[:0]
    keep = int(rate * keep_ms / 1000)
    a = max(0, voiced[0] * win - keep)
    b = min(len(x), (voiced[-1] + 1) * win + keep)
    return x[a:b]


def time_stretch(x: np.ndarray, rate: int, factor: float) -> np.ndarray:
    """Speed speech up (factor > 1) or down without changing pitch (WSOLA-lite overlap-add)."""
    if abs(factor - 1.0) < 0.02 or len(x) < rate // 10:
        return x
    frame = int(rate * 0.03)
    hop_out = frame // 2
    hop_in = int(hop_out * factor)
    win = np.hanning(frame).astype(np.float32)
    n_frames = max(1, (len(x) - frame) // hop_in)
    out = np.zeros(n_frames * hop_out + frame, dtype=np.float32)
    norm = np.zeros_like(out)
    search = hop_out // 2
    prev = None
    for i in range(n_frames):
        pos = i * hop_in
        if prev is not None and pos > search and pos + frame + search < len(x):
            # Align to the previous output tail to avoid phasiness.
            best, best_c = 0, -1e9
            target = prev
            for d in range(-search, search + 1, 4):
                seg = x[pos + d: pos + d + hop_out]
                if len(seg) < hop_out:
                    continue
                c = float(np.dot(seg, target))
                if c > best_c:
                    best, best_c = d, c
            pos += best
        seg = x[pos:pos + frame]
        if len(seg) < frame:
            break
        o = i * hop_out
        out[o:o + frame] += seg * win
        norm[o:o + frame] += win
        prev = x[pos + hop_out: pos + hop_out + hop_out] if pos + 2 * hop_out <= len(x) else None
    norm[norm < 1e-3] = 1.0
    return (out / norm)[: int(len(x) / factor)]


def pitch_shift(x: np.ndarray, rate: int, semitones: float) -> np.ndarray:
    """Shift pitch by resampling + time-stretch back to the original duration."""
    if abs(semitones) < 0.05:
        return x
    f = 2 ** (semitones / 12)
    y = resample(x, int(rate * f), rate)  # now shorter/longer and pitched
    return time_stretch(y, rate, len(y) / max(1, len(x)))


def wav_bytes(x: np.ndarray, rate: int) -> bytes:
    buf = io.BytesIO()
    with wave.open(buf, "wb") as w:
        w.setnchannels(1)
        w.setsampwidth(2)
        w.setframerate(rate)
        w.writeframes(float_to_pcm16(x))
    return buf.getvalue()


def read_wav(data: bytes | str) -> tuple[np.ndarray, int]:
    """Any PCM WAV (8/16/24/32-bit int or float, any channels) to mono float32."""
    if isinstance(data, str):
        with open(data, "rb") as f:
            data = f.read()
    try:
        import soundfile as sf  # type: ignore
        x, sr = sf.read(io.BytesIO(data), dtype="float32", always_2d=True)
        return x.mean(axis=1).astype(np.float32), int(sr)
    except Exception:
        with wave.open(io.BytesIO(data)) as w:
            ch, width, sr, n = w.getnchannels(), w.getsampwidth(), w.getframerate(), w.getnframes()
            raw = w.readframes(n)
        if width == 2:
            x = np.frombuffer(raw, "<i2").astype(np.float32) / 32768
        elif width == 4:
            x = np.frombuffer(raw, "<i4").astype(np.float32) / 2**31
        elif width == 1:
            x = (np.frombuffer(raw, np.uint8).astype(np.float32) - 128) / 128
        else:
            raise ValueError("unsupported WAV sample width")
        return x.reshape(-1, ch).mean(axis=1), sr


def speech_rate(words: int, seconds: float) -> float:
    """Words per second of the speaker, used to match the synthesized pace."""
    return words / seconds if seconds > 0.3 else 0.0


def pack_audio_frame(seg: int, seq: int, pcm: bytes) -> bytes:
    """Binary websocket frame: u32 segment id, u32 sequence number, int16 PCM."""
    return struct.pack("<II", seg, seq) + pcm
