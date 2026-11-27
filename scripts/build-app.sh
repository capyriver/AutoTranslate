#!/bin/bash
# Builds CapyTranslate.exe (self-contained win-x64 single file) and CapyTranslate-Setup-x64.exe (NSIS) into dist/out.
# Runs on Linux (cross-compile) or in Git Bash on Windows. Needs: .NET 10 SDK, makensis, python3, zip.
set -euo pipefail
cd "$(dirname "$0")/.."
out=dist/out
assets=windows/src/Cicada/Assets
mkdir -p "$out"
# 1. The engine's Python source, embedded in the exe (extracted to %LOCALAPPDATA%\CapyTranslate\engine on first run).
rm -f "$assets/engine.zip"
python3 - "$assets/engine.zip" <<'PY'
import os, sys, zipfile
with zipfile.ZipFile(sys.argv[1], "w", zipfile.ZIP_DEFLATED) as z:
    for root, dirs, files in os.walk("engine/cicada_engine"):
        dirs[:] = [d for d in dirs if d != "__pycache__"]
        for f in files:
            p = os.path.join(root, f)
            z.write(p, os.path.relpath(p, "engine"))
PY
# 2. The component manifest, when packaging produced one (CI does; a dev build may not).
if [ -f dist/pkg/manifest.json ]; then cp dist/pkg/manifest.json "$assets/manifest.json"; fi
# 3. CapyTranslate.exe
rm -rf "$out/app"
dotnet publish windows/src/Cicada -c Release -r win-x64 -o "$out/app" -p:DebugType=none -nologo -v quiet
cp "$out/app/CapyTranslate.exe" "$out/CapyTranslate.exe"
# 4. Installer
version=$(cat VERSION)
winpath() { if command -v cygpath >/dev/null; then cygpath -w "$1"; else echo "$1"; fi; }   # NSIS on Windows wants C:\ paths
makensis -V2 -DVERSION="$version" -DAPP_EXE="$(winpath "$(pwd)/$out/CapyTranslate.exe")" -DOUT="$(winpath "$(pwd)/$out/CapyTranslate-Setup-x64.exe")" -DROOT="$(winpath "$(pwd)")" "$(winpath packaging/installer.nsi)"
ls -la "$out"/*.exe
