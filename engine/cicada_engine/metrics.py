"""Real latency measurements (no estimates): rolling windows with median / P95 / P99."""
from __future__ import annotations

import threading
from collections import deque


def percentile(values: list[float], p: float) -> float | None:
    if not values:
        return None
    v = sorted(values)
    k = (len(v) - 1) * p / 100
    f = int(k)
    c = min(f + 1, len(v) - 1)
    return v[f] + (v[c] - v[f]) * (k - f)


class Metrics:
    KEYS = ("asr", "asr_partial", "mt", "tts_first", "tts", "e2e_first_audio", "e2e_clause_end", "voice_build")

    def __init__(self, window: int = 500):
        self.lock = threading.Lock()
        self.series: dict[str, deque] = {}
        self.counters: dict[str, int] = {}
        self.window = window

    def add(self, key: str, seconds: float, direction: str | None = None) -> None:
        with self.lock:
            for k in ([key, f"{direction}.{key}"] if direction else [key]):
                self.series.setdefault(k, deque(maxlen=self.window)).append(seconds)

    def count(self, key: str, n: int = 1) -> None:
        with self.lock:
            self.counters[key] = self.counters.get(key, 0) + n

    def summary(self) -> dict:
        with self.lock:
            out = {}
            for k, d in self.series.items():
                v = list(d)
                out[k] = {
                    "n": len(v),
                    "median_ms": _ms(percentile(v, 50)),
                    "p95_ms": _ms(percentile(v, 95)),
                    "p99_ms": _ms(percentile(v, 99)),
                    "last_ms": _ms(v[-1]) if v else None,
                }
            return {"latency": out, "counters": dict(self.counters)}

    def reset(self) -> None:
        with self.lock:
            self.series.clear()
            self.counters.clear()


def _ms(s: float | None) -> float | None:
    return None if s is None else round(s * 1000, 1)
