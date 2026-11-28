"""Builds Cicada's component manifest and (optionally) the offline package. Run on Windows x64
with CPython 3.12 (CI does this): pip must evaluate dependency markers for Windows.

python packaging/build_package.py --out dist/pkg [--offline] [--opus-ct2 DIR]

Outputs
  <out>/manifest.json                     online manifest (official URLs + SHA-256 + sizes), embedded in CapyTranslate.exe
  <out>/CapyTranslate-Offline-Package/           with --offline: manifest.json + files/<component id>
  <out>/CapyTranslate-Offline-Package.zip.NNN    with --offline --split: the package as one stored zip in <2 GB parts

Every component pins an exact version/revision; Cicada verifies each file's SHA-256 before use.
Sources: python.org (embeddable Python), PyPI / download.pytorch.org / pypi.nvidia.com (wheels),
huggingface.co (models, pinned commit), github.com/ggml-org/llama.cpp (llama-server CUDA build).
"""
from __future__ import annotations

import argparse
import re
import hashlib
import json
import os
import shutil
import subprocess
import sys
import urllib.request
import zipfile

PY_VERSION = "3.12.10"
PY_URL = f"https://www.python.org/ftp/python/{PY_VERSION}/python-{PY_VERSION}-embed-amd64.zip"
HERE = os.path.dirname(os.path.abspath(__file__))

HF_MODELS = [
    # (repo, files filter or None for all useful files, dest dir, group, optional)
    ("mobiuslabsgmbh/faster-whisper-large-v3-turbo", None, "models/asr/whisper-large-v3-turbo", "asr", False),
    ("Systran/faster-whisper-small", None, "models/asr/whisper-small", "asr-cpu", False),
    ("unsloth/Qwen3-4B-Instruct-2507-GGUF", ["Qwen3-4B-Instruct-2507-Q4_K_M.gguf"], "models/llm", "llm", False),
    ("Qwen/Qwen3-TTS-12Hz-0.6B-Base", None, "models/tts/Qwen3-TTS-12Hz-0.6B-Base", "tts", False),
    ("rhasspy/piper-voices", [f"{l}/{c}/{n}/medium/{c}-{n}-medium.onnx{ext}" for l, c, n in
        (("ru", "ru_RU", "denis"), ("ru", "ru_RU", "irina"), ("en", "en_US", "ryan"), ("en", "en_US", "lessac")) for ext in ("", ".json")],
     "models/tts/piper", "fasttts", False),
    ("myshell-ai/OpenVoiceV2", ["converter/checkpoint.pth", "converter/config.json"], "models/tts/openvoice", "fasttts", False),
    ("Helsinki-NLP/opus-mt-ru-en", ["config.json", "pytorch_model.bin", "source.spm", "target.spm", "vocab.json", "tokenizer_config.json", "generation_config.json"], "models/mt-src/opus-mt-ru-en", "mt-src", False),
    ("Helsinki-NLP/opus-mt-en-ru", ["config.json", "pytorch_model.bin", "source.spm", "target.spm", "vocab.json", "tokenizer_config.json", "generation_config.json"], "models/mt-src/opus-mt-en-ru", "mt-src", False),
]
SKIP_SUFFIXES = (".md", ".gitattributes", ".png", ".jpg")
LLAMA_ASSETS = ("-bin-win-cuda-12.4-x64.zip", "cudart-llama-bin-win-cuda-12.4-x64.zip")
LICENSES = {
    "python": "PSF-2.0", "asr": "MIT (Whisper)", "asr-cpu": "MIT (Whisper)", "llm": "Apache-2.0 (Qwen3)",
    "tts": "Apache-2.0 (Qwen3-TTS)", "fasttts": "MIT (Piper voices, OpenVoice V2)", "mt-src": "CC-BY-4.0 (OPUS-MT)", "mt": "CC-BY-4.0 (OPUS-MT)", "llama": "MIT (llama.cpp)",
}


def sha256_file(p: str) -> str:
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 22), b""):
            h.update(b)
    return h.hexdigest()


def fetch(url: str, dest: str) -> None:
    os.makedirs(os.path.dirname(dest), exist_ok=True)
    if os.path.exists(dest):
        return
    req = urllib.request.Request(url, headers={"User-Agent": "cicada-build"})
    with urllib.request.urlopen(req, timeout=600) as r, open(dest + ".part", "wb") as f:
        shutil.copyfileobj(r, f, 1 << 22)
    os.replace(dest + ".part", dest)


