"""Machine translation backends.

- `LlamaMT`: an instruction model (Qwen3-4B-Instruct-2507 Q4_K_M by default) through llama.cpp,
  either in-process (llama-cpp-python) or via a private `llama-server` child process speaking the
  OpenAI chat API. Greedy decoding, no thinking, short max_tokens, context of earlier fragments.
- `MarianMT`: Helsinki-NLP opus-mt ru-en / en-ru converted to CTranslate2: ~30 ms a sentence, used
  by ULTRA FAST and as the fallback when VRAM is short or the LLM's reply fails validation.
Every reply goes through `guards.validate`; a rejected LLM reply falls back to Marian rather than
speaking something the speaker didn't say.
"""
from __future__ import annotations

import json
import os
import time
import urllib.request

from . import guards


class TranslationResult:
    def __init__(self, text: str, backend: str, seconds: float, ok: bool, reason: str = "ok"):
        self.text, self.backend, self.seconds, self.ok, self.reason = text, backend, seconds, ok, reason


class MarianMT:
    """CTranslate2 Marian model directory per direction: {'ru-en': dir, 'en-ru': dir}."""

    def __init__(self, dirs: dict[str, str], device: str = "cpu", compute_type: str = "int8", threads: int = 2):
        import ctranslate2  # type: ignore
        import sentencepiece as spm  # type: ignore
        self.models = {}
        for pair, d in dirs.items():
            tr = ctranslate2.Translator(d, device=device, compute_type=compute_type, intra_threads=threads)
            src = spm.SentencePieceProcessor(model_file=os.path.join(d, "source.spm"))
            tgt = spm.SentencePieceProcessor(model_file=os.path.join(d, "target.spm"))
            self.models[pair] = (tr, src, tgt)
        self.name = "opus-mt"
        self.uses_context = False

    def translate(self, text: str, src: str, tgt: str, context=None) -> TranslationResult:
        t0 = time.perf_counter()
        tr, sp_src, sp_tgt = self.models[f"{src}-{tgt}"]
        tokens = sp_src.encode(text, out_type=str) + ["</s>"]
        res = tr.translate_batch([tokens], beam_size=2, max_decoding_length=256, repetition_penalty=1.1)
        out = sp_tgt.decode([t for t in res[0].hypotheses[0] if t not in ("</s>", "<pad>")])
        out = guards.clean_reply(out)
        ok, why = guards.validate(text, out, tgt)
        return TranslationResult(out, self.name, time.perf_counter() - t0, ok, why)


class LlamaMT:
    """Qwen-style chat model via llama.cpp. `server_url` uses a llama-server child process."""

    def __init__(self, model_path: str | None = None, server_url: str | None = None, n_gpu_layers: int = -1,
                 n_ctx: int = 2048, threads: int = 0, name: str = "qwen3-4b"):
        self.server_url = server_url
        self.name = name
        self.uses_context = True
        self.llm = None
        if server_url is None:
            from llama_cpp import Llama  # type: ignore
            self.llm = Llama(model_path=model_path, n_gpu_layers=n_gpu_layers, n_ctx=n_ctx,
                             n_threads=threads or max(1, (os.cpu_count() or 4) - 1), n_batch=512,
                             verbose=False, flash_attn=True)

    def chat(self, messages: list[dict], max_tokens: int = 160, timeout: float = 30) -> str:
        params = dict(temperature=0.0, top_p=1.0, top_k=1, repeat_penalty=1.05, max_tokens=max_tokens,
                      stop=["</src>", "<src>", "\n\n"])
        if self.llm is not None:
            r = self.llm.create_chat_completion(messages=messages, **params)
            return r["choices"][0]["message"]["content"] or ""
        body = json.dumps({"messages": messages, **params, "cache_prompt": True,
                           "chat_template_kwargs": {"enable_thinking": False}}).encode()
        req = urllib.request.Request(self.server_url.rstrip("/") + "/v1/chat/completions", body,
                                     {"Content-Type": "application/json"})
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return json.loads(resp.read())["choices"][0]["message"]["content"] or ""

    def translate(self, text: str, src: str, tgt: str, context=None) -> TranslationResult:
        t0 = time.perf_counter()
        n_words = len(guards.normalize_words(text))
        reply = self.chat(guards.chat_messages(text, src, tgt, context), max_tokens=min(400, 24 + 4 * n_words))
        out = guards.clean_reply(reply)
        ok, why = guards.validate(text, out, tgt)
        return TranslationResult(out, self.name, time.perf_counter() - t0, ok, why)


class Translator:
    """Per-direction routing (primary + fallback) with per-stream context of recent fragments.

    Routing comes from the benchmark (dist/reports/benchmark-cpu.json, FLEURS): Qwen3-4B is best
    for ru->en (chrF++ 58.2 vs opus-mt 56.0), opus-mt for en->ru (51.8 vs 47.1, and ~15x faster);
    the other model is the fallback when a reply fails validation.
    """

    def __init__(self, primary, fallback=None, context_size: int = 3, routes: dict | None = None):
        self.primary, self.fallback = primary, fallback
        self.routes = routes or {}
        self.context: dict[str, list[tuple[str, str]]] = {}
        self.context_size = context_size

    def route(self, src: str, tgt: str):
        return self.routes.get(f"{src}-{tgt}", (self.primary, self.fallback))

    def uses_context(self, src: str, tgt: str) -> bool:
        return getattr(self.route(src, tgt)[0], "uses_context", False)

    def translate(self, text: str, src: str, tgt: str, stream_id: str = "") -> TranslationResult:
        key = f"{stream_id}:{src}-{tgt}"
        ctx = self.context.get(key, [])
        primary, fallback = self.route(src, tgt)
        res = primary.translate(text, src, tgt, ctx)
        if not res.ok and fallback is not None:
            fb = fallback.translate(text, src, tgt, ctx)
            fb.seconds += res.seconds
            if fb.ok or not res.text:
                fb.reason = f"fallback({res.reason})"
                res = fb
        if res.ok:
            self.context[key] = (ctx + [(text, res.text)])[-self.context_size:]
        return res

    def reset(self, stream_id: str = "") -> None:
        for k in [k for k in self.context if k.startswith(f"{stream_id}:")]:
            del self.context[k]
