import io
import wave
import numpy as np
import pytest

import voice_worker


def make_pcm16_wav_bytes(samples: np.ndarray, sample_rate: int = 16000) -> bytes:
    buf = io.BytesIO()
    pcm = np.clip(samples * 32767.0, -32768, 32767).astype(np.int16)
    with wave.open(buf, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(sample_rate)
        wf.writeframes(pcm.tobytes())
    return buf.getvalue()


def test_load_wav_float32_mono_normalizes_and_resamples(tmp_path):
    wav_path = tmp_path / "tone.wav"
    t = np.linspace(0, 1.0, 16000, endpoint=False)
    samples = 0.5 * np.sin(2 * np.pi * 440 * t)
    wav_path.write_bytes(make_pcm16_wav_bytes(samples, 16000))

    audio = voice_worker.load_wav_float32(str(wav_path))
    assert audio.dtype == np.float32
    assert audio.ndim == 1
    assert len(audio) == 16000
    assert abs(float(np.max(audio)) - 0.5) < 0.01


def test_chunk_audio_splits_long_audio_without_losing_tail():
    sample_rate = 16000
    total_samples = 65 * sample_rate  # 65 seconds
    audio = np.arange(total_samples, dtype=np.float32)

    chunks = voice_worker.chunk_audio(audio, sample_rate=sample_rate, chunk_seconds=28.0, overlap_seconds=1.0)
    assert len(chunks) == 3
    assert all(len(c) <= 28 * sample_rate for c in chunks)
    # Last chunk must end at the very end of the audio
    assert chunks[-1][-1] == pytest.approx(float(total_samples - 1))


def test_clean_and_join_chunks_collapses_extra_spaces():
    joined = voice_worker.clean_and_join_chunks(["  แก้หน้าจอ  ", "", " แล้วกดส่ง   ข้อมูล "])
    assert joined == "แก้หน้าจอ แล้วกดส่ง ข้อมูล"
