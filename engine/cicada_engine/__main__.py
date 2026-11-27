"""python -m cicada_engine --port P --models DIR --data DIR --parent-pid PID [--load balanced]

The token is read from the CICADA_ENGINE_TOKEN environment variable (never the command line, which
other processes can read). The engine exits on its own when its parent (Cicada.exe) disappears,
even if the Job Object that normally kills it is somehow missing.
"""
from __future__ import annotations

import argparse
import os
import sys
import threading
import time


def parent_alive(pid: int) -> bool:
    try:
        import psutil  # type: ignore
        return psutil.pid_exists(pid)
    except ImportError:
        if sys.platform == "win32":
            import ctypes
            h = ctypes.windll.kernel32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
            if not h:
                return False
            code = ctypes.c_ulong()
            ctypes.windll.kernel32.GetExitCodeProcess(h, ctypes.byref(code))
            ctypes.windll.kernel32.CloseHandle(h)
            return code.value == 259  # STILL_ACTIVE
        try:
            os.kill(pid, 0)
            return True
        except OSError:
            return False


def register_cuda_dlls() -> list[str]:
    """Windows: CTranslate2 and llama.cpp look for cuBLAS/cuDNN DLLs on the DLL path. torch's CUDA
    wheels ship them (torch/lib, nvidia/*/bin in site-packages); make them findable."""
    added = []
    if sys.platform != "win32":
        return added
    import glob
    import site
    roots = site.getsitepackages() + [site.getusersitepackages()]
    for root in roots:
        for d in [os.path.join(root, "torch", "lib")] + glob.glob(os.path.join(root, "nvidia", "*", "bin")) \
                + glob.glob(os.path.join(root, "ctranslate2")):
            if os.path.isdir(d):
                try:
                    os.add_dll_directory(d)
                    os.environ["PATH"] = d + os.pathsep + os.environ.get("PATH", "")
                    added.append(d)
                except OSError:
                    pass
    return added


def main(argv=None) -> int:
    ap = argparse.ArgumentParser("cicada_engine")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=0)
    ap.add_argument("--models", default=os.environ.get("CICADA_MODELS", "models"))
    ap.add_argument("--data", default=os.environ.get("CICADA_DATA", "data"))
    ap.add_argument("--parent-pid", type=int, default=0)
    ap.add_argument("--cpu", action="store_true", help="never use CUDA")
    ap.add_argument("--load", default="", help="load models for this mode at startup")
    ap.add_argument("--no-tts", action="store_true")
    a = ap.parse_args(argv)

    if a.host not in ("127.0.0.1", "localhost", "::1"):
        print("refusing to bind a non-loopback address", file=sys.stderr)
        return 2
    os.makedirs(a.data, exist_ok=True)
    os.environ.setdefault("HF_HUB_OFFLINE", "1")           # never reach the network at runtime
    os.environ.setdefault("TRANSFORMERS_OFFLINE", "1")
    os.environ.setdefault("HF_HUB_DISABLE_TELEMETRY", "1")
    os.environ.setdefault("TOKENIZERS_PARALLELISM", "false")
    os.environ["NO_PROXY"] = os.environ["no_proxy"] = "127.0.0.1,localhost,::1"  # local calls never via a proxy
    register_cuda_dlls()

    import socket

    import uvicorn

    from .runtime import Runtime
    from .server import create_app

    token = os.environ.get("CICADA_ENGINE_TOKEN", "")
    rt = Runtime(a.models, a.data, force_cpu=a.cpu)
    server_ref = {}

    def stop():
        rt.unload()
        s = server_ref.get("server")
        if s:
            s.should_exit = True

    app = create_app(rt, token, on_shutdown=stop)

    if a.parent_pid:
        def watch():
            while True:
                time.sleep(1.0)
                if not parent_alive(a.parent_pid):
                    try:
                        rt.unload()
                    finally:
                        os._exit(0)
        threading.Thread(target=watch, daemon=True, name="parent-watchdog").start()

    sock = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1) if sys.platform != "win32" else None
    sock.bind((a.host, a.port))
    sock.listen(64)  # accept (queue) connections from the moment READY is printed
    port = sock.getsockname()[1]
    if a.load:
        threading.Thread(target=rt.load, args=(a.load, not a.no_tts), daemon=True).start()
    print(f"CICADA_ENGINE_READY {port}", flush=True)
    config = uvicorn.Config(app, log_level="warning", ws="websockets", ws_max_size=2**22, access_log=False,
                            lifespan="off", timeout_keep_alive=30)
    server = uvicorn.Server(config)
    server_ref["server"] = server
    try:
        server.run(sockets=[sock])
    finally:
        rt.unload()
    return 0


if __name__ == "__main__":
    sys.exit(main())
