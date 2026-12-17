# Design Spec: Local NPU Voice Recording & Work-Planning Transcription for NotMEM

**Date:** 2026-12-12
**Status:** Draft awaiting user approval

## 1. Intent & Why
Add offline, privacy-preserving voice recording and speech-to-text transcription to `NotMEM` so the user can speak Thai (mixed with English technical terms) to capture ideas and work plans, automatically appending the transcribed text to the end of the active Windows Notepad tab without uploading any audio to the internet.

## 2. Hardware & Environment Constraints (Verified on Target Machine)
- **Processor:** Intel Core Ultra 5 225U (12 cores / 14 threads)
- **NPU:** Intel(R) AI Boost (`ComputeAccelerator`, ~8.8 GB shared memory visible in Windows)
- **GPU / RAM:** Intel Graphics, 15.5 GB total physical RAM
- **Installed Tools:** Python 3.14.6 (`openvino-genai 2026.5.1.0` and `openvino 2026.5.1` wheels verified available for `cp314`), `ffmpeg 9.0`, .NET 10 SDK (`Microsoft.WindowsDesktop.App 10.0.10`)
- **Privacy Constraint:** Zero audio or transcript data may be uploaded to the internet during recording or transcription.

## 3. Goals, Non-Goals & Anti-Goals
- **Goals:**
  - One-click mic recording from the right-side rail (`เสียง` / Mic button) and from a dedicated `เสียง` tab inside `RightDockWindow`.
  - Local transcription via **OpenVINO GenAI (`WhisperPipeline`)** defaulting to **`OpenVINO/whisper-large-v3-turbo-fp16-ov`** (~1.6 GB model, ~3 GB runtime footprint; fast and strong on Thai + English mixed speech), with optional switching to `OpenVINO/whisper-large-v3-turbo-int8-ov` or `OpenVINO/whisper-large-v3-fp16-ov` (~3.1 GB disk / ~4.5–5.5 GB NPU memory).
  - Run on `"NPU"` first, with automatic fallback to `"GPU"` then `"CPU"` if an op/model fails on NPU, displaying the active execution device in the UI.
  - Auto-append transcribed text directly to the end of the active Windows 11 Notepad tab (`EM_SETSEL` + `WM_PASTE`) while preserving Notepad's `Ctrl+Z` undo stack and restoring the user's previous clipboard contents.
  - Support work-planning line formatting options (`- [ ] <text>`, `- [HH:mm] <text>`, or plain `<text>`), saved per-note in `NotMEM\data\files\<fileId>\voice\` along with the `.wav` file and transcript JSON so past voice notes can be replayed or re-inserted.
  - Support transcribing imported audio files (`.wav`, `.mp3`, `.m4a`) via local `ffmpeg` conversion to 16 kHz mono WAV.
- **Non-Goals:**
  - Cloud STT/LLM APIs, real-time word-by-word streaming dictation during speech, or speaker diarization.
- **Anti-Goals:**
  - Reloading the multi-gigabyte Whisper model on every recording (must stay warm in a persistent local worker while NotMEM runs).
  - Freezing the WPF UI thread during model compilation or transcription.
  - Leaving `NotMEM` broken if the user hasn't downloaded the model yet (core Notepad wrapper, history, image overlays, and Blink must continue working normally without the model).

## 4. Approaches Considered
1. **OpenVINO GenAI Local Persistent Worker (`voice_worker.py` via JSON-lines IPC) + C# `NAudio` Recorder *(Recommended — Selected)***
   - `NotMEM.App` records 16 kHz 16-bit mono WAV directly via `NAudio.WinMM` (`WaveInEvent`) with real-time volume meter.
   - `NotMEM.exe` manages a local persistent Python subprocess (`voice_runtime` venv using `openvino-genai` + `numpy`) over `stdin`/`stdout` JSON messages.
   - *Pros:* Directly targets **Intel(R) AI Boost (`"NPU"`)** and Intel GPU, keeps the model warm across recordings, handles 28-second chunking for long notes, completely offline during transcription (`HF_HUB_OFFLINE=1`).
   - *Cons:* Requires a one-time setup step to install `openvino-genai` into a local venv (`NotMEM\voice_runtime\`) and download the OpenVINO Whisper IR weights (~1.6 GB) into `NotMEM\data\models\`.
2. **C# `Whisper.net` (`whisper.cpp`) Embedded in `NotMEM.exe`**
   - *Pros:* Single binary without Python runtime.
   - *Cons:* Does not natively accelerate on Intel AI Boost NPU (CPU/Vulkan only). Rejected because the user specifically requested leveraging their 8.8 GB NPU.

## 5. Architecture & Data Flow
1. **Core Storage (`NotMEM.Core`):**
   - `VoiceNoteEntry` model: `Id`, `CreatedAt`, `DurationSeconds`, `AudioFileName`, `Transcript`, `FormattedText`, `ModelId`, `DeviceUsed` (`NPU`/`GPU`/`CPU`), `AppendedToNotepad`.
   - `HistoryStore` extensions: `SaveVoiceNote`, `LoadVoiceNotes`, `DeleteVoiceNote`, `ResolveVoiceAudioPath`, plus `GetModelsDirectory()` (`NotMEM\data\models\`).
2. **Audio Capture (`NotMEM.App/Services/AudioRecorderService.cs`):**
   - Records 16,000 Hz / 16-bit / Mono PCM `.wav` using `NAudio.Wave.WaveInEvent`.
   - Emits `LevelChanged(float rms)` for a live recording indicator and `RecordingStopped` when finished.
3. **Local NPU Worker (`src/NotMEM.VoiceWorker/voice_worker.py` + `LocalTranscriberService.cs`):**
   - Protocol (JSON lines over UTF-8 stdin/stdout):
     - `{"cmd": "init", "model_dir": "...", "preferred_device": "NPU"}` -> loads `WhisperPipeline` on `NPU` (with `GPU` -> `CPU` fallback), returns `{"event": "ready", "device": "NPU"}`.
     - `{"cmd": "transcribe", "wav_path": "...", "language": "th"}` -> splits audio > 28s into overlapping chunks, runs `pipeline.generate(chunk_f32)` with `language="th", task="transcribe", return_timestamps=False`, joins chunks, returns `{"event": "result", "text": "...", "device": "NPU", "elapsed_ms": ...}`.
     - `{"cmd": "shutdown"}` -> clean exit.
   - First-run setup helper (`LocalRuntimeInstaller`): creates `NotMEM\voice_runtime\` venv (if missing) and downloads selected OpenVINO Whisper model from Hugging Face into `NotMEM\data\models\` with live progress messages in the UI, then forces offline mode (`HF_HUB_OFFLINE=1`) for all transcription calls.
4. **Notepad Auto-Append (`NotepadTextAppender` in `NotepadTracker` / `AppCoordinator`):**
   - Formats text per user's selected preset (`- [ ] {text}`, `- [{HH:mm}] {text}`, or `{text}`).
   - Reads active `RichEditD2DPT` length via `WM_GETTEXTLENGTH`, checks if trailing character is already a newline, puts prefix + formatted text onto Clipboard (saving/restoring previous text), sends `EM_SETSEL(len, len)` + `WM_PASTE` so Notepad appends cleanly at the bottom with `Ctrl+Z` undo preserved.
5. **UI (`RightDockWindow`):**
   - Collapsed rail: add a `เสียง` (microphone) button; turns into a pulsing muted-red/amber `หยุด` indicator with elapsed timer (`00:12`) while recording!
   - Expanded panel: add a `เสียง` tab containing:
     - Model & Device status bar (e.g. `Whisper Turbo · NPU พร้อมใช้` or 1-click `ติดตั้งโมเดล NPU (~1.6 GB)` button if not yet downloaded).
     - Record / Cancel / Import audio buttons + Format selector (`รายการงาน - [ ]` / `เวลา - [HH:mm]` / `ข้อความปกติ`) + `แทรกต่อท้าย Notepad อัตโนมัติ` toggle (ON by default).
     - Live status during recording/transcribing and vertical list of saved voice notes (play audio, re-copy, re-append to Notepad, delete).

## 6. Builder Check Notes & Edge Cases Settled
- **No microphone / mic in use:** Catch `MmException` / `InvalidOperationException` on `StartRecording`, clean up partial `.wav`, show clear Thai status.
- **NPU first-compile wait:** Surface `"กำลังคอมไพล์โมเดลบน NPU (เฉพาะครั้งแรก)..."` in status bar; keep worker alive afterward.
- **Unlinked or closed Notepad:** If Notepad closes before transcription finishes, still save the `.wav` + transcript in `NotMEM\data\` and show a status notice; user can click "แทรกลง Notepad" once Notepad reopens.
- **Long audio (> 28s):** Chunked in Python using `numpy` slice windows (28s chunk, 1s overlap) with simple boundary deduplication so NPU memory stays flat.
