import gc
import json
import os
import re
import sys
import time
import wave
from typing import List, Optional, Tuple

import numpy as np

# Enforce strict offline operation inside the transcription worker
os.environ.setdefault("HF_HUB_OFFLINE", "1")
os.environ.setdefault("TRANSFORMERS_OFFLINE", "1")


def load_wav_float32(wav_path: str, target_sr: int = 16000) -> np.ndarray:
    with wave.open(wav_path, "rb") as wf:
        channels = wf.getnchannels()
        sampwidth = wf.getsampwidth()
        sr = wf.getframerate()
        frames = wf.readframes(wf.getnframes())

    if sampwidth == 2:
        data = np.frombuffer(frames, dtype=np.int16).astype(np.float32) / 32768.0
    elif sampwidth == 4:
        data = np.frombuffer(frames, dtype=np.int32).astype(np.float32) / 2147483648.0
    elif sampwidth == 1:
        data = (np.frombuffer(frames, dtype=np.uint8).astype(np.float32) - 128.0) / 128.0
    else:
        raise ValueError(f"Unsupported WAV sample width: {sampwidth} bytes")

    if channels > 1:
        data = data.reshape(-1, channels).mean(axis=1)

    if sr != target_sr and len(data) > 0:
        duration = len(data) / float(sr)
        target_len = max(1, int(round(duration * target_sr)))
        x_old = np.linspace(0.0, 1.0, len(data), endpoint=False)
        x_new = np.linspace(0.0, 1.0, target_len, endpoint=False)
        data = np.interp(x_new, x_old, data).astype(np.float32)

    return np.ascontiguousarray(data, dtype=np.float32)


