"""One translation direction: audio in -> VAD -> incremental ASR -> clause MT -> cloned TTS -> audio out.

Two of these (outgoing ru->en, incoming en->ru) run at the same time and share the `Scheduler` lanes.
Events go to `emit(dict)` and audio to `emit_audio(seg, seq, pcm16_bytes)`; both are called from
worker threads, the server bridges them onto the websocket.
"""
from __future__ import annotations

import difflib
from concurrent.futures import Future
import threading
import time
from dataclasses import dataclass, field

import numpy as np

from . import audio, guards
from .scheduler import P_ASR_FINAL, P_ASR_PARTIAL, P_MT, P_TTS, P_TTS_FIRST
from .streaming import Clause, LocalAgreement, Word
from .tts import split_phrases
from .vad import StreamingVad

RATE = 16000


@dataclass
class ModeConfig:
    name: str
    partial_step: float          # seconds of new audio between partial re-decodes
    beam_final: int
    first_phrase_words: int
    min_soft_words: int
    voice_mode: str              # "icl" | "xvec" for automatic speaker voices
    max_utterance: float = 12.0


MODES = {
    "ultra_fast": ModeConfig("ultra_fast", 0.25, 1, 3, 3, "xvec"),
    "balanced": ModeConfig("balanced", 0.45, 2, 6, 5, "icl"),
    "max_quality": ModeConfig("max_quality", 0.70, 5, 8, 7, "icl"),
}


# Seconds of a remote speaker's clean speech needed before their voice is cloned.
MIN_AUTO_VOICE_S = 3.0


class FeedbackGuard:
    """Remembers what we synthesized; recognized text that matches it is our own voice coming back
    (speaker bleed into the mic, a loopback misroute) and is never translated again."""

    def __init__(self, window_s: float = 12.0, threshold: float = 0.72):
        self.recent: list[tuple[float, str, str]] = []   # (time, lang, normalized text)
        self.window, self.threshold = window_s, threshold
        self.lock = threading.Lock()

    def spoke(self, lang: str, text: str) -> None:
        with self.lock:
            now = time.monotonic()
            self.recent = [r for r in self.recent if now - r[0] < self.window] + [(now, lang, " ".join(guards.normalize_words(text)))]

    def is_echo(self, lang: str, text: str) -> bool:
        t = " ".join(guards.normalize_words(text))
        if len(t) < 4:
            return False
        now = time.monotonic()
        with self.lock:
            for ts, l, s in self.recent:
                if l != lang or now - ts > self.window:
                    continue
                if t in s or difflib.SequenceMatcher(None, t, s).ratio() >= self.threshold:
                    return True
                # A fragment of a longer synthesized sentence.
                m = difflib.SequenceMatcher(None, t, s).find_longest_match(0, len(t), 0, len(s))
                if m.size >= 0.85 * len(t) and len(t) >= 12:
                    return True
        return False


@dataclass
class ClauseJob:
    seg: int
    clause: Clause
    speech_end_wall: float            # wall time the clause's last word was captured
    asr_done_wall: float
    translation: str = ""
    times: dict = field(default_factory=dict)


