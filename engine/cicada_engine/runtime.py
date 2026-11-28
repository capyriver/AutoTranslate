"""The engine's resident state: models loaded once per START, warmed up, unloaded at STOP.

Model files live under one folder (CICADA_MODELS):
  asr/whisper-large-v3-turbo  asr/whisper-medium  asr/whisper-small        (CTranslate2)
  mt/opus-mt-ru-en  mt/opus-mt-en-ru                                       (CTranslate2)
  llm/Qwen3-4B-Instruct-2507-Q4_K_M.gguf  llm/qwen2.5-3b-instruct-q4_k_m.gguf
  tts/Qwen3-TTS-12Hz-0.6B-Base
  bin/llama-server(.exe)                                                    (optional)
"""
from __future__ import annotations

import gc
import os
import socket
import subprocess
import sys
import threading
import time
import urllib.request

import numpy as np

from . import hw
from .metrics import Metrics
from .mt import LlamaMT, MarianMT, Translator
from .pipeline import FeedbackGuard
from .scheduler import Scheduler
from .tts import QwenTTS, SilentFallbackTTS, VoiceBank

LLM_FILES = {
    "qwen3-4b": "Qwen3-4B-Instruct-2507-Q4_K_M.gguf",
    "qwen2.5-3b": "qwen2.5-3b-instruct-q4_k_m.gguf",
}


class CudaFault(RuntimeError):
    """The GPU faulted (launch failure, illegal access, TDR): this process's CUDA context is gone."""


def is_cuda_fault(e: BaseException) -> bool:
    s = f"{type(e).__name__}: {e}".lower()
    return any(k in s for k in ("unspecified launch failure", "illegal memory access", "cuda error", "cudnn_status",
                                "cublas_status", "device-side assert", "misaligned address", "launch timed out"))


def is_oom(e: BaseException) -> bool:
    s = f"{type(e).__name__}: {e}".lower()
    return "out of memory" in s or "cuda_error_out_of_memory" in s or "cublas_status_alloc_failed" in s


