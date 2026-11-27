"""Pipeline behaviour with deterministic fake models (fast; the real-model runs are in test_e2e.py)."""
import threading
import time

import numpy as np

from cicada_engine.asr import AsrResult
from cicada_engine.metrics import Metrics
from cicada_engine.mt import TranslationResult, Translator
from cicada_engine.pipeline import DirectionPipeline, FeedbackGuard
from cicada_engine.scheduler import Scheduler
from cicada_engine.streaming import Word
from cicada_engine.tts import Voice
from cicada_engine.vad import EnergyModel, StreamingVad

RATE = 16000


class FakeAsr:
    """Reveals a script word by word as the utterance grows (about 3 words a second)."""

    def __init__(self, script):
        self.script = script.split()
        self.calls = 0

    def transcribe(self, audio, language, prompt=None, beam_size=None):
        self.calls += 1
        dur = len(audio) / RATE
        n = min(len(self.script), int(dur * 3))
        ws = [Word(w, i * 0.33, i * 0.33 + 0.3, 0.9) for i, w in enumerate(self.script[:n])]
        return AsrResult(ws, " ".join(w.text for w in ws), language, -0.2, 0.01, 0.01)


class FakeMT:
    name = "fake"

    def translate(self, text, src, tgt, context=None):
        return TranslationResult(f"<{tgt}>{text}", self.name, 0.001, True)


class FakeTTS:
    rate = 24000
    name = "fake-tts"

    def make_voice(self, wav, rate, transcript, vid):
        return Voice(vid, "p", "xvec", len(wav) / rate)

    def synthesize(self, text, lang, voice, speed=1.0, pitch=0.0):
        return np.full(int(0.1 * self.rate * max(1, len(text.split()))), 0.1, np.float32)


class FakeVoices:
    def __init__(self):
        self.v = {}

    def get(self, vid):
        return self.v.get(vid)

    def create(self, vid, wav, rate, transcript, persist=True):
        self.v[vid] = Voice(vid, "p", "xvec", len(wav) / rate)
        return self.v[vid]


def speechlike(seconds, seed=0):
    rng = np.random.default_rng(seed)
    t = np.arange(int(seconds * RATE)) / RATE
    env = 0.5 + 0.5 * np.sin(2 * np.pi * 4 * t) ** 2
    return (0.2 * env * (np.sin(2 * np.pi * 180 * t) + 0.3 * rng.standard_normal(len(t)))).astype(np.float32)


def make(script, **kw):
    events, audio = [], []
    lock = threading.Lock()

    def emit(e):
        with lock:
            events.append(e)

    def emit_audio(seg, seq, pcm):
        with lock:
            audio.append((seg, seq, len(pcm)))

    sched = Scheduler()
    p = DirectionPipeline("out", "ru", "en", sched, FakeAsr(script), Translator(FakeMT()), FakeTTS(), FakeVoices(),
                          Metrics(), kw.pop("feedback", FeedbackGuard()), emit, emit_audio,
                          vad=StreamingVad(EnergyModel()), **kw)
    return p, events, audio, sched


def feed(p, x, frame_ms=20, realtime=False):
    n = RATE * frame_ms // 1000
    t = time.time()
    for i in range(0, len(x), n):
        if realtime:
            time.sleep(max(0.0, t + i / RATE - time.time()))
        p.feed(x[i:i + n], t + i / RATE)


def wait_for(pred, timeout=20):
    end = time.time() + timeout
    while time.time() < end:
        if pred():
            return True
        time.sleep(0.02)
    return False


def test_silence_produces_nothing():
    p, ev, au, s = make("never said")
    feed(p, np.zeros(RATE * 3, np.float32))
    time.sleep(0.3)
    assert [e for e in ev if e["type"] in ("source", "translation", "audio_start")] == []
    assert au == []
    s.close()


def test_utterance_translated_and_spoken_in_order():
    p, ev, au, s = make("Привет, как у тебя дела? Я думаю, что всё хорошо.")
    feed(p, np.concatenate([np.zeros(RATE // 2, np.float32), speechlike(3.2), np.zeros(RATE, np.float32)]))
    assert wait_for(lambda: any(e["type"] == "utterance_end" for e in ev) and
                    sum(e["type"] == "audio_end" for e in ev) == sum(e["type"] == "translation" for e in ev))
    src = " ".join(e["text"] for e in ev if e["type"] == "source")
    assert src == "Привет, как у тебя дела? Я думаю, что всё хорошо."
    segs = [e["seg"] for e in ev if e["type"] == "audio_start"]
    assert segs == sorted(segs)
    assert all(e["ok"] for e in ev if e["type"] == "translation")
    s.close()


def test_early_clause_before_speaker_finishes():
    p, ev, au, s = make("Это первое предложение. А это второе, очень длинное предложение которое продолжается долго.")
    feed(p, speechlike(2.0), realtime=True)  # still talking
    assert wait_for(lambda: any(e["type"] == "translation" for e in ev), 3)
    first = next(e for e in ev if e["type"] == "translation")
    assert first["text"] == "<en>Это первое предложение."
    s.close()


def test_feedback_guard_drops_own_voice():
    fb = FeedbackGuard()
    fb.spoke("ru", "Привет, как у тебя дела?")
    p, ev, au, s = make("Привет, как у тебя дела?", feedback=fb)
    feed(p, np.concatenate([speechlike(1.5), np.zeros(RATE, np.float32)]))
    assert wait_for(lambda: any(e["type"] == "dropped" for e in ev))
    assert not any(e["type"] == "translation" for e in ev)
    s.close()


def test_duplicate_translation_not_spoken_twice():
    p, ev, au, s = make("Повтори это ещё раз.")
    for _ in range(2):
        feed(p, np.concatenate([speechlike(1.5), np.zeros(RATE, np.float32)]))
    assert wait_for(lambda: any(e.get("reason") == "duplicate" for e in ev))
    assert sum(e["type"] == "audio_start" for e in ev) == 1
    s.close()


def test_backlog_speeds_up_and_never_drops():
    p, ev, au, s = make("Раз два три. Четыре пять шесть.")
    p.set_backlog(4.0)
    assert p._speed() == 1.2
    feed(p, np.concatenate([speechlike(2.5), np.zeros(RATE, np.float32)]))
    assert wait_for(lambda: sum(e["type"] == "audio_end" for e in ev) == 2)
    s.close()


def test_gate_hears_nothing():
    p, ev, au, s = make("эхо")
    p.gate(5)
    feed(p, np.concatenate([speechlike(1.5), np.zeros(RATE, np.float32)]))
    time.sleep(0.3)
    assert not any(e["type"] == "source" for e in ev)
    s.close()


def test_long_monologue_does_not_grow_unbounded():
    script = " ".join(["слово"] * 120)
    p, ev, au, s = make(script)
    feed(p, speechlike(16))
    assert len(np.concatenate(p.utt)) / RATE < 13
    s.close()


def test_close_cancels_everything():
    p, ev, au, s = make("Привет. Пока.")
    feed(p, speechlike(1.0))
    p.close()
    n = len(ev)
    feed(p, speechlike(1.0))
    time.sleep(0.2)
    assert len([e for e in ev[n:] if e["type"] == "source"]) == 0
    s.close()