class DirectionPipeline:
    def __init__(self, name: str, src: str, tgt: str, scheduler, asr, translator, tts, voices, metrics,
                 feedback: FeedbackGuard, emit, emit_audio, mode: str = "balanced", voice_id: str | None = None,
                 auto_voice: bool = True, vad: StreamingVad | None = None, speak: bool = True,
                 speed: float = 1.0, pitch: float = 0.0):
        self.name, self.src, self.tgt = name, src, tgt
        self.sched, self.asr, self.translator, self.tts, self.voices = scheduler, asr, translator, tts, voices
        self.metrics, self.feedback = metrics, feedback
        self.emit, self.emit_audio = emit, emit_audio
        self.mode = MODES.get(mode, MODES["balanced"])
        self.voice_id = voice_id
        self.auto_voice = auto_voice
        self.speak = speak
        self.base_speed = min(1.35, max(0.75, speed))      # the user's chosen voice speed
        self.pitch = min(4.0, max(-4.0, pitch))            # semitones
        # ULTRA FAST ends an utterance after a shorter pause (250 ms instead of 380 ms).
        self.vad = vad or (StreamingVad(hangover_ms=250, min_speech_ms=120) if self.mode.name == "ultra_fast" else StreamingVad())
        self.context_mt = translator.uses_context(src, tgt) if hasattr(translator, "uses_context") else False
        self.agree = self._agreement()
        self.lock = threading.RLock()
        self.samples_in = 0                   # total samples received
        self.wall0: float | None = None       # wall time of sample 0
        self.utt: list[np.ndarray] = []       # current utterance audio
        self.utt_start = 0                    # absolute sample index of utt[0]
        self.in_speech = False
        self.last_partial_at = 0
        self.last_partial: tuple | None = None   # (utt_id, covered samples, AsrResult) of the latest partial
        self.partial_cost = 0.0                  # measured seconds per partial decode (EMA)
        self.seg = 0
        self.utt_id = 0
        self.history = ""                     # recent committed source text (ASR prompt)
        self.spoken: list[tuple[float, str]] = []
        self.voice_audio: list[tuple[np.ndarray, str]] = []   # clean speech for an automatic voice
        self.voice_building = False
        self.last_utterance = np.zeros(0, np.float32)       # audio of the most recent finished utterance
        self.playback_backlog = 0.0           # seconds the client still has queued (reported)
        self.gate_until = 0.0                 # echo gate when the client has no AEC (wall time)
        self.paused = False
        self.closed = False
        self.level = 0.0

    def _agreement(self) -> LocalAgreement:
        # A translator without context (opus-mt) gets only sentence/punctuation cuts: a clause cut
        # before "and"/"что" would be translated without the words it depends on.
        return LocalAgreement(min_soft_words=self.mode.min_soft_words if self.context_mt else self.mode.min_soft_words + 2,
                              connectives=self.context_mt)

    # ---- input ---------------------------------------------------------------------------------
    def feed(self, x: np.ndarray, wall: float | None = None) -> None:
        if self.closed:
            return
        wall = wall or time.time()
        with self.lock:
            if self.wall0 is None:
                self.wall0 = wall - len(x) / RATE
            self.level = 0.8 * self.level + 0.2 * audio.rms(x)
            gated = self.paused or wall < self.gate_until
            if gated:
                x = np.zeros_like(x)          # keep the clock running, hear nothing
            if self.in_speech:
                self.utt.append(x)
            else:
                # Keep ~300 ms of pre-roll so the first phoneme survives the VAD onset delay.
                self.utt.append(x)
                total = sum(len(a) for a in self.utt)
                while total - len(self.utt[0]) > int(0.3 * RATE) and len(self.utt) > 1:
                    total -= len(self.utt[0])
                    self.utt_start += len(self.utt[0])
                    self.utt.pop(0)
            start_n = self.samples_in
            self.samples_in += len(x)
            events = self.vad.feed(x)
            for ev in events:
                if ev.kind == "start":
                    self._on_start(ev.sample)
                else:
                    self._on_end(ev.sample)
            if self.in_speech and self.samples_in - self.last_partial_at >= self._step() * RATE:
                self.last_partial_at = self.samples_in
                self._submit_partial()
            if self.in_speech and (self.samples_in - self.utt_start) / RATE > self.mode.max_utterance:
                self._force_cut()
            del start_n

    def _step(self) -> float:
        # Never ask for partials faster than the recognizer delivers them (CPU, busy GPU).
        step = max(self.mode.partial_step, 1.2 * self.partial_cost)
        # Behind on playback: decode less often, so the GPU catches up (nothing is dropped).
        if self.playback_backlog > 3.0:
            step *= 2.5
        elif self.playback_backlog > 1.5:
            step *= 1.5
        return step

    def _on_start(self, sample: int) -> None:
        self.in_speech = True
        self.utt_id += 1
        # Trim pre-roll to the VAD's start (minus its own margin).
        cut = max(0, sample - self.utt_start)
        buf = np.concatenate(self.utt) if self.utt else np.zeros(0, np.float32)
        self.utt = [buf[cut:]]
        self.utt_start += cut
        self.agree.reset()
        self.last_partial_at = self.samples_in
        self.emit({"type": "vad", "dir": self.name, "speaking": True, "utt": self.utt_id})

    def _on_end(self, sample: int) -> None:
        self.in_speech = False
        buf = np.concatenate(self.utt) if self.utt else np.zeros(0, np.float32)
        end = max(0, min(len(buf), sample - self.utt_start))
        utt_audio = buf[:end]
        start = self.utt_start
        self.utt = [buf[end:]]
        self.utt_start += end
        self.emit({"type": "vad", "dir": self.name, "speaking": False, "utt": self.utt_id})
        if len(utt_audio) < int(0.2 * RATE):
            return
        self._submit_final(utt_audio, start)

    def _force_cut(self) -> None:
        """A very long utterance without pauses: finalize what is committed, keep the rest."""
        committed = self.agree.committed
        if not committed:
            return
        cut_t = committed[-1].end
        buf = np.concatenate(self.utt)
        cut = int(cut_t * RATE)
        if cut <= 0 or cut >= len(buf):
            return
        head = buf[:cut]
        start = self.utt_start
        self.utt = [buf[cut:]]
        self.utt_start += cut
        self._submit_final(head, start)
        self.agree = self._agreement()
        self.metrics.count(f"{self.name}.forced_cuts")

    # ---- recognition -----------------------------------------------------------------------------
    def _prompt(self) -> str | None:
        h = self.history[-160:]
        return h or None

    def _submit_partial(self) -> None:
        buf = np.concatenate(self.utt).copy()
        start = self.utt_start
        agree = self.agree
        utt_id = self.utt_id
        prompt = self._prompt()

        def job():
            r = self.asr.transcribe(buf, self.src, prompt=prompt, beam_size=1)
            self.metrics.add("asr_partial", r.seconds, self.name)
            self.partial_cost = r.seconds if self.partial_cost == 0 else 0.7 * self.partial_cost + 0.3 * r.seconds
            r.covered = len(buf)
            return r

        fut = self.sched.submit("asr", job, P_ASR_PARTIAL, key=f"{self.name}-partial", tag=self.name)
        fut.add_done_callback(lambda f: self._partial_done(f, agree, start, utt_id))

    def _partial_done(self, fut, agree: LocalAgreement, start: int, utt_id: int) -> None:
        if fut.cancelled() or fut.exception() is not None or self.closed:
            return
        r = fut.result()
        with self.lock:
            if utt_id == self.utt_id:
                self.last_partial = (utt_id, start, r)
            if agree is not self.agree or utt_id != self.utt_id or not self.in_speech:
                return  # the utterance already ended; the final decode supersedes this
            agree.update(r.words)
            clauses = agree.clauses(self.src, final=False)
            live = agree.pending_text()
        self.emit({"type": "partial", "dir": self.name, "text": live, "utt": utt_id})
        for c in clauses:
            self._clause(c, start, time.time())

    def _submit_final(self, buf: np.ndarray, start: int) -> None:
        self.last_utterance = buf
        agree = self.agree
        utt_id = self.utt_id
        prompt = self._prompt()
        speech_end_wall = self._wall(start + len(buf))

        # Fast finalize: the latest partial already heard the utterance up to its last word (the
        # VAD hangover after it is silence), so decoding it all again would only add latency.
        lp = self.last_partial
        if (self.mode.name != "max_quality" and lp is not None and lp[0] == utt_id and lp[1] == start
                and getattr(lp[2], "covered", 0) >= len(buf) - int(0.12 * RATE) and lp[2].words
                and lp[2].words[-1].end <= getattr(lp[2], "covered", 0) / RATE - 0.15):
            self.metrics.count(f"{self.name}.fast_finalize")
            done: Future = Future()
            done.set_result(lp[2])
            self._final_done(done, agree, buf, start, utt_id, speech_end_wall)
            return

        def job():
            r = self.asr.transcribe(buf, self.src, prompt=prompt, beam_size=self.mode.beam_final)
            self.metrics.add("asr", r.seconds, self.name)
            return r

        fut = self.sched.submit("asr", job, P_ASR_FINAL, tag=self.name)
        fut.add_done_callback(lambda f: self._final_done(f, agree, buf, start, utt_id, speech_end_wall))

    def _final_done(self, fut, agree, buf, start, utt_id, speech_end_wall) -> None:
        if fut.cancelled() or self.closed:
            return
        if fut.exception() is not None:
            self.emit({"type": "error", "dir": self.name, "stage": "asr", "message": str(fut.exception())})
            return
        r = fut.result()
        with self.lock:
            agree.finish(r.words)
            clauses = agree.clauses(self.src, final=True)
        now = time.time()
        self.metrics.add("asr_final_latency", now - speech_end_wall, self.name)
        for c in clauses:
            self._clause(c, start, now)
        # Remember clean speech of this speaker for an automatic voice (incoming side mostly).
        if r.words and r.no_speech_prob < 0.5 and r.avg_logprob > -0.9:
            self._collect_voice(buf, r.text)
        self.emit({"type": "utterance_end", "dir": self.name, "utt": utt_id})

    def _wall(self, sample: int) -> float:
        return (self.wall0 or time.time()) + sample / RATE

    # ---- translation ---------------------------------------------------------------------------
    def _clause(self, c: Clause, utt_start_sample: int, asr_done_wall: float) -> None:
        text = guards.collapse_repeats(c.text.strip())
        if guards.is_hallucination(text):
            self.metrics.count(f"{self.name}.dropped_noise")
            self.emit({"type": "dropped", "dir": self.name, "text": text, "reason": "noise"})
            return
        if self.feedback.is_echo(self.src, text):
            self.metrics.count(f"{self.name}.dropped_echo")
            self.emit({"type": "dropped", "dir": self.name, "text": text, "reason": "echo"})
            return
        with self.lock:
            self.seg += 1
            seg = self.seg
            self.history = (self.history + " " + text).strip()[-400:]
        speech_end_wall = self._wall(utt_start_sample + int(c.end * RATE))
        job = ClauseJob(seg, c, speech_end_wall, asr_done_wall)
        self.emit({"type": "source", "dir": self.name, "seg": seg, "text": text, "final": c.final,
                   "uncertain": c.uncertain, "lang": self.src})

        def mt():
            return self.translator.translate(text, self.src, self.tgt, stream_id=self.name)

        fut = self.sched.submit("mt", mt, P_MT, tag=self.name)
        fut.add_done_callback(lambda f: self._translated(f, job))

    def _translated(self, fut, job: ClauseJob) -> None:
        if fut.cancelled() or self.closed:
            return
        if fut.exception() is not None:
            self.emit({"type": "error", "dir": self.name, "stage": "mt", "message": str(fut.exception())})
            return
        res = fut.result()
        self.metrics.add("mt", res.seconds, self.name)
        job.translation = res.text
        job.times["mt_done"] = time.time()
        if not res.ok:
            # Never speak a translation that failed validation; show it flagged instead.
            self.metrics.count(f"{self.name}.mt_rejected")
            self.emit({"type": "translation", "dir": self.name, "seg": job.seg, "text": res.text, "ok": False,
                       "reason": res.reason, "backend": res.backend})
            return
        if self._duplicate(res.text):
            self.metrics.count(f"{self.name}.duplicates")
            self.emit({"type": "dropped", "dir": self.name, "text": res.text, "reason": "duplicate"})
            return
        text_latency = time.time() - job.speech_end_wall
        self.metrics.add("e2e_text", text_latency, self.name)
        self.emit({"type": "translation", "dir": self.name, "seg": job.seg, "text": res.text, "ok": True,
                   "backend": res.backend, "reason": res.reason, "lang": self.tgt, "latency_ms": round(text_latency * 1000)})
        if self.speak:
            self._speak(job)

    def _duplicate(self, text: str) -> bool:
        now = time.monotonic()
        norm = " ".join(guards.normalize_words(text))
        with self.lock:
            self.spoken = [(t, s) for t, s in self.spoken if now - t < 6.0]
            dup = len(norm) > 8 and any(s == norm for _, s in self.spoken)
            self.spoken.append((now, norm))
        return dup

    # ---- synthesis -----------------------------------------------------------------------------
    def _current_voice(self):
        if self.voice_id:
            v = self.voices.get(self.voice_id)
            if v is not None:
                return v
        return self.voices.get(f"auto-{self.name}")

    def _speed(self) -> float:
        b = self.playback_backlog
        catch_up = 1.0 if b < 1.5 else (1.12 if b < 3.0 else 1.2)
        return min(1.5, self.base_speed * catch_up)

    def _speak(self, job: ClauseJob) -> None:
        phrases = split_phrases(job.translation, first_max_words=self.mode.first_phrase_words)
        self.feedback.spoke(self.tgt, job.translation)
        for i, ph in enumerate(phrases):
            first = i == 0

            def synth(ph=ph, i=i):
                voice = self._current_voice()
                if voice is None and self.tts is not None and getattr(self.tts, "name", "") != "system":
                    voice = self._ensure_voice_now()
                t0 = time.perf_counter()
                x = self.tts.synthesize(ph, self.tgt, voice, speed=self._speed(), pitch=self.pitch) if self.tts else None
                dt = time.perf_counter() - t0
                return x, dt

            fut = self.sched.submit("tts", synth, P_TTS_FIRST if first else P_TTS, tag=self.name)
            fut.add_done_callback(lambda f, i=i, ph=ph: self._synth_done(f, job, i, ph, len(phrases)))

    def _synth_done(self, fut, job: ClauseJob, i: int, phrase: str, total: int) -> None:
        if fut.cancelled() or self.closed:
            return
        if fut.exception() is not None:
            self.emit({"type": "error", "dir": self.name, "stage": "tts", "message": str(fut.exception())})
            # The client speaks it with the system voice instead of staying silent.
            self.emit({"type": "speak_text", "dir": self.name, "seg": job.seg, "text": phrase, "lang": self.tgt})
            return
        x, dt = fut.result()
        self.metrics.add("tts_first" if i == 0 else "tts", dt, self.name)
        if x is None:
            self.emit({"type": "speak_text", "dir": self.name, "seg": job.seg, "text": phrase, "lang": self.tgt})
            return
        now = time.time()
        if i == 0:
            e2e = now - job.speech_end_wall
            self.metrics.add("e2e_first_audio", e2e, self.name)
            job.times["first_audio"] = now
            self.emit({"type": "audio_start", "dir": self.name, "seg": job.seg, "rate": self.tts.rate,
                       "latency_ms": round(e2e * 1000), "text": job.translation})
        pcm = audio.float_to_pcm16(x)
        # 20 ms frames so the client's jitter buffer can start playing at once.
        step = int(self.tts.rate * 0.02) * 2
        for k in range(0, len(pcm), step * 10):
            self.emit_audio(job.seg, i * 100000 + k // step, pcm[k:k + step * 10])
        if i == total - 1:
            self.emit({"type": "audio_end", "dir": self.name, "seg": job.seg})

    # ---- automatic voices ------------------------------------------------------------------------
    def _collect_voice(self, buf: np.ndarray, text: str) -> None:
        if not self.auto_voice or self.tts is None or getattr(self.tts, "name", "") == "system":
            return
        if self.voice_id and self.voices.get(self.voice_id) is not None:
            return
        with self.lock:
            have = sum(len(a) for a, _ in self.voice_audio) / RATE
            if have >= 10 or self.voice_building:
                return
            self.voice_audio.append((buf.copy(), text))
            have += len(buf) / RATE
            existing = self.voices.get(f"auto-{self.name}")
            # Rebuild once more audio makes a better reference (>= 6 s), or first time (>= 1.5 s).
            should = (existing is None and have >= MIN_AUTO_VOICE_S) or (existing is not None and getattr(existing, "seconds", 0) < 6 <= have)
            if not should:
                return
            self.voice_building = True
            ref = np.concatenate([a for a, _ in self.voice_audio])
            transcript = " ".join(t for _, t in self.voice_audio) if self.mode.voice_mode == "icl" else None

        def build():
            t0 = time.perf_counter()
            self.voices.create(f"auto-{self.name}", ref, RATE, transcript, persist=False)
            self.metrics.add("voice_build", time.perf_counter() - t0, self.name)

        fut = self.sched.submit("tts", build, P_TTS, tag=self.name)

        def done(f):
            self.voice_building = False
            if f.exception() is None and not f.cancelled():
                self.emit({"type": "voice", "dir": self.name, "voice": f"auto-{self.name}", "seconds": round(len(ref) / RATE, 1)})

        fut.add_done_callback(done)

    def _ensure_voice_now(self):
        """No voice yet for the first sentence: clone from this utterance's own audio (x-vector)."""
        with self.lock:
            src = np.concatenate([a for a, _ in self.voice_audio]) if self.voice_audio else self.last_utterance
            if len(src) < int(1.0 * RATE):
                live = np.concatenate(self.utt) if (self.utt and self.in_speech) else np.zeros(0, np.float32)
                src = np.concatenate([self.last_utterance, live])
        if len(src) < int(MIN_AUTO_VOICE_S * RATE):
            # Too little of their voice yet: a clone from ~1 s of call audio sounds broken, so the
            # first phrases use a clean stock voice; the clone takes over once there's enough speech.
            return None
        t0 = time.perf_counter()
        v = self.voices.create(f"auto-{self.name}", src[-10 * RATE:], RATE, None, persist=False)
        self.metrics.add("voice_build", time.perf_counter() - t0, self.name)
        return v

    # ---- control ---------------------------------------------------------------------------------
    def set_backlog(self, seconds: float) -> None:
        self.playback_backlog = max(0.0, seconds)

    def gate(self, seconds: float) -> None:
        """Hear nothing for `seconds` (the other side's translated speech is playing, no AEC)."""
        self.gate_until = max(self.gate_until, time.time() + seconds)

    def flush(self) -> None:
        """Push-to-talk released / stream ending: finish the current utterance now."""
        with self.lock:
            if self.in_speech:
                self.vad.speaking = False
                self._on_end(self.samples_in)

    def close(self) -> None:
        self.closed = True
        self.sched.cancel_tag(self.name)