def head_size(url: str) -> int:
    try:
        req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "cicada-build"})
        with urllib.request.urlopen(req, timeout=60) as r:
            return int(r.headers.get("Content-Length") or 0)
    except Exception:
        return 0


def cid(*parts: str) -> str:
    return "/".join(p.strip("/") for p in parts)


def python_component(cache: str) -> dict:
    p = os.path.join(cache, os.path.basename(PY_URL))
    fetch(PY_URL, p)
    return {"Id": "runtime/python-embed", "Kind": "zip", "Url": PY_URL, "Sha256": sha256_file(p), "Size": os.path.getsize(p),
            "Dest": "runtime/python", "Group": "core", "License": LICENSES["python"], "_local": p}


def wheel_components() -> tuple[list[dict], list[str]]:
    """Resolve requirements natively (Windows) with pip's report: exact URLs and hashes."""
    report = os.path.join(HERE, "pip-report.json")
    req = os.path.join(HERE, "requirements-windows.txt")
    cmd = [sys.executable, "-m", "pip", "install", "--dry-run", "--ignore-installed", "--quiet", "--report", report,
           "--only-binary=:all:", "--index-url", "https://pypi.org/simple",
           "--extra-index-url", "https://download.pytorch.org/whl/cu124", "-r", req, "pip"]
    subprocess.run(cmd, check=True)
    comps, names = [], []
    for item in json.load(open(report, encoding="utf-8"))["install"]:
        info = item["download_info"]
        url = info["url"]
        sha = info.get("archive_info", {}).get("hashes", {}).get("sha256") or info.get("archive_info", {}).get("hash", "").split("=")[-1]
        fname = url.split("/")[-1].split("#")[0]
        fname = urllib.request.unquote(fname)
        name, version = item["metadata"]["name"], item["metadata"]["version"]
        names.append(f"{name}=={version}")
        comps.append({"Id": cid("wheels", fname), "Kind": "wheel", "Url": url.split("#")[0], "Sha256": sha, "Size": head_size(url.split("#")[0]),
                      "Dest": f"runtime/wheels/{fname}", "Group": "core", "License": item["metadata"].get("license_expression") or ""})
    # Indexes that don't publish a sha256 (or publish another algorithm): download once and hash.
    cache = os.path.join(HERE, ".cache", "wheels")
    for c in comps:
        if not re.fullmatch(r"[0-9a-f]{64}", c["Sha256"] or ""):
            p = os.path.join(cache, c["Id"].split("/")[-1])
            fetch(c["Url"], p)
            c["Sha256"], c["Size"] = sha256_file(p), os.path.getsize(p)
            print(f"hashed locally: {c['Id']}")
    return comps, [n for n in names if not n.lower().startswith("pip==")]


def hf_components() -> list[dict]:
    from huggingface_hub import HfApi
    api = HfApi()
    comps = []
    for repo, files, dest, group, optional in HF_MODELS:
        info = api.model_info(repo, files_metadata=True)
        rev = info.sha
        for s in info.siblings:
            path = s.rfilename
            if files is not None and path not in files:
                continue
            if files is None and (path.endswith(SKIP_SUFFIXES) or path.startswith(".")):
                continue
            sha = s.lfs.sha256 if s.lfs else None
            size = s.size or (s.lfs.size if s.lfs else 0)
            url = f"https://huggingface.co/{repo}/resolve/{rev}/{path}"
            if sha is None:   # small git file: hash it
                tmp = os.path.join(HERE, ".cache", repo.replace("/", "__"), path)
                fetch(url, tmp)
                sha, size = sha256_file(tmp), os.path.getsize(tmp)
            comps.append({"Id": cid("hf", repo, path), "Kind": "file", "Url": url, "Sha256": sha, "Size": size,
                          "Dest": f"{dest}/{path}", "Group": group, "Optional": optional, "License": LICENSES.get(group, "")})
    return comps


