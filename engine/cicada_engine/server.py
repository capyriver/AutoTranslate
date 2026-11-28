"""The engine's local HTTP/WebSocket server. Binds 127.0.0.1 only and requires a per-launch token.

Endpoints
  GET  /health                         liveness (no token)
  GET  /v1/status   POST /v1/load      POST /v1/unload    GET /v1/metrics    POST /shutdown
  WS   /v1/stream?dir=out|in&src=ru&tgt=en&voice=ID&mode=...   real-time pipeline
  OpenAI-compatible: GET /v1/models, POST /v1/chat/completions, POST /v1/audio/transcriptions,
                     POST /v1/audio/speech
  Voices: GET/POST /v1/voices, DELETE /v1/voices[/{id}], POST /v1/voices/{id}/preview
"""
from __future__ import annotations

import asyncio
import hmac
import json
import os
import threading
import time

import numpy as np
from fastapi import FastAPI, File, Form, HTTPException, Request, UploadFile, WebSocket, WebSocketDisconnect
from fastapi.responses import JSONResponse, Response

from . import audio, guards
from .pipeline import DirectionPipeline
from .runtime import Runtime


def create_app(rt: Runtime, token: str, on_shutdown=None) -> FastAPI:
    app = FastAPI(title="Cicada engine", docs_url=None, redoc_url=None, openapi_url=None)
    streams: dict[str, DirectionPipeline] = {}

    def check(req_token: str | None) -> None:
        if not token:
            return
        if not req_token or not hmac.compare_digest(req_token.removeprefix("Bearer ").strip(), token):
            raise HTTPException(401, "bad token")

    @app.middleware("http")
    async def auth(request: Request, call_next):
        if request.url.path != "/health":
            try:
                check(request.headers.get("authorization"))
            except HTTPException as e:
                return JSONResponse({"error": e.detail}, status_code=e.status_code)
        return await call_next(request)

    from fastapi import Request as _Req
    from fastapi.exceptions import HTTPException as _HE

    @app.exception_handler(Exception)
    async def any_error(request: _Req, exc: Exception):
        # Never a bare "Internal Server Error": the app shows this text to the user.
        return JSONResponse({"error": f"{type(exc).__name__}: {exc}".splitlines()[0][:400]}, status_code=500)

    def need_ready():
        if rt.state != "ready":
            raise HTTPException(503, f"engine is {rt.state}")

    @app.get("/health")
    async def health():
        return {"ok": True, "state": rt.state, "pid": os.getpid()}

    @app.get("/v1/status")
    async def status():
        return rt.status()

    @app.post("/v1/load")
    async def load(body: dict):
        mode = body.get("mode", "balanced")
        if mode not in ("ultra_fast", "balanced", "max_quality"):
            raise HTTPException(400, "unknown mode")
        return await asyncio.to_thread(rt.load, mode, bool(body.get("tts", True)))

    @app.post("/v1/unload")
    async def unload():
        for s in list(streams.values()):
            s.close()
        streams.clear()
        await asyncio.to_thread(rt.unload)
        return {"ok": True}

    @app.get("/v1/metrics")
    async def metrics():
        m = rt.metrics.summary()
        m["telemetry"] = await asyncio.to_thread(rt.telemetry)
        m["lanes"] = rt.sched.stats() if rt.sched else {}
        m["streams"] = {k: {"level": round(v.level, 4), "backlog_s": v.playback_backlog,
                            "speaking": v.in_speech} for k, v in streams.items()}
        return m

    @app.post("/v1/metrics/reset")
    async def metrics_reset():
        rt.metrics.reset()
        return {"ok": True}

    @app.post("/shutdown")
    async def shutdown():
        for s in list(streams.values()):
            s.close()
        streams.clear()
        await asyncio.to_thread(rt.unload)
        if on_shutdown:
            threading.Timer(0.2, on_shutdown).start()
        return {"ok": True}

    # ---- OpenAI-compatible ---------------------------------------------------------------------
    @app.get("/v1/models")
    async def models():
        st = rt.status()["models"]
        ids = [m for m in (st.get("asr"), st.get("mt"), st.get("tts")) if m]
        return {"object": "list", "data": [{"id": i, "object": "model", "owned_by": "local"} for i in ids]}

    @app.post("/v1/chat/completions")
    async def chat(body: dict):
        need_ready()
        msgs = body.get("messages") or []
        primary = rt.translator.primary
        t0 = time.perf_counter()
        if hasattr(primary, "chat"):
            text = await asyncio.to_thread(primary.chat, msgs, int(body.get("max_tokens") or 512))
            text = guards.clean_reply(text) if body.get("cicada_clean", True) else text
        else:
            # Translation-only engine: translate the last user message (Cicada's translate call).
            tr = body.get("cicada_translate") or {}
            src, tgt = tr.get("source", "ru"), tr.get("target", "en")
            last = next((m.get("content", "") for m in reversed(msgs) if m.get("role") == "user"), "")
            res = await asyncio.to_thread(rt.translator.translate, str(last), src, tgt, "api")
            text = res.text
        return {"id": f"chatcmpl-{int(time.time()*1000)}", "object": "chat.completion", "created": int(time.time()),
                "model": getattr(primary, "name", "local"),
                "choices": [{"index": 0, "message": {"role": "assistant", "content": text}, "finish_reason": "stop"}],
                "usage": {"prompt_tokens": 0, "completion_tokens": 0, "total_tokens": 0},
                "cicada_seconds": round(time.perf_counter() - t0, 3)}

    @app.post("/v1/audio/transcriptions")
    async def transcriptions(file: UploadFile = File(...), language: str | None = Form(None),
                             model: str | None = Form(None), prompt: str | None = Form(None),
                             response_format: str = Form("json")):
        need_ready()
        x, sr = audio.read_wav(await file.read())
        x = audio.resample(x, sr, 16000)
        r = await asyncio.to_thread(rt.asr.transcribe, x, language, prompt, 2)
        text = r.text if not guards.is_hallucination(r.text) else ""
        if response_format == "text":
            return Response(text, media_type="text/plain")
        return {"text": text, "language": r.language, "duration": len(x) / 16000,
                "avg_logprob": r.avg_logprob, "no_speech_prob": r.no_speech_prob}

    @app.post("/v1/audio/speech")
    async def speech(body: dict):
        need_ready()
        text = str(body.get("input", "")).strip()
        if not text:
            raise HTTPException(400, "empty input")
        lang = body.get("language") or ("ru" if guards.script_ok(text, "ru") else "en")
        voice = rt.voices.get(body.get("voice") or "me")
        if voice is None or getattr(rt.tts, "name", "") == "system":
            raise HTTPException(404, "voice not found or no neural TTS installed")
        x = await asyncio.to_thread(rt.tts.synthesize, text, lang, voice, float(body.get("speed", 1.0)),
                                    float(body.get("pitch", 0.0)))
        if body.get("response_format") == "pcm":
            return Response(audio.float_to_pcm16(x), media_type="audio/L16;rate=24000")
        return Response(audio.wav_bytes(x, rt.tts.rate), media_type="audio/wav")

    # ---- voices -----------------------------------------------------------------------------------
    @app.get("/v1/voices")
    async def voices():
        folder = os.path.join(rt.data_dir, "voices")
        ids = sorted({f.rsplit(".", 1)[0] for f in os.listdir(folder) if f.endswith((".pt", ".wav"))}) if os.path.isdir(folder) else []
        return {"voices": ids}

    @app.post("/v1/voices")
    async def create_voice(file: UploadFile = File(...), id: str = Form(...), transcript: str | None = Form(None)):
        need_ready()
        x, sr = audio.read_wav(await file.read())
        if len(x) < sr * 3:
            raise HTTPException(400, "reference too short: record at least 3 seconds")
        x16 = audio.resample(x, sr, 16000)
        if not transcript:
            r = await asyncio.to_thread(rt.asr.transcribe, x16, None, None, 2)
            transcript = r.text
        if getattr(rt.tts, "name", "") == "system":
            # No neural voice right now: keep the consented recording so the profile is built
            # automatically as soon as a neural voice loads (next START), and say why.
            await asyncio.to_thread(rt.voices.create, id, x16, 16000, transcript or None, False, True)
            with rt.voices.lock:
                rt.voices.voices.pop(id, None)
            return {"id": id, "mode": "pending", "seconds": round(len(x16) / 16000, 1), "transcript": transcript,
                    "build_ms": 0, "pending": True,
                    "reason": getattr(rt, "tts_reason", "") or "no neural voice is loaded"}
        v = await asyncio.to_thread(rt.voices.create, id, x16, 16000, transcript or None, True, True)
        return {"id": id, "mode": v.mode, "seconds": round(v.seconds, 1), "transcript": transcript,
                "build_ms": round(getattr(v, "build_seconds", 0) * 1000)}

    @app.post("/v1/voices/{vid}/preview")
    async def preview(vid: str, body: dict):
        need_ready()
        v = rt.voices.get(vid)
        if v is None:
            raise HTTPException(404, "no such voice")
        text = body.get("text") or "Hello! This is how my translated voice sounds."
        lang = body.get("language", "en")
        x = await asyncio.to_thread(rt.tts.synthesize, text, lang, v, float(body.get("speed", 1.0)), float(body.get("pitch", 0.0)))
        headers = {}
        ref_b64 = body.get("reference_wav_path")
        if ref_b64 and os.path.exists(ref_b64) and hasattr(rt.tts, "similarity"):
            ref, rsr = audio.read_wav(ref_b64)
            sim = await asyncio.to_thread(rt.tts.similarity, ref, rsr, x, rt.tts.rate)
            headers["X-Voice-Similarity"] = f"{sim:.3f}"
        return Response(audio.wav_bytes(x, rt.tts.rate), media_type="audio/wav", headers=headers)

    @app.delete("/v1/voices/{vid}")
    async def delete_voice(vid: str):
        ok = rt.voices.delete(vid) if rt.voices else False
        return {"deleted": ok}

    @app.delete("/v1/voices")
    async def delete_all_voices():
        folder = os.path.join(rt.data_dir, "voices")
        n = 0
        if rt.voices:
            n = rt.voices.delete_all()
        elif os.path.isdir(folder):
            for f in os.listdir(folder):
                if f.endswith(".pt"):
                    os.remove(os.path.join(folder, f))
                    n += 1
        return {"deleted": n}

    # ---- streaming --------------------------------------------------------------------------------
    @app.websocket("/v1/stream")
    async def stream(ws: WebSocket):
        q = ws.query_params
        try:
            check(q.get("token"))
        except HTTPException:
            await ws.close(code=4401)
            return
        if rt.state != "ready":
            await ws.close(code=4503)
            return
        await ws.accept()
        name = q.get("dir", "out")
        src, tgt = q.get("src", "ru" if name == "out" else "en"), q.get("tgt", "en" if name == "out" else "ru")
        loop = asyncio.get_running_loop()
        outq: asyncio.Queue = asyncio.Queue(maxsize=2000)

        def put(item):
            try:
                outq.put_nowait(item)
            except asyncio.QueueFull:
                pass

        def emit(ev: dict):
            ev["t"] = time.time()
            loop.call_soon_threadsafe(put, ("text", json.dumps(ev, ensure_ascii=False)))

        def emit_audio(seg: int, seq: int, pcm: bytes):
            loop.call_soon_threadsafe(put, ("bytes", audio.pack_audio_frame(seg, seq, pcm)))

        if name in streams:
            streams[name].close()
        pipe = DirectionPipeline(name, src, tgt, rt.sched, rt.asr, rt.translator, rt.tts, rt.voices, rt.metrics,
                                 rt.feedback, emit, emit_audio, mode=q.get("mode", rt.mode or "balanced"),
                                 voice_id=q.get("voice") or None, auto_voice=q.get("auto_voice", "1") == "1",
                                 speak=q.get("speak", "1") == "1", speed=_num(q.get("speed"), 1.0), pitch=_num(q.get("pitch"), 0.0))
        streams[name] = pipe
        emit({"type": "ready", "dir": name, "src": src, "tgt": tgt, "vad": pipe.vad.kind})

        async def sender():
            while True:
                kind, data = await outq.get()
                if kind == "text":
                    await ws.send_text(data)
                else:
                    await ws.send_bytes(data)

        send_task = asyncio.create_task(sender())
        try:
            while True:
                msg = await ws.receive()
                if msg.get("type") == "websocket.disconnect":
                    break
                if msg.get("bytes") is not None:
                    x = audio.pcm16_to_float(msg["bytes"])
                    await asyncio.to_thread(pipe.feed, x, time.time())
                elif msg.get("text"):
                    try:
                        c = json.loads(msg["text"])
                    except ValueError:
                        continue
                    t = c.get("type")
                    if t == "backlog":
                        pipe.set_backlog(float(c.get("seconds", 0)))
                    elif t == "gate":
                        pipe.gate(float(c.get("seconds", 0)))
                    elif t == "flush":
                        await asyncio.to_thread(pipe.flush)
                    elif t == "pause":
                        pipe.paused = bool(c.get("on"))
                    elif t == "voice":
                        pipe.voice_id = c.get("voice") or None
        except WebSocketDisconnect:
            pass
        finally:
            pipe.close()
            if streams.get(name) is pipe:
                del streams[name]
            send_task.cancel()

    return app


def _num(v, default: float) -> float:
    try:
        return float(v) if v is not None else default
    except ValueError:
        return default
