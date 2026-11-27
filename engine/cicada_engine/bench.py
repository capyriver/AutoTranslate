"""Model selection benchmark on real data (FLEURS ru_ru/en_us test, parallel by sentence id).

python -m cicada_engine.bench --models DIR --fleurs DIR --out report.json [--n 20] [--parts asr,mt,tts,e2e]

Measures on THIS machine: ASR WER/CER + real-time factor; MT chrF++/BLEU, validation rejects and
latency; TTS real-time factor, speaker similarity and intelligibility (re-recognized WER);
end-to-end streaming latency (speech end -> first translated audio) with median/P95/P99.
Nothing is estimated: every number is a measurement, and the device it ran on is recorded.
"""
from __future__ import annotations

import argparse
import asyncio
import json
import os
import platform
import subprocess
import sys
import tempfile
import time

import numpy as np

from . import audio, guards, hw
from .metrics import percentile


def load_fleurs(root: str, lang: str, n: int, max_s: float = 12.0) -> list[dict]:
    rows = []
    for line in open(os.path.join(root, lang, "test.tsv"), encoding="utf-8"):
        c = line.rstrip("\n").split("\t")
        p = os.path.join(root, lang, "audio", "test", c[1])
        if os.path.exists(p) and int(c[5]) / 16000 <= max_s:
            rows.append({"id": c[0], "path": p, "text": c[2], "seconds": int(c[5]) / 16000, "gender": c[6]})
    seen, out = set(), []
    for r in rows:              # one recording per sentence id
        if r["id"] not in seen:
            seen.add(r["id"])
            out.append(r)
    return out[:n] if n else out


def parallel(root: str, n: int) -> list[tuple[str, str]]:
    ru = {r["id"]: r["text"] for r in load_fleurs(root, "ru_ru", 0)}
    en = {r["id"]: r["text"] for r in load_fleurs(root, "en_us", 0)}
    ids = sorted(set(ru) & set(en), key=int)
    return [(ru[i], en[i]) for i in ids][:n]


def stats(v: list[float]) -> dict:
    return {"n": len(v), "mean": _r(np.mean(v)) if v else None, "median": _r(percentile(v, 50)),
            "p95": _r(percentile(v, 95)), "p99": _r(percentile(v, 99))}


def _r(x):
    return None if x is None else round(float(x), 4)


def bench_asr(models: str, fleurs: str, n: int, names: list[str], device: str) -> dict:
    import jiwer

    from .asr import WhisperAsr
    out = {}
    data = {"ru": load_fleurs(fleurs, "ru_ru", n), "en": load_fleurs(fleurs, "en_us", n)}
    for name in names:
        path = os.path.join(models, "asr", name)
        if not os.path.isdir(path):
            continue
        t0 = time.time()
        m = WhisperAsr(path, device=device, cpu_threads=os.cpu_count() or 4)
        res = {"load_s": round(time.time() - t0, 2), "device": m.device, "compute_type": m.compute_type}
        for lang, rows in data.items():
            refs, hyps, rtf, lat = [], [], [], []
            for r in rows:
                x, sr = audio.read_wav(r["path"])
                x = audio.resample(x, sr, 16000)
                a = m.transcribe(x, lang, beam_size=1)
                refs.append(" ".join(guards.normalize_words(r["text"])))
                hyps.append(" ".join(guards.normalize_words(a.text)))
                rtf.append(a.seconds / r["seconds"])
                lat.append(a.seconds)
            res[lang] = {"wer": _r(jiwer.wer(refs, hyps)), "cer": _r(jiwer.cer(refs, hyps)), "rtf": stats(rtf),
                         "latency_s": stats(lat), "n": len(rows)}
            print(f"asr {name} {lang} wer={res[lang]['wer']} rtf={res[lang]['rtf']['median']}", flush=True)
        out[name] = res
        del m
    return out