def llama_components(cache: str) -> list[dict]:
    """Newest llama.cpp release that has a Windows x64 CUDA 12.x build and its cudart package."""
    import re
    hdr = {"User-Agent": "cicada-build", "Accept": "application/vnd.github+json",
           **({"Authorization": f"Bearer {os.environ['GITHUB_TOKEN']}"} if os.environ.get("GITHUB_TOKEN") else {})}
    req = urllib.request.Request("https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=20", headers=hdr)
    releases = json.load(urllib.request.urlopen(req, timeout=60))
    build_re = re.compile(r"^llama-.*-bin-win-cuda-?(12\.\d+)-x64\.zip$")
    for rel in releases:
        names = {x["name"]: x for x in rel.get("assets", [])}
        builds = {build_re.match(n).group(1): n for n in names if build_re.match(n)}
        for cu in sorted(builds, key=lambda v: (v != "12.4", v)):        # prefer 12.4 (driver >= 528)
            cudart = next((n for n in names if n.startswith("cudart") and re.search(rf"win-cuda-?{re.escape(cu)}-x64\.zip$", n)), None)
            if not cudart:
                continue
            comps = []
            for n in (builds[cu], cudart):
                a_ = names[n]
                p = os.path.join(cache, n)
                fetch(a_["browser_download_url"], p)
                digest = (a_.get("digest") or "").removeprefix("sha256:")
                sha = sha256_file(p)
                if digest and digest != sha:
                    raise SystemExit(f"{n}: download does not match GitHub's published digest")
                comps.append({"Id": cid("llama", n), "Kind": "zip", "Url": a_["browser_download_url"], "Sha256": sha,
                              "Size": os.path.getsize(p), "Dest": "models/bin", "Group": "llama", "License": LICENSES["llama"], "_local": p})
            print(f"llama.cpp {rel['tag_name']}: {builds[cu]} + {cudart}")
            return comps
    for rel in releases[:3]:
        print(rel.get("tag_name"), [x["name"] for x in rel.get("assets", [])][:40])
    raise SystemExit("no llama.cpp release with Windows CUDA 12 assets in the last 20 releases")


POST_INSTALL_ONLINE = [
    # Convert the official OPUS-MT weights to CTranslate2 int8 with the runtime's own converter.
    ["-m", "ctranslate2.converters.transformers", "--model", "{root}/models/mt-src/opus-mt-ru-en", "--output_dir",
     "{root}/models/mt/opus-mt-ru-en", "--quantization", "int8", "--force", "--copy_files", "source.spm", "target.spm"],
    ["-m", "ctranslate2.converters.transformers", "--model", "{root}/models/mt-src/opus-mt-en-ru", "--output_dir",
     "{root}/models/mt/opus-mt-en-ru", "--quantization", "int8", "--force", "--copy_files", "source.spm", "target.spm"],
]


class SplitWriter:
    """A write-only, non-seekable file that rolls over to a new `.NNN` part at `part_bytes`.
    zipfile streams to it (data descriptors), so no full-size archive is ever written."""

    def __init__(self, base: str, part_bytes: int):
        self.base, self.part_bytes, self.n, self.pos, self.f, self.parts = base, part_bytes, 0, 0, None, []
        self._roll()

    def _roll(self):
        if self.f:
            self.f.close()
        self.n += 1
        p = f"{self.base}.{self.n:03d}"
        self.parts.append(p)
        self.f, self.used = open(p, "wb"), 0

    def write(self, b) -> int:
        mv = memoryview(b)
        while len(mv):
            room = self.part_bytes - self.used
            if room == 0:
                self._roll()
                room = self.part_bytes
            k = min(room, len(mv))
            self.f.write(mv[:k])
            self.used += k
            self.pos += k
            mv = mv[k:]
        return len(b)

    def tell(self) -> int:
        return self.pos

    def seekable(self) -> bool:
        return False

    def flush(self):
        self.f.flush()

    def close(self):
        self.f.close()


