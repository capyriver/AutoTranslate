"""Hardware detection and live GPU/CPU telemetry (real readings only; None when unavailable)."""
from __future__ import annotations

import os
import platform
import shutil
import subprocess
import sys


def _no_window() -> dict:
    if sys.platform == "win32":
        return {"creationflags": 0x08000000}  # CREATE_NO_WINDOW: never flash a console
    return {}


def nvidia_smi(query: str) -> list[list[str]] | None:
    exe = shutil.which("nvidia-smi")
    if not exe and sys.platform == "win32":
        cand = os.path.join(os.environ.get("SystemRoot", r"C:\Windows"), "System32", "nvidia-smi.exe")
        exe = cand if os.path.exists(cand) else None
    if not exe:
        return None
    try:
        out = subprocess.run([exe, f"--query-gpu={query}", "--format=csv,noheader,nounits"],
                             capture_output=True, text=True, timeout=4, **_no_window()).stdout
        return [[c.strip() for c in line.split(",")] for line in out.strip().splitlines() if line.strip()]
    except Exception:
        return None


class Nvml:
    """pynvml when available (cheap, no process spawn); nvidia-smi otherwise."""

    def __init__(self):
        self.h = None
        try:
            import pynvml  # type: ignore
            pynvml.nvmlInit()
            self.nv = pynvml
            self.h = pynvml.nvmlDeviceGetHandleByIndex(0)
        except Exception:
            self.nv = None

    def sample(self) -> dict | None:
        if self.h is not None:
            try:
                nv = self.nv
                mem = nv.nvmlDeviceGetMemoryInfo(self.h)
                util = nv.nvmlDeviceGetUtilizationRates(self.h)
                return {
                    "gpu_util": util.gpu,
                    "gpu_temp_c": nv.nvmlDeviceGetTemperature(self.h, 0),
                    "vram_used_mb": mem.used // 2**20,
                    "vram_total_mb": mem.total // 2**20,
                }
            except Exception:
                pass
        rows = nvidia_smi("utilization.gpu,temperature.gpu,memory.used,memory.total")
        if not rows:
            return None
        u, t, used, total = rows[0][:4]
        return {"gpu_util": _num(u), "gpu_temp_c": _num(t), "vram_used_mb": _num(used), "vram_total_mb": _num(total)}


def _num(s):
    try:
        return float(s)
    except Exception:
        return None


def detect() -> dict:
    info = {
        "os": platform.platform(),
        "python": platform.python_version(),
        "cpu": platform.processor() or platform.machine(),
        "cpu_count": os.cpu_count(),
        "ram_mb": None,
        "cuda": False,
        "gpu": None,
        "vram_total_mb": None,
        "driver": None,
        "compute_capability": None,
    }
    try:
        import psutil  # type: ignore
        info["ram_mb"] = psutil.virtual_memory().total // 2**20
    except Exception:
        pass
    rows = nvidia_smi("name,memory.total,driver_version,compute_cap")
    if rows:
        name, mem, drv, cc = (rows[0] + [None] * 4)[:4]
        info.update(gpu=name, vram_total_mb=_num(mem), driver=drv, compute_capability=cc)
    try:
        import torch  # type: ignore
        if torch.cuda.is_available():
            info["cuda"] = True
            info["gpu"] = info["gpu"] or torch.cuda.get_device_name(0)
            info["vram_total_mb"] = info["vram_total_mb"] or torch.cuda.get_device_properties(0).total_memory // 2**20
            info["torch_cuda"] = torch.version.cuda
    except Exception:
        pass
    try:
        import ctranslate2  # type: ignore
        info["ct2_cuda_devices"] = ctranslate2.get_cuda_device_count()
    except Exception:
        info["ct2_cuda_devices"] = 0
    return info


# Approximate resident VRAM per component (MB), measured with torch.cuda.max_memory_allocated /
# nvidia-smi deltas on the reference configs; used to plan which models fit before loading them.
VRAM_MB = {
    "whisper-large-v3-turbo:int8_float16": 1100,
    "whisper-medium:int8_float16": 900,
    "whisper-small:int8_float16": 400,
    "qwen3-4b-q4_k_m:ctx2048": 3000,
    "qwen2.5-3b-q4_k_m:ctx2048": 2400,
    "opus-mt:int8": 200,
    "qwen3-tts-0.6b:fp16": 2300,
    "cuda-context": 500,
}