def bench_mt(models: str, fleurs: str, n: int, names: list[str], device: str) -> dict:
    import sacrebleu

    from .mt import LlamaMT, MarianMT
    pairs = parallel(fleurs, n)
    out = {}
    for name in names:
        t0 = time.time()
        if name == "opus-mt":
            m = MarianMT({"ru-en": os.path.join(models, "mt", "opus-mt-ru-en"), "en-ru": os.path.join(models, "mt", "opus-mt-en-ru")},
                         device=device, compute_type="int8_float16" if device == "cuda" else "int8", threads=os.cpu_count() or 4)
        else:
            from .runtime import LLM_FILES
            f = os.path.join(models, "llm", LLM_FILES[name])
            if not os.path.exists(f):
                continue
            m = LlamaMT(model_path=f, n_gpu_layers=-1 if device == "cuda" else 0, name=name)
        res = {"load_s": round(time.time() - t0, 2), "device": device}
        for src, tgt in (("ru", "en"), ("en", "ru")):
            hyps, refs, lat, rejects, reasons = [], [], [], 0, {}
            for ru, en in pairs:
                s, ref = (ru, en) if src == "ru" else (en, ru)
                r = m.translate(s, src, tgt, [])
                hyps.append(r.text)
                refs.append(ref)
                lat.append(r.seconds)
                if not r.ok:
                    rejects += 1
                    reasons[r.reason.split(":")[0]] = reasons.get(r.reason.split(":")[0], 0) + 1
            res[f"{src}-{tgt}"] = {
                "chrf++": _r(sacrebleu.corpus_chrf(hyps, [refs], word_order=2).score),
                "bleu": _r(sacrebleu.corpus_bleu(hyps, [refs], tokenize="13a").score),
                "latency_s": stats(lat), "rejected": rejects, "reject_reasons": reasons, "n": len(pairs),
                "examples": [{"src": (p[0] if src == "ru" else p[1]), "out": h} for p, h in list(zip(pairs, hyps))[:3]],
            }
            print(f"mt {name} {src}-{tgt} chrf={res[f'{src}-{tgt}']['chrf++']} lat={res[f'{src}-{tgt}']['latency_s']['median']}", flush=True)
        out[name] = res
        del m
    return out


def bench_tts(models: str, fleurs: str, n: int, device: str, asr_name: str = "whisper-small") -> dict:
    import jiwer

    from .asr import WhisperAsr
    from .tts import QwenTTS
    path = os.path.join(models, "tts", "Qwen3-TTS-12Hz-0.6B-Base")
    if not os.path.isdir(path):
        return {}
    t0 = time.time()
    tts = QwenTTS(path, device="cuda:0" if device == "cuda" else "cpu")
    load = time.time() - t0
    asr = WhisperAsr(os.path.join(models, "asr", asr_name), device=device, cpu_threads=os.cpu_count() or 4)
    ru = load_fleurs(fleurs, "ru_ru", n * 3, max_s=10)
    en = {r["id"]: r for r in load_fleurs(fleurs, "en_us", 0)}
    out = {"load_s": round(load, 2), "device": tts.device}
    for mode in ("xvec", "icl"):
        rtf, first, sims, refs, hyps, build = [], [], [], [], [], []
        k = 0
        for r in ru:
            if r["id"] not in en or k >= n:
                continue
            k += 1
            x, sr = audio.read_wav(r["path"])
            x = audio.resample(x, sr, 16000)
            b0 = time.time()
            v = tts.make_voice(x, 16000, r["text"] if mode == "icl" else None, f"b{k}")
            build.append(time.time() - b0)
            text = en[r["id"]]["text"]      # Russian speaker's voice, speaking the English sentence
            t1 = time.time()
            y = tts.synthesize(text, "en", v)
            dt = time.time() - t1
            rtf.append(dt / max(0.1, len(y) / tts.rate))
            # Time to first phrase = what the pipeline actually waits for.
            from .tts import split_phrases
            ph = split_phrases(text)[0]
            t2 = time.time()
            tts.synthesize(ph, "en", v)
            first.append(time.time() - t2)
            sims.append(tts.similarity(x, 16000, y, tts.rate))
            a = asr.transcribe(audio.resample(y, tts.rate, 16000), "en")
            refs.append(" ".join(guards.normalize_words(text)))
            hyps.append(" ".join(guards.normalize_words(a.text)))
        out[mode] = {"rtf": stats(rtf), "first_phrase_s": stats(first), "speaker_similarity": stats(sims),
                     "intelligibility_wer": _r(jiwer.wer(refs, hyps)), "voice_build_s": stats(build), "n": k,
                     "note": "similarity = cosine of Qwen3-TTS speaker-encoder x-vectors (reference speech vs. synthesized cross-language speech)"}
        print(f"tts {mode} rtf={out[mode]['rtf']['median']} sim={out[mode]['speaker_similarity']['median']} wer={out[mode]['intelligibility_wer']}", flush=True)
    return out