def chunk_audio(
    audio: np.ndarray,
    sample_rate: int = 16000,
    chunk_seconds: float = 28.0,
    overlap_seconds: float = 1.0,
) -> List[np.ndarray]:
    if len(audio) == 0:
        return []

    chunk_len = max(sample_rate, int(round(chunk_seconds * sample_rate)))
    if len(audio) <= chunk_len:
        return [audio]

    overlap_len = max(0, min(chunk_len // 2, int(round(overlap_seconds * sample_rate))))
    step = max(1, chunk_len - overlap_len)

    chunks: List[np.ndarray] = []
    start = 0
    while start < len(audio):
        end = min(len(audio), start + chunk_len)
        chunks.append(audio[start:end])
        if end >= len(audio):
            break
        start += step

    return chunks


def clean_and_join_chunks(parts: List[str]) -> str:
    cleaned = [re.sub(r"\s+", " ", p).strip() for p in parts if p and p.strip()]
    return " ".join(cleaned).strip()


class LocalWhisperEngine:
    def __init__(self) -> None:
        self._ov_genai = None
        self._pipe = None
        self._model_dir: Optional[str] = None
        self._device: Optional[str] = None
        self._cache_dir: Optional[str] = None

    def _ensure_genai(self):
        if self._ov_genai is None:
            import openvino_genai as ov_genai

            self._ov_genai = ov_genai
        return self._ov_genai

    def _release_pipeline(self) -> None:
        if self._pipe is not None:
            self._pipe = None
            self._model_dir = None
            self._device = None
            gc.collect()

    def _resolve_cache_dir(self, model_dir: str, cache_dir: Optional[str]) -> str:
        if cache_dir and cache_dir.strip():
            resolved = os.path.abspath(cache_dir)
        else:
            local_app = os.environ.get("LOCALAPPDATA")
            if local_app:
                resolved = os.path.join(local_app, "NotMEM", "ov_cache")
            else:
                resolved = os.path.abspath(os.path.join(model_dir, "..", "..", "ov_cache"))
        os.makedirs(resolved, exist_ok=True)
        return resolved

    def _create_pipeline(self, model_dir: str, dev: str, cache_dir: str):
        ov_genai = self._ensure_genai()
        if dev == "NPU":
            # Prefer OpenVINO's bundled PLUGIN compiler (much newer/faster than older driver compilers)
            # and keep CACHE_DIR in a pure-ASCII path so compiled NPU blobs persist across restarts.
            attempts = [
                {"CACHE_DIR": cache_dir, "NPU_COMPILER_TYPE": "PLUGIN"},
                {"CACHE_DIR": cache_dir},
                {},
            ]
        else:
            attempts = [
                {"CACHE_DIR": cache_dir},
                {},
            ]

        last_err: Optional[Exception] = None
        for kwargs in attempts:
            try:
                return ov_genai.WhisperPipeline(model_dir, dev, **kwargs)
            except Exception as ex:
                last_err = ex
        assert last_err is not None
        raise last_err

    def init_model(
        self,
        model_dir: str,
        preferred_device: str = "NPU",
        cache_dir: Optional[str] = None,
    ) -> Tuple[str, List[str]]:
        if not os.path.isdir(model_dir):
            raise FileNotFoundError(f"Model directory not found: {model_dir}")

        resolved_cache = self._resolve_cache_dir(model_dir, cache_dir)
        preferred = preferred_device.upper()

        if (
            self._pipe is not None
            and self._model_dir == model_dir
            and self._device == preferred
            and self._cache_dir == resolved_cache
        ):
            return preferred, []

        # Free previous pipeline first to avoid holding 2 models (~6-8 GB) in RAM simultaneously
        self._release_pipeline()

        candidates = []
        for d in [preferred, "NPU", "GPU", "CPU"]:
            if d not in candidates:
                candidates.append(d)

        errors: List[str] = []
        for dev in candidates:
            try:
                pipe = self._create_pipeline(model_dir, dev, resolved_cache)
                self._pipe = pipe
                self._model_dir = model_dir
                self._device = dev
                self._cache_dir = resolved_cache
                return dev, errors
            except Exception as ex:
                errors.append(f"{dev}: {ex}")

        raise RuntimeError("Failed to initialize WhisperPipeline on any device: " + " | ".join(errors))

    def _configure_language(self, pipe, language: Optional[str], return_timestamps: bool = True) -> None:
        cfg = pipe.get_generation_config()
        cfg.task = "transcribe"
        cfg.return_timestamps = return_timestamps
        try:
            cfg.repetition_penalty = 1.15
            cfg.no_repeat_ngram_size = 4
        except Exception:
            pass
        if language and language.lower() != "auto":
            lang_token = language if language.startswith("<|") else f"<|{language}|>"
            try:
                cfg.language = lang_token
            except Exception:
                cfg.language = language
        pipe.set_generation_config(cfg)

    def _extract_text(self, result) -> str:
        text = getattr(result, "texts", None)
        if isinstance(text, list):
            return " ".join(str(t) for t in text)
        return str(result)

    def transcribe(self, wav_path: str, language: str = "th") -> Tuple[str, str]:
        if self._pipe is None or self._model_dir is None:
            raise RuntimeError("WhisperPipeline is not initialized.")

        audio = load_wav_float32(wav_path, target_sr=16000)
        if len(audio) < 800:
            return "", self._device or "NPU"

        fallback_order = []
        for d in [self._device or "NPU", "NPU", "GPU", "CPU"]:
            if d not in fallback_order:
                fallback_order.append(d)

        model_dir = self._model_dir
        cache_dir = self._resolve_cache_dir(model_dir, self._cache_dir)

        last_err: Optional[Exception] = None
        for dev in fallback_order:
            try:
                if self._device != dev or self._pipe is None:
                    self._release_pipeline()
                    self._pipe = self._create_pipeline(model_dir, dev, cache_dir)
                    self._model_dir = model_dir
                    self._device = dev
                    self._cache_dir = cache_dir

                # Prefer WhisperPipeline's native long-form timestamped decoding (handles >30s cleanly
                # and avoids repetition loops); fall back to 28s manual chunking if unsupported.
                try:
                    self._configure_language(self._pipe, language, return_timestamps=True)
                    result = self._pipe.generate(audio.tolist())
                    return clean_and_join_chunks([self._extract_text(result)]), self._device or dev
                except Exception:
                    chunks = chunk_audio(audio, sample_rate=16000, chunk_seconds=28.0, overlap_seconds=1.0)
                    self._configure_language(self._pipe, language, return_timestamps=False)
                    outputs: List[str] = []
                    for chunk in chunks:
                        result = self._pipe.generate(chunk.tolist())
                        outputs.append(self._extract_text(result))
                    return clean_and_join_chunks(outputs), self._device or dev
            except Exception as ex:
                last_err = ex
                continue

        raise RuntimeError(f"Transcription failed across all devices: {last_err}")


def emit(payload: dict) -> None:
    sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def main() -> int:
    if hasattr(sys.stdin, "reconfigure"):
        sys.stdin.reconfigure(encoding="utf-8")
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")

    engine = LocalWhisperEngine()
    emit({"event": "booted"})

    for raw_line in sys.stdin:
        line = raw_line.strip()
        if not line:
            continue

        req_id = None
        try:
            req = json.loads(line)
            req_id = req.get("id")
            cmd = req.get("cmd")

            if cmd == "shutdown":
                emit({"id": req_id, "event": "bye"})
                return 0

            if cmd == "init":
                model_dir = req["model_dir"]
                preferred = req.get("preferred_device", "NPU")
                cache_dir = req.get("cache_dir")
                emit({"id": req_id, "event": "status", "message": f"กำลังโหลดโมเดลบน {preferred}..."})
                used_dev, warnings = engine.init_model(model_dir, preferred, cache_dir=cache_dir)
                emit({
                    "id": req_id,
                    "event": "ready",
                    "device": used_dev,
                    "warnings": warnings,
                })
                continue

            if cmd == "transcribe":
                wav_path = req["wav_path"]
                language = req.get("language", "th")
                t0 = time.perf_counter()
                text, used_dev = engine.transcribe(wav_path, language=language)
                elapsed_ms = int((time.perf_counter() - t0) * 1000)
                emit({
                    "id": req_id,
                    "event": "result",
                    "text": text,
                    "device": used_dev,
                    "elapsed_ms": elapsed_ms,
                })
                continue

            emit({"id": req_id, "event": "error", "error": f"Unknown command: {cmd}"})
        except Exception as ex:
            emit({"id": req_id, "event": "error", "error": str(ex)})

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