def split(path: str, part_bytes: int) -> list[str]:
    parts = []
    with open(path, "rb") as f:
        i = 0
        while True:
            chunk_path = f"{path}.{i + 1:03d}"
            written = 0
            with open(chunk_path, "wb") as out:
                while written < part_bytes:
                    b = f.read(min(1 << 22, part_bytes - written))
                    if not b:
                        break
                    out.write(b)
                    written += len(b)
            if written == 0:
                os.remove(chunk_path)
                break
            parts.append(chunk_path)
            i += 1
    return parts


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", required=True)
    ap.add_argument("--offline", action="store_true")
    ap.add_argument("--split", action="store_true", help="also write the offline package as a stored zip in parts")
    ap.add_argument("--part-mb", type=int, default=1900)
    ap.add_argument("--opus-ct2", help="already converted CTranslate2 opus-mt dirs (opus-mt-ru-en, opus-mt-en-ru)")
    a = ap.parse_args()
    os.makedirs(a.out, exist_ok=True)
    cache = os.path.join(a.out, "cache")
    os.makedirs(cache, exist_ok=True)

    comps = [python_component(cache)]
    wheels, requirements = wheel_components()
    comps += wheels
    comps += hf_components()
    comps += llama_components(cache)
    manifest = {"Version": 1, "PythonVersion": PY_VERSION, "Components": comps, "PipRequirements": requirements,
                "PostInstall": POST_INSTALL_ONLINE}
    clean = lambda m: {**m, "Components": [{k: v for k, v in c.items() if not k.startswith("_")} for c in m["Components"]]}
    with open(os.path.join(a.out, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(clean(manifest), f, indent=1)
    print(f"manifest: {len(comps)} components, {sum(c['Size'] for c in comps) / 1e9:.2f} GB (wheel sizes filled when downloaded)")

    if not a.offline:
        return 0
    pkg = os.path.join(a.out, "CapyTranslate-Offline-Package")
    files = os.path.join(pkg, "files")
    os.makedirs(files, exist_ok=True)
    offline = []
    for c in comps:
        if c["Group"] == "mt-src" and a.opus_ct2:
            continue  # the offline package carries converted models instead
        local = c.get("_local") or os.path.join(cache, c["Id"].replace("/", "_"))
        fetch(c["Url"], local)
        sha = sha256_file(local)
        if c["Sha256"] and sha != c["Sha256"]:
            raise SystemExit(f"{c['Id']}: downloaded file does not match its published SHA-256")
        target = os.path.join(files, c["Id"].replace("/", "_"))
        if not os.path.exists(target):
            os.link(local, target) if hasattr(os, "link") else shutil.copy2(local, target)
        offline.append({k: v for k, v in c.items() if not k.startswith("_")} | {"Sha256": sha, "Size": os.path.getsize(local)})
    if a.opus_ct2:
        for pair in ("opus-mt-ru-en", "opus-mt-en-ru"):
            d = os.path.join(a.opus_ct2, pair)
            for fn in sorted(os.listdir(d)):
                p = os.path.join(d, fn)
                id_ = cid("mt", pair, fn)
                shutil.copy2(p, os.path.join(files, id_.replace("/", "_")))
                offline.append({"Id": id_, "Kind": "file", "Url": "", "Sha256": sha256_file(p), "Size": os.path.getsize(p),
                                "Dest": f"models/mt/{pair}/{fn}", "Group": "mt", "License": LICENSES["mt"]})
    om = {"Version": 1, "PythonVersion": PY_VERSION, "Components": offline, "PipRequirements": requirements,
          "PostInstall": [] if a.opus_ct2 else POST_INSTALL_ONLINE}
    with open(os.path.join(pkg, "manifest.json"), "w", encoding="utf-8") as f:
        json.dump(om, f, indent=1)
    shutil.copy2(os.path.join(HERE, "..", "THIRD_PARTY_NOTICES.md"), os.path.join(pkg, "THIRD_PARTY_NOTICES.md"))
    total = sum(c["Size"] for c in offline)
    print(f"offline package: {len(offline)} files, {total / 1e9:.2f} GB")
    if a.split:
        sw = SplitWriter(os.path.join(a.out, "CapyTranslate-Offline-Package.zip"), a.part_mb * 1024 * 1024)
        with zipfile.ZipFile(sw, "w", zipfile.ZIP_STORED, allowZip64=True) as zf:
            for root, _, fs in os.walk(pkg):
                for fn in fs:
                    p = os.path.join(root, fn)
                    zf.write(p, os.path.relpath(p, a.out))
        sw.close()
        parts = sw.parts
        with open(os.path.join(a.out, "CapyTranslate-Offline-Package.sha256"), "w") as f:
            for p in parts:
                f.write(f"{sha256_file(p)}  {os.path.basename(p)}\n")
        print(f"split into {len(parts)} parts")
    return 0


if __name__ == "__main__":
    sys.exit(main())
