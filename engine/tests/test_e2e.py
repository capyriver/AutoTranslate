"""End-to-end through the real engine process, real models (set CICADA_TEST_MODELS to a models dir
and CICADA_TEST_FLEURS to a FLEURS data dir). Wav -> websocket -> engine -> translated speech ->
recognized again and checked. Skipped when the models aren't present."""
import asyncio
import json
import os
import subprocess
import sys
import tempfile
import time
import urllib.request

import numpy as np
import pytest

from cicada_engine import audio, guards
from cicada_engine.client import stream_wav

MODELS = os.environ.get("CICADA_TEST_MODELS")
FLEURS = os.environ.get("CICADA_TEST_FLEURS")
pytestmark = pytest.mark.skipif(not (MODELS and FLEURS and os.path.isdir(MODELS)), reason="real models not configured")
TOKEN = "test-token-123"
os.environ["NO_PROXY"] = os.environ["no_proxy"] = "127.0.0.1,localhost"
os.environ["CICADA_FORCE_NEURAL_TTS"] = "1"


def call(url, path, body=None, method=None):
    req = urllib.request.Request(url + path, data=json.dumps(body).encode() if body is not None else None,
                                 method=method or ("POST" if body is not None else "GET"),
                                 headers={"Authorization": f"Bearer {TOKEN}", "Content-Type": "application/json"})
    with urllib.request.urlopen(req, timeout=600) as r:
        return json.loads(r.read())


@pytest.fixture(scope="module")
def engine():
    data = tempfile.mkdtemp()
    env = dict(os.environ, CICADA_ENGINE_TOKEN=TOKEN, PYTHONPATH=os.path.dirname(os.path.dirname(__file__)))
    proc = subprocess.Popen([sys.executable, "-m", "cicada_engine", "--port", "0", "--cpu", "--models", MODELS,
                             "--data", data, "--parent-pid", str(os.getpid())],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True)
    line = proc.stdout.readline()
    assert line.startswith("CICADA_ENGINE_READY"), line
    url = f"http://127.0.0.1:{int(line.split()[1])}"
    st = call(url, "/v1/load", {"mode": "ultra_fast"})
    assert st["state"] == "ready", st
    yield url, proc, data
    try:
        call(url, "/shutdown", {})
    except Exception:
        pass
    proc.wait(20)


def fleurs(lang, n=1, min_s=3.0, max_s=7.0):
    tsv = os.path.join(FLEURS, lang, "test.tsv")
    out = []
    for line in open(tsv, encoding="utf-8"):
        cols = line.rstrip("\n").split("\t")
        p = os.path.join(FLEURS, lang, "audio", "test", cols[1])
        dur = int(cols[5]) / 16000 if len(cols) > 5 and cols[5].isdigit() else None
        if os.path.exists(p) and (dur is None or min_s <= dur <= max_s):
            out.append((cols[0], p, cols[2]))
        if len(out) >= n:
            break
    return out


def test_auth_required(engine):
    url, _, _ = engine
    try:
        urllib.request.urlopen(url + "/v1/status", timeout=5)
        assert False, "status without a token must fail"
    except urllib.error.HTTPError as e:
        assert e.code == 401
    assert json.loads(urllib.request.urlopen(url + "/health", timeout=5).read())["ok"]


def test_openai_endpoints(engine):
    url, _, _ = engine
    r = call(url, "/v1/chat/completions", {"messages": [{"role": "user", "content": "Добрый вечер, как прошёл день?"}],
                                          "cicada_translate": {"source": "ru", "target": "en"}})
    text = r["choices"][0]["message"]["content"]
    assert "evening" in text.lower() or "day" in text.lower(), text


def test_ru_to_en_speech_roundtrip(engine):
    url, _, _ = engine
    sid, path, ref = fleurs("ru_ru")[0]
    x, sr = audio.read_wav(path)
    x = audio.resample(x, sr, 16000)
    out = asyncio.run(stream_wav(url, TOKEN, x, "out", "ru", "en", mode="ultra_fast", settle_s=240))
    ev = out["events"]
    src = " ".join(e["text"] for e in ev if e["type"] == "source")
    tr = " ".join(e["text"] for e in ev if e["type"] == "translation" and e["ok"])
    # Recognition is close to the reference transcript.
    import jiwer
    wer = jiwer.wer(" ".join(guards.normalize_words(ref)), " ".join(guards.normalize_words(src)))
    assert wer < 0.35, (wer, src, ref)
    assert tr and guards.script_ok(tr, "en"), tr
    starts = [e for e in ev if e["type"] == "audio_start"]
    assert starts, "no synthesized speech"
    assert len(out["audio"]) > 24000 * 0.5
    assert not any(e["type"] == "error" for e in ev), [e for e in ev if e["type"] == "error"]


def test_music_and_noise_produce_no_speech(engine):
    url, _, _ = engine
    t = np.arange(16000 * 4) / 16000
    chords = sum(np.sin(2 * np.pi * f * t) for f in (220, 277.2, 329.6)) * 0.08
    beat = (np.sin(2 * np.pi * 2 * t) > 0.95) * np.random.default_rng(1).standard_normal(len(t)) * 0.3
    noise = np.random.default_rng(2).standard_normal(16000 * 2) * 0.02
    x = np.concatenate([chords + beat, noise, np.zeros(16000)]).astype(np.float32)
    out = asyncio.run(stream_wav(url, TOKEN, x, "in", "en", "ru", mode="ultra_fast", settle_s=5))
    spoken = [e for e in out["events"] if e["type"] in ("translation", "audio_start")]
    assert spoken == [], spoken


def test_metrics_are_real(engine):
    url, _, _ = engine
    m = call(url, "/v1/metrics")
    lat = m["latency"]
    assert lat.get("asr", {}).get("n", 0) >= 1
    assert lat["e2e_first_audio"]["median_ms"] > 0


def test_shutdown_frees_and_exits():
    """Separate engine: /shutdown must end the process (STOP releases everything)."""
    env = dict(os.environ, CICADA_ENGINE_TOKEN=TOKEN, PYTHONPATH=os.path.dirname(os.path.dirname(__file__)))
    proc = subprocess.Popen([sys.executable, "-m", "cicada_engine", "--port", "0", "--cpu", "--models", MODELS,
                             "--data", tempfile.mkdtemp()], stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True)
    url = f"http://127.0.0.1:{int(proc.stdout.readline().split()[1])}"
    call(url, "/v1/load", {"mode": "ultra_fast", "tts": False})
    call(url, "/shutdown", {})
    assert proc.wait(20) == 0


def test_parent_death_kills_engine():
    """If Cicada.exe dies without a STOP, the engine notices its parent is gone and exits."""
    env = dict(os.environ, CICADA_ENGINE_TOKEN=TOKEN, PYTHONPATH=os.path.dirname(os.path.dirname(__file__)))
    parent = subprocess.Popen([sys.executable, "-c", "import time; time.sleep(3)"])
    proc = subprocess.Popen([sys.executable, "-m", "cicada_engine", "--port", "0", "--cpu", "--models", MODELS,
                             "--data", tempfile.mkdtemp(), "--parent-pid", str(parent.pid)],
                            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, text=True)
    proc.stdout.readline()
    parent.wait()
    t0 = time.time()
    assert proc.wait(10) == 0
    assert time.time() - t0 < 5
