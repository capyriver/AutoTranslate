"""Test/benchmark client: streams a WAV to /v1/stream in real time (20 ms frames) and records
events plus the synthesized audio with arrival times. Mirrors what Cicada.exe does."""
from __future__ import annotations

import asyncio
import json
import struct
import time

import numpy as np

from . import audio


async def stream_wav(url: str, token: str, x16: np.ndarray, direction: str, src: str, tgt: str,
                     mode: str = "balanced", voice: str | None = None, tail_s: float = 1.5, realtime: bool = True,
                     settle_s: float = 60.0, frame_ms: int = 20) -> dict:
    import websockets  # type: ignore
    q = f"dir={direction}&src={src}&tgt={tgt}&mode={mode}&token={token}" + (f"&voice={voice}" if voice else "")
    events, frames = [], []
    t_start = time.time()
    ws_url = url.replace("http://", "ws://", 1)
    async with websockets.connect(f"{ws_url}/v1/stream?{q}", max_size=2**22, proxy=None) as ws:
        async def reader():
            async for m in ws:
                now = time.time()
                if isinstance(m, bytes):
                    seg, seq = struct.unpack("<II", m[:8])
                    frames.append((now, seg, seq, m[8:]))
                else:
                    e = json.loads(m)
                    e["recv"] = now
                    events.append(e)

        rt = asyncio.create_task(reader())
        n = 16000 * frame_ms // 1000
        x = np.concatenate([x16, np.zeros(int(tail_s * 16000), np.float32)])
        t0 = time.time()
        for i in range(0, len(x), n):
            await ws.send(audio.float_to_pcm16(x[i:i + n]))
            if realtime:
                delay = t0 + (i + n) / 16000 - time.time()
                if delay > 0:
                    await asyncio.sleep(delay)
        sent_end = time.time()
        # Wait until every translated clause has finished speaking (or timeout).
        deadline = time.time() + settle_s
        while time.time() < deadline:
            if _settled(events):
                break
            await asyncio.sleep(0.1)
        await ws.close()
        rt.cancel()
    pcm = b"".join(f[3] for f in sorted(frames, key=lambda f: (f[1], f[2])))
    return {"events": events, "audio": audio.pcm16_to_float(pcm) if pcm else np.zeros(0, np.float32),
            "t_start": t_start, "t_send_end": sent_end, "audio_seconds": len(x16) / 16000}


def _settled(events: list[dict]) -> bool:
    """Every recognized clause got a translation (or was dropped), and every accepted translation
    finished speaking; the last utterance has ended."""
    if not any(e["type"] == "utterance_end" for e in events):
        return False
    last_vad = [e for e in events if e["type"] == "vad"]
    if last_vad and last_vad[-1].get("speaking"):
        return False
    src = {e["seg"] for e in events if e["type"] == "source"}
    tr = {e["seg"]: e for e in events if e["type"] == "translation"}
    if not src <= set(tr) | _dropped_segs(events, src, tr):
        return False
    done = {e["seg"] for e in events if e["type"] in ("audio_end", "speak_text")}
    errs = {e.get("seg") for e in events if e["type"] == "error"}
    return all(s in done or s in errs for s, e in tr.items() if e.get("ok"))


def _dropped_segs(events, src, tr):
    # Duplicate drops happen after translation (no seg); count them against untranslated segs.
    n = sum(1 for e in events if e["type"] == "dropped" and e.get("reason") == "duplicate")
    missing = sorted(src - set(tr))
    return set(missing[:n])