def usable_vram_mb(info: dict) -> float | None:
    """What we may plan with: free VRAM right now (Windows, the browser and the display use some),
    capped by 90 % of the total; falls back to the total when free memory can't be read."""
    total = info.get("vram_total_mb")
    rows = nvidia_smi("memory.free")
    free = _num(rows[0][0]) if rows else None
    if total and free:
        return min(total * 0.9, free - 300) / 0.9   # plan() applies the 90 % margin itself
    return total


def plan(mode: str, vram_mb: float | None, cuda: bool) -> dict:
    """Pick components for a mode so the total fits in VRAM with a 10 % margin."""
    if not cuda or not vram_mb:
        # Neural voice cloning runs ~5x slower than real time on a laptop CPU (measured), so
        # without a GPU the Windows voice speaks unless explicitly forced (tests, patient users).
        neural = os.environ.get("CICADA_FORCE_NEURAL_TTS") == "1"
        return {"asr": "whisper-small", "asr_device": "cpu", "mt": "opus-mt", "llm": None,
                "tts_device": "cpu" if neural else "system", "tts": "qwen" if neural else "fast", "fast_device": "cpu",
                "note": "No CUDA GPU: CPU models; translation by opus-mt; " + ("Qwen3-TTS on CPU (slow)" if neural else "fast cloned voice (Piper + OpenVoice) on CPU")}
    budget = vram_mb * 0.9 - VRAM_MB["cuda-context"]
    asr = "whisper-large-v3-turbo"
    llm = None if mode == "ultra_fast" else "qwen3-4b"
    need = VRAM_MB[f"{asr}:int8_float16"] + VRAM_MB["qwen3-tts-0.6b:fp16"] + VRAM_MB["opus-mt:int8"]
    if llm:
        need += VRAM_MB["qwen3-4b-q4_k_m:ctx2048"]
    # Qwen2.5-3B is not a fallback: the benchmark rejected it (mixed scripts, Chinese tokens).
    if need > budget and llm:
        llm = None
        need -= VRAM_MB["qwen3-4b-q4_k_m:ctx2048"]
    if need > budget:
        asr = "whisper-medium"
        need += VRAM_MB["whisper-medium:int8_float16"] - VRAM_MB["whisper-large-v3-turbo:int8_float16"]
    # ULTRA FAST speaks with the fast voice (Piper + OpenVoice, ~0.2 GB); the others use Qwen3-TTS
    # when it fits, else the fast voice (never the slow CPU Qwen path).
    if mode == "ultra_fast":
        need += 200 - VRAM_MB["qwen3-tts-0.6b:fp16"]
        tts, tts_device = "fast", "cuda"
    else:
        tts = "qwen" if need <= budget else "fast"
        tts_device = "cuda" if need <= budget else "system"
    fast_device = "cuda" if need <= budget else "cpu"
    return {"asr": asr, "asr_device": "cuda", "mt": "llm" if llm else "opus-mt", "llm": llm,
            "tts_device": tts_device, "tts": tts, "fast_device": fast_device,
            "vram_planned_mb": int(need), "vram_budget_mb": int(budget)}


def recommend_mode(info: dict, bench: dict | None = None) -> str:
    """ULTRA FAST without a capable GPU or when measured synthesis is slow; BALANCED otherwise."""
    if not info.get("cuda"):
        return "ultra_fast"
    if bench:
        rtf = bench.get("tts_rtf")
        e2e = bench.get("e2e_p95_ms")
        if rtf and rtf > 0.8:
            return "ultra_fast"
        if e2e and e2e > 2000:
            return "ultra_fast"
        if (info.get("vram_total_mb") or 0) >= 11000 and e2e and e2e < 900:
            return "max_quality"
    return "balanced" if (info.get("vram_total_mb") or 0) >= 7000 else "ultra_fast"