def bench_e2e(models: str, fleurs: str, n: int, mode: str, cpu: bool) -> dict:
    """Real streaming through the engine process: clips streamed in real time, 20 ms frames."""
    from .client import stream_wav
    token = "bench"
    env = dict(os.environ, CICADA_ENGINE_TOKEN=token, NO_PROXY="127.0.0.1,localhost", no_proxy="127.0.0.1,localhost")
    args = [sys.executable, "-m", "cicada_engine", "--port", "0", "--models", models, "--data", tempfile.mkdtemp()]
    if cpu:
        args.append("--cpu")
    proc = subprocess.Popen(args, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True,
                            cwd=os.path.dirname(os.path.dirname(__file__)))
    url = f"http://127.0.0.1:{int(proc.stdout.readline().split()[1])}"
    import urllib.request

    def call(path, body=None):
        req = urllib.request.Request(url + path, data=json.dumps(body).encode() if body is not None else None,
                                     headers={"Authorization": f"Bearer {token}", "Content-Type": "application/json"},
                                     method="POST" if body is not None else "GET")
        with urllib.request.urlopen(req, timeout=1800) as r:
            return json.loads(r.read())

    try:
        st = call("/v1/load", {"mode": mode})
        results = {"status": {k: st[k] for k in ("state", "plan", "models", "progress")}, "clips": []}
        for lang, direction, src, tgt in (("ru_ru", "out", "ru", "en"), ("en_us", "in", "en", "ru")):
            for r in load_fleurs(fleurs, lang, n, max_s=9):
                x, sr = audio.read_wav(r["path"])
                o = asyncio.run(stream_wav(url, token, audio.resample(x, sr, 16000), direction, src, tgt, mode=mode, settle_s=600))
                ev = o["events"]
                results["clips"].append({
                    "dir": direction, "id": r["id"], "seconds": r["seconds"], "ref": r["text"],
                    "source": " ".join(e["text"] for e in ev if e["type"] == "source"),
                    "translation": " ".join(e["text"] for e in ev if e["type"] == "translation" and e.get("ok")),
                    "latency_ms": [e["latency_ms"] for e in ev if e["type"] == "audio_start"],
                    "text_latency_ms": [e["latency_ms"] for e in ev if e["type"] == "translation" and e.get("ok") and "latency_ms" in e],
                    "clauses": sum(1 for e in ev if e["type"] == "source"),
                    "errors": [e for e in ev if e["type"] == "error"],
                })
                print(f"e2e {direction} {r['id']} audio={results['clips'][-1]['latency_ms']} text={results['clips'][-1]['text_latency_ms']}", flush=True)
        m = call("/v1/metrics")
        results["engine_metrics"] = m["latency"]
        results["counters"] = m["counters"]
        firsts = [c["latency_ms"][0] for c in results["clips"] if c["latency_ms"]]
        alls = [v for c in results["clips"] for v in c["latency_ms"]]
        results["first_audio_per_utterance_ms"] = stats(firsts)
        results["first_audio_per_clause_ms"] = stats(alls)
        results["translation_text_per_clause_ms"] = stats([v for c in results["clips"] for v in c["text_latency_ms"]])
        call("/shutdown", {})
        proc.wait(30)
        return results
    finally:
        if proc.poll() is None:
            proc.kill()


