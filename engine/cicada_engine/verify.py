"""Checks synthesized translated speech: re-recognize it and compare with the translation text.

python -m cicada_engine.verify --models DIR --report selftest.json --audio DIR --out verify.json

Fails (exit 1) when a direction's spoken audio does not say its translation (WER > 0.4), e.g. when
speech was cut off or synthesized in the wrong language.
"""
from __future__ import annotations

import argparse
import json
import os
import sys

from . import audio, guards


def wer(ref: list[str], hyp: list[str]) -> float:
    d = list(range(len(hyp) + 1))
    for i, r in enumerate(ref, 1):
        prev, d[0] = d[0], i
        for j, h in enumerate(hyp, 1):
            cur = min(d[j] + 1, d[j - 1] + 1, prev + (r != h))
            prev, d[j] = d[j], cur
    return d[len(hyp)] / max(1, len(ref))


def main(argv=None) -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--models", required=True)
    ap.add_argument("--report", required=True)
    ap.add_argument("--audio", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--max-wer", type=float, default=0.4)
    a = ap.parse_args(argv)
    from faster_whisper import WhisperModel  # type: ignore
    name = next(n for n in ("whisper-large-v3-turbo", "whisper-medium", "whisper-small")
                if os.path.isdir(os.path.join(a.models, "asr", n)))
    model = WhisperModel(os.path.join(a.models, "asr", name), device="cpu", compute_type="int8")
    rep = json.load(open(a.report, encoding="utf-8"))
    results, ok = [], True
    for r in rep["rounds"]:
        for direction, lang, fname in (("outgoing", "en", "outgoing-en"), ("incoming", "ru", "incoming-ru")):
            p = os.path.join(a.audio, f"round{r['round']}-{fname}.wav")
            if not os.path.exists(p):
                continue
            x, sr = audio.read_wav(p)
            x = audio.resample(x, sr, 16000)
            segs, _ = model.transcribe(x, language=lang, vad_filter=True, beam_size=5, condition_on_previous_text=False)
            heard = " ".join(s.text.strip() for s in segs)
            expected = r[direction]["translation"]
            e = wer(guards.normalize_words(expected), guards.normalize_words(heard))
            good = e <= a.max_wer and guards.script_ok(heard, lang)
            ok &= good
            results.append({"round": r["round"], "direction": direction, "expected": expected, "heard": heard,
                            "wer": round(e, 3), "ok": good, "asr": name})
            print(f"round {r['round']} {direction}: wer={e:.2f} ok={good}\n  expected: {expected}\n  heard:    {heard}", flush=True)
    with open(a.out, "w", encoding="utf-8") as f:
        json.dump({"ok": ok and bool(results), "checks": results}, f, ensure_ascii=False, indent=1)
    return 0 if ok and results else 1


if __name__ == "__main__":
    sys.exit(main())
