"""Creating a voice profile while only the Windows voice is loaded keeps the recording and says why."""
import io
import os
import types

import numpy as np
import pytest

fastapi = pytest.importorskip("fastapi")
from fastapi.testclient import TestClient  # noqa: E402

from cicada_engine import audio  # noqa: E402
from cicada_engine.server import create_app  # noqa: E402
from cicada_engine.tts import SilentFallbackTTS, VoiceBank  # noqa: E402


def test_pending_profile_keeps_reference(tmp_path):
    tts = SilentFallbackTTS()
    rt = types.SimpleNamespace(state="ready", data_dir=str(tmp_path), tts=tts,
                               voices=VoiceBank(tts, os.path.join(tmp_path, "voices")),
                               tts_reason="fast voice (Piper + OpenVoice) not installed")
    client = TestClient(create_app(rt, ""))
    t = np.arange(16000 * 4) / 16000
    wav = audio.wav_bytes((0.1 * np.sin(2 * np.pi * 150 * t)).astype(np.float32), 16000)
    r = client.post("/v1/voices", files={"file": ("v.wav", io.BytesIO(wav), "audio/wav")},
                    data={"id": "me", "transcript": "привет"})
    assert r.status_code == 200, r.text
    j = r.json()
    assert j["pending"] is True and "not installed" in j["reason"]
    assert os.path.exists(os.path.join(tmp_path, "voices", "me.wav"))
    assert client.get("/v1/voices").json()["voices"] == ["me"]