class Runtime:
    def __init__(self, models_dir: str, data_dir: str, force_cpu: bool = False):
        self.models_dir, self.data_dir = models_dir, data_dir
        self.force_cpu = force_cpu
        self.metrics = Metrics()
        self.feedback = FeedbackGuard()
        self.sched: Scheduler | None = None
        self.asr = self.translator = self.tts = self.voices = None
        self.llama_proc: subprocess.Popen | None = None
        self.state = "idle"
        self.progress: list[dict] = []
        self.mode = None
        self.plan: dict = {}
        self.errors: list[str] = []
        self.error_kind: str | None = None
        self.tts_reason = ""
        # Safe GPU mode (after a CUDA fault): recognition and translation stay on the GPU, the voice
        # is the Windows one. CICADA_SAFE_GPU=1 is set by the app when it restarts the engine.
        self.safe_gpu = os.environ.get("CICADA_SAFE_GPU") == "1"
        self.lock = threading.Lock()
        self.hw = hw.detect()
        if force_cpu:
            self.hw["cuda"] = False
        self.nvml = hw.Nvml()

    def p(self, *parts) -> str:
        return os.path.join(self.models_dir, *parts)

    def _step(self, step: str, status: str, detail: str = "") -> None:
        self.progress.append({"step": step, "status": status, "detail": detail, "t": time.time()})
        if step == "tts" and status in ("skip", "error"):
            self.tts_reason = detail
        print(f"[{step}] {status} {detail}", file=sys.stderr, flush=True)

    # ---------------------------------------------------------------------------------------------
    def load(self, mode: str = "balanced", tts: bool = True) -> dict:
        with self.lock:
            if self.state == "ready" and self.mode == mode:
                return self.status()
            self.unload_locked()
            self.state, self.mode, self.progress, self.errors, self.error_kind = "loading", mode, [], [], None
            self.tts_reason = ""
            self.sched = Scheduler(on_error=self._lane_error)
            cuda = bool(self.hw.get("cuda")) and not self.force_cpu
            self.plan = hw.plan(mode, hw.usable_vram_mb(self.hw), cuda)
            if self.safe_gpu and self.plan.get("tts_device") not in (None, "system"):
                self.plan["tts_device"] = "system"
                self.plan["note"] = "safe GPU mode after a CUDA fault: Windows voice"
            self._step("plan", "done", str(self.plan))
            try:
                self._load_asr()
                self._load_mt()
                if tts:
                    self._load_tts()
                else:
                    self.tts = SilentFallbackTTS()
                self.voices = VoiceBank(self.tts, os.path.join(self.data_dir, "voices"))
                self._warmup()
                self.state = "ready"
            except Exception as e:  # noqa: BLE001
                self.errors.append(f"{type(e).__name__}: {e}")
                self.state = "error"
                self.error_kind = "cuda_fault" if isinstance(e, CudaFault) or is_cuda_fault(e) else "load"
                self._step("load", "error", str(e))
            return self.status()

    def _load_asr(self) -> None:
        from .asr import WhisperAsr
        order = [self.plan["asr"], "whisper-medium", "whisper-small"]
        device = self.plan["asr_device"]
        for name in dict.fromkeys(order):
            path = self.p("asr", name)
            if not os.path.isdir(path):
                self._step("asr", "skip", f"{name} not installed")
                continue
            try:
                self._step("asr", "loading", f"{name} on {device}")
                self.asr = WhisperAsr(path, device=device, beam_size=1,
                                      cpu_threads=0 if device == "cuda" else max(1, (os.cpu_count() or 4) // 2))
                self.asr.label = name
                self._step("asr", "done", f"{name} ({self.asr.device}, {self.asr.compute_type})")
                return
            except Exception as e:  # noqa: BLE001
                self._step("asr", "error", f"{name}: {e}")
                if device == "cuda" and is_oom(e):
                    continue
                if device == "cuda":
                    device = "cpu"
                    continue
        raise RuntimeError("No speech recognition model could be loaded")

    def _load_mt(self) -> None:
        dev = "cuda" if self.plan.get("asr_device") == "cuda" else "cpu"
        marian = None
        dirs = {"ru-en": self.p("mt", "opus-mt-ru-en"), "en-ru": self.p("mt", "opus-mt-en-ru")}
        if all(os.path.isdir(d) for d in dirs.values()):
            try:
                marian = MarianMT(dirs, device=dev, compute_type="int8_float16" if dev == "cuda" else "int8")
                self._step("mt", "done", f"opus-mt ({dev})")
            except Exception as e:  # noqa: BLE001
                self._step("mt", "error", f"opus-mt: {e}")
                marian = MarianMT(dirs, device="cpu", compute_type="int8")
        llm = None
        if self.plan.get("llm"):
            llm = self._load_llm(self.plan["llm"])
        if llm is None and marian is None:
            raise RuntimeError("No translation model installed")
        routes = {}
        if llm is not None and marian is not None:
            routes = {"ru-en": (llm, marian), "en-ru": (marian, llm)}
        self.translator = Translator(llm or marian, marian if llm else None, routes=routes)

    def _load_llm(self, name: str):
        f = self.p("llm", LLM_FILES[name])
        if not os.path.exists(f):
            self._step("llm", "skip", f"{name} not installed")
            return None
        gpu = self.plan.get("asr_device") == "cuda"
        server = self._llama_server_binary()
        try:
            if server:
                url = self._start_llama_server(server, f, gpu)
                m = LlamaMT(server_url=url, name=name)
                # The first request compiles CUDA kernels and fills caches: give it time once, here,
                # so warm-up and real sentences use the normal short timeout.
                self._step("llm", "loading", f"{name}: first run on the GPU…")
                t0 = time.perf_counter()
                m.chat([{"role": "user", "content": "Hi"}], max_tokens=4, timeout=240)
                self._step("llm", "done", f"{name} via llama-server ({'cuda' if gpu else 'cpu'}), first run {time.perf_counter() - t0:.1f} s")
                return m
            self._step("llm", "loading", f"{name} in-process")
            m = LlamaMT(model_path=f, n_gpu_layers=-1 if gpu else 0, name=name)
            self._step("llm", "done", f"{name} in-process ({'cuda' if gpu else 'cpu'})")
            return m
        except Exception as e:  # noqa: BLE001
            self._step("llm", "error", f"{name}: {e}")
            self._stop_llama_server()
            return None

    def _llama_server_binary(self) -> str | None:
        exe = "llama-server.exe" if sys.platform == "win32" else "llama-server"
        env = os.environ.get("CICADA_LLAMA_SERVER")
        for c in [env, self.p("bin", exe)]:
            if c and os.path.exists(c):
                return c
        # Release zips differ in layout (flat or one folder deep).
        for root, _, files in os.walk(self.p("bin")):
            if exe in files:
                return os.path.join(root, exe)
        return None

    def _start_llama_server(self, exe: str, model: str, gpu: bool) -> str:
        with socket.socket() as s:
            s.bind(("127.0.0.1", 0))
            port = s.getsockname()[1]
        args = [exe, "-m", model, "--host", "127.0.0.1", "--port", str(port), "-c", "2048", "-np", "1",
                "-ngl", "99" if gpu else "0", "--no-webui", "-fa", "on", "--temp", "0", "--log-disable"]
        kw = {"creationflags": 0x08000000} if sys.platform == "win32" else {}  # CREATE_NO_WINDOW
        self.llama_proc = subprocess.Popen(args, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                                           cwd=os.path.dirname(exe), **kw)
        url = f"http://127.0.0.1:{port}"
        deadline = time.time() + 120
        while time.time() < deadline:
            if self.llama_proc.poll() is not None:
                raise RuntimeError(f"llama-server exited with {self.llama_proc.returncode}")
            try:
                with urllib.request.urlopen(url + "/health", timeout=1) as r:
                    if r.status == 200:
                        return url
            except Exception:
                time.sleep(0.25)
        raise RuntimeError("llama-server did not become ready")

    def _stop_llama_server(self) -> None:
        p, self.llama_proc = self.llama_proc, None
        if p and p.poll() is None:
            p.terminate()
            try:
                p.wait(5)
            except Exception:
                p.kill()

    def _load_fast_tts(self, device: str) -> bool:
        from .fasttts import FastTTS
        piper, conv = self.p("tts", "piper"), self.p("tts", "openvoice", "converter")
        if not (os.path.isdir(piper) and os.path.exists(os.path.join(conv, "checkpoint.pth"))):
            self._step("tts", "skip", "fast voice (Piper + OpenVoice) not installed")
            return False
        try:
            self._step("tts", "loading", f"fast voice (Piper + OpenVoice) on {device}")
            self.tts = FastTTS(piper, conv, device="cuda:0" if device == "cuda" else "cpu")
            self._step("tts", "done", f"fast voice ({device})")
            return True
        except Exception as e:  # noqa: BLE001
            self._step("tts", "error", f"fast voice: {e}")
            if device == "cuda" and not is_cuda_fault(e):
                return self._load_fast_tts("cpu")
            return False

    def _load_tts(self) -> None:
        plan = self.plan
        # Safe GPU mode (after a CUDA fault) and CPU-only machines: the fast voice runs on the CPU
        # faster than real time, so they still get a cloned voice instead of Windows' one.
        if self.safe_gpu or plan.get("tts") == "fast" or plan.get("tts_device") == "system":
            device = "cpu" if self.safe_gpu or plan.get("asr_device") != "cuda" else plan.get("fast_device", "cpu")
            if self._load_fast_tts(device):
                return
            self._step("tts", "fallback", "the Windows voice speaks")
            self.tts = SilentFallbackTTS()
            return
        path = self.p("tts", "Qwen3-TTS-12Hz-0.6B-Base")
        if not os.path.isdir(path):
            if not self._load_fast_tts(plan.get("fast_device", "cpu")):
                self.tts = SilentFallbackTTS()
            return
        device = "cuda:0" if plan.get("tts_device") == "cuda" else "cpu"
        try:
            self._step("tts", "loading", f"Qwen3-TTS on {device}")
            self.tts = QwenTTS(path, device=device)
            self._step("tts", "done", f"Qwen3-TTS ({device})")
        except Exception as e:  # noqa: BLE001
            self._step("tts", "error", str(e))
            if is_oom(e):
                self._free_cuda()
            if not self._load_fast_tts("cpu"):
                self.tts = SilentFallbackTTS()

    def _warmup(self) -> None:
        """Run each model once so the first real sentence doesn't pay for kernel compilation.
        A part that fails is degraded, not fatal: slow LLM -> opus-mt, broken GPU synthesis ->
        reported as `cuda_fault` (the CUDA context is unusable after such an error, so the app
        restarts the engine in safe mode rather than limping on in this process)."""
        t0 = time.perf_counter()
        rng = np.random.default_rng(0)
        noise = (rng.standard_normal(16000) * 0.003).astype(np.float32)
        self.asr.transcribe(noise, "en")
        self._step("warmup", "asr", f"{(time.perf_counter() - t0) * 1000:.0f} ms")
        t1 = time.perf_counter()
        try:
            r = self.translator.translate("Привет, как дела?", "ru", "en", stream_id="warmup")
            self._step("warmup", "mt", f"{(time.perf_counter() - t1) * 1000:.0f} ms -> {r.text}")
        except Exception as e:  # noqa: BLE001
            self._step("warmup", "mt", f"LLM failed ({type(e).__name__}: {e}); using opus-mt only")
            self._drop_llm()
        finally:
            self.translator.reset("warmup")
        if not isinstance(self.tts, SilentFallbackTTS):
            t2 = time.perf_counter()
            try:
                # Any voice works for warm-up: a short synthetic vowel-like tone gives an x-vector.
                t = np.arange(24000) / 24000
                tone = (0.1 * np.sin(2 * np.pi * 140 * t) * (1 + 0.5 * np.sin(2 * np.pi * 3 * t))).astype(np.float32)
                v = self.tts.make_voice(tone, 24000, None, "warmup")
                self.tts.synthesize("Hello.", "en", v)
                self._step("warmup", "tts", f"{(time.perf_counter() - t2) * 1000:.0f} ms")
            except Exception as e:  # noqa: BLE001
                msg = f"{type(e).__name__}: {e}"
                self._step("warmup", "tts", "failed: " + msg)
                self.tts_reason = "fast voice warm-up failed: " + msg.splitlines()[0]
                if is_cuda_fault(e):
                    raise CudaFault("voice synthesis on the GPU failed: " + msg.splitlines()[0]) from e
                self.tts = SilentFallbackTTS()
                self.voices = VoiceBank(self.tts, os.path.join(self.data_dir, "voices"))

    def _drop_llm(self) -> None:
        tr = self.translator
        marian = tr.fallback if tr.fallback is not None else tr.primary
        self._stop_llama_server()
        self.translator = Translator(marian, None)

    def _lane_error(self, lane: str, e: BaseException) -> None:
        self.errors.append(f"{lane}: {type(e).__name__}: {e}")
        self.errors = self.errors[-20:]
        if is_oom(e):
            self.metrics.count("cuda_oom")
            self._free_cuda()

    def _free_cuda(self) -> None:
        gc.collect()
        try:
            import torch  # type: ignore
            if torch.cuda.is_available():
                torch.cuda.empty_cache()
        except Exception:
            pass

    # ---------------------------------------------------------------------------------------------
    def unload(self) -> None:
        with self.lock:
            self.unload_locked()

    def unload_locked(self) -> None:
        if self.sched:
            self.sched.close()
        self.sched = None
        self._stop_llama_server()
        self.asr = self.translator = self.tts = self.voices = None
        self._free_cuda()
        self.state = "idle"

    def status(self) -> dict:
        return {
            "state": self.state, "mode": self.mode, "plan": self.plan, "progress": self.progress,
            "error_kind": self.error_kind, "safe_gpu": self.safe_gpu, "tts_reason": self.tts_reason,
            "errors": self.errors[-5:], "hardware": self.hw,
            "models": {
                "asr": getattr(self.asr, "label", None),
                "asr_device": getattr(self.asr, "device", None),
                "mt": getattr(getattr(self.translator, "primary", None), "name", None),
                "mt_fallback": getattr(getattr(self.translator, "fallback", None), "name", None),
                "mt_routes": {k: [getattr(m, "name", None) for m in v] for k, v in getattr(self.translator, "routes", {}).items()},
                "tts": getattr(self.tts, "name", None),
                "tts_device": getattr(self.tts, "device", None),
            },
        }

    def telemetry(self) -> dict:
        out = {"gpu": self.nvml.sample()}
        try:
            import psutil  # type: ignore
            proc = psutil.Process()
            out["cpu_percent"] = psutil.cpu_percent(interval=None)
            out["ram_used_mb"] = psutil.virtual_memory().used // 2**20
            out["ram_total_mb"] = psutil.virtual_memory().total // 2**20
            out["engine_rss_mb"] = proc.memory_info().rss // 2**20
        except Exception:
            pass
        try:
            import torch  # type: ignore
            if torch.cuda.is_available():
                out["torch_vram_mb"] = torch.cuda.memory_allocated() // 2**20
        except Exception:
            pass
        out["queues"] = self.sched.depths() if self.sched else {}
        return out