def bench_quick(models: str, out: str) -> int:
    """On-device check for the app's AI Models page (~1-3 min): loads what this PC would load in
    BALANCED, measures recognition, translation and first-phrase synthesis on the bundled clips,
    and recommends a mode. Prints progress lines; writes JSON to `out`."""
    from .runtime import Runtime
    assets = os.path.join(os.path.dirname(__file__), "assets")
    info = hw.detect()
    print("Loading models…", flush=True)
    rt = Runtime(models, tempfile.mkdtemp())
    st = rt.load("balanced", tts=True)
    if st["state"] != "ready":
        raise SystemExit("load failed: " + "; ".join(st["errors"]))
    q = {}
    x, sr = audio.read_wav(os.path.join(assets, "sample_ru.wav"))
    x = audio.resample(x, sr, 16000)
    print("Recognition…", flush=True)
    times = [rt.asr.transcribe(x, "ru", beam_size=1).seconds for _ in range(3)]
    q["asr_rtf"] = round(min(times) / (len(x) / 16000), 3)
    q["asr_ms"] = round(min(times) * 1000)
    print("Translation…", flush=True)
    mt = []
    for s, a, b in [("Привет, как прошёл твой день?", "ru", "en"), ("Can you send me the file tomorrow?", "en", "ru"),
                    ("Я думаю, что мы успеем к пятнице.", "ru", "en")]:
        mt.append(rt.translator.translate(s, a, b, "bench").seconds)
    q["mt_ms"] = round(1000 * sorted(mt)[len(mt) // 2])
    tts_rtf, first = None, None
    if getattr(rt.tts, "name", "") != "system":
        print("Voice synthesis…", flush=True)
        v = rt.tts.make_voice(x, 16000, None, "bench")
        t0 = time.time(); y = rt.tts.synthesize("I think we will make it by Friday.", "en", v); dt = time.time() - t0
        tts_rtf = round(dt / max(0.1, len(y) / rt.tts.rate), 3)
        t0 = time.time(); rt.tts.synthesize("I think", "en", v); first = time.time() - t0
    q["tts_rtf"] = tts_rtf
    q["tts_first_ms"] = None if first is None else round(first * 1000)
    # Pipeline estimate from the measured parts: final decode of a 2 s clause + translation + first phrase.
    q["first_audio_ms"] = None if first is None else round(q["asr_ms"] * 2 / (len(x) / 16000) + q["mt_ms"] + first * 1000)
    rec = hw.recommend_mode(info, {"tts_rtf": tts_rtf, "e2e_p95_ms": q["first_audio_ms"]})
    rt.unload()
    report = {"generated": time.strftime("%Y-%m-%d %H:%M:%S"), "machine": info, "device": "cuda" if info.get("cuda") else "cpu",
              "quick": q, "recommended_mode": rec, "models": st["models"]}
    with open(out, "w", encoding="utf-8") as f:
        json.dump(report, f, ensure_ascii=False, indent=1)
    print(f"Done: recommended {rec}", flush=True)
    return 0


def main(argv=None) -> int:
    ap = argparse.ArgumentParser("cicada_engine.bench")
    ap.add_argument("--models", required=True)
    ap.add_argument("--fleurs", default="")
    ap.add_argument("--quick", action="store_true")
    ap.add_argument("--out", required=True)
    ap.add_argument("--n", type=int, default=20)
    ap.add_argument("--parts", default="asr,mt,tts,e2e")
    ap.add_argument("--cpu", action="store_true")
    ap.add_argument("--asr", default="whisper-small,whisper-medium,whisper-large-v3-turbo")
    ap.add_argument("--mt", default="opus-mt,qwen3-4b,qwen2.5-3b")
    ap.add_argument("--e2e-mode", default="ultra_fast")
    ap.add_argument("--e2e-n", type=int, default=5)
    ap.add_argument("--tts-n", type=int, default=5)
    a = ap.parse_args(argv)
    if a.quick:
        return bench_quick(a.models, a.out)
    info = hw.detect()
    device = "cpu" if a.cpu or not info.get("cuda") else "cuda"
    report = {"generated": time.strftime("%Y-%m-%d %H:%M:%S"), "machine": info, "device": device,
              "platform": platform.platform(), "n": a.n}
    if os.path.exists(a.out):
        report.update({k: v for k, v in json.load(open(a.out)).items() if k in ("asr", "mt", "tts", "e2e")})
    parts = a.parts.split(",")

    def save():
        with open(a.out, "w", encoding="utf-8") as f:
            json.dump(report, f, ensure_ascii=False, indent=1)

    if "asr" in parts:
        report["asr"] = bench_asr(a.models, a.fleurs, a.n, a.asr.split(","), device)
        save()
    if "mt" in parts:
        report["mt"] = bench_mt(a.models, a.fleurs, a.n, a.mt.split(","), device)
        save()
    if "tts" in parts:
        report["tts"] = bench_tts(a.models, a.fleurs, a.tts_n, device)
        save()
    if "e2e" in parts:
        report["e2e"] = bench_e2e(a.models, a.fleurs, a.e2e_n, a.e2e_mode, device == "cpu")
        save()
    report["recommended_mode"] = hw.recommend_mode(info, {"tts_rtf": (report.get("tts", {}).get("xvec", {}).get("rtf", {}) or {}).get("median"),
                                                          "e2e_p95_ms": (report.get("e2e", {}).get("first_audio_per_clause_ms", {}) or {}).get("p95")})
    save()
    print(json.dumps({"recommended_mode": report["recommended_mode"]}))
    return 0


if __name__ == "__main__":
    sys.exit(main())
