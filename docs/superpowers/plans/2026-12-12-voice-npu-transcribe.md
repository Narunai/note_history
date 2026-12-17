# Local NPU Voice Recording & Work-Planning Transcription Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add local microphone & audio-file recording with offline OpenVINO GenAI (`openai/whisper-large-v3-turbo-fp16-ov`) transcription on Intel AI Boost NPU (with GPU/CPU fallback) and automatic appending of formatted work-planning notes into the active Windows 11 Notepad tab.

**Architecture:** `NotMEM.App` captures 16 kHz 16-bit mono WAV via `NAudio` and communicates over UTF-8 JSON-lines stdio with a persistent local Python `openvino-genai` worker (`NotMEM\voice_runtime\`). Transcribed text is persisted in `NotMEM\data\` per note via `HistoryStore`, formatted per the user's chosen work-plan preset (`- [ ]`, `- [HH:mm]`, or plain text), and appended to the end of `RichEditD2DPT` via `EM_SETSEL` + `WM_PASTE` while restoring prior clipboard contents.

**Tech Stack:** .NET 10 WPF (`NotMEM.App`), `NAudio` 2.2.1, `NotMEM.Core`, xUnit, Python 3.14 + `openvino-genai` 2026.5.1.0 + `numpy`, `ffmpeg` (optional import conversion).

**Spec:** `docs/superpowers/specs/2026-12-12-voice-npu-transcribe-design.md`

## Global Constraints
- Zero audio or transcript bytes may leave the machine during transcription (`HF_HUB_OFFLINE=1` / `local_files_only=True` once model exists in `NotMEM\data\models\`).
- Default model is `OpenVINO/whisper-large-v3-turbo-fp16-ov` (`~1.6 GB`), with support for switching to `OpenVINO/whisper-large-v3-turbo-int8-ov` or `OpenVINO/whisper-large-v3-fp16-ov`.
- Execution device priority is `"NPU"` -> `"GPU"` -> `"CPU"` automatically.
- Auto-append to the end of active Notepad tab must be enabled by default and preserve Notepad's `Ctrl+Z` undo stack.
- `NotMEM` core features (history, overlays, Blink) must remain fully functional even before the voice model is downloaded.

## Review Focus
- No microphone attached or audio driver throws on `WaveInEvent.StartRecording`: must fail gracefully with Thai UI feedback and delete empty `.wav` files.
- Audio longer than 28 seconds: must be chunked cleanly in `voice_worker.py` so Whisper's 30s window / NPU KV-cache never truncates or overflows.
- Unicode Thai characters during `EM_SETSEL` + `WM_PASTE`: must handle CRLF/LF newlines accurately, prepend a newline only when Notepad doesn't already end with one, and restore prior clipboard text afterward.
- First-time NPU compilation delay or missing runtime/model: must never hang the WPF UI thread and must clearly distinguish "setup needed" vs "compiling NPU" vs "transcribing".
- Closing or unlinking Notepad mid-transcription: must still save the `.wav` + transcript in `NotMEM\data\` and allow manual re-append later.

---

### Task 1: Voice Note Models, Formatting & Storage (`NotMEM.Core`)

**Files:**
- Create: `src/NotMEM.Core/Models/VoiceNoteEntry.cs`
- Create: `src/NotMEM.Core/Services/VoiceTextFormatter.cs`
- Modify: `src/NotMEM.Core/Storage/HistoryStore.cs`
- Test: `src/NotMEM.Tests/VoiceNoteTests.cs`

- [ ] **Step 1: Write failing tests in `src/NotMEM.Tests/VoiceNoteTests.cs`**
  - Test `VoiceTextFormatter.FormatForWorkPlan` for `Checklist` (`- [ ] ...`), `Timestamped` (`- [HH:mm] ...`), and `Plain` (`...`), plus `BuildAppendPayload(existingText, formattedLine)` newline handling (no double blank line if `existingText` already ends with `\n`, empty document inserts without leading `\r\n`).
  - Test `HistoryStore` `SaveVoiceNote`, `LoadVoiceNotes`, `DeleteVoiceNote`, `ResolveVoiceAudioPath`, `GetModelsDirectory`.
- [ ] **Step 2: Run `dotnet test src/NotMEM.Tests/NotMEM.Tests.csproj` to confirm failure**
- [ ] **Step 3: Implement `VoiceNoteEntry`, `VoiceTextFormatter`, and `HistoryStore` voice & models methods**
- [ ] **Step 4: Run `dotnet test src/NotMEM.Tests/NotMEM.Tests.csproj` to confirm all tests pass**

---

### Task 2: Local OpenVINO NPU Voice Worker & Model Setup (`src/NotMEM.VoiceWorker/`)

**Files:**
- Create: `src/NotMEM.VoiceWorker/voice_worker.py`
- Create: `src/NotMEM.VoiceWorker/setup_voice_env.py`
- Create: `src/NotMEM.VoiceWorker/test_voice_worker.py`

- [ ] **Step 1: Write unit test `src/NotMEM.VoiceWorker/test_voice_worker.py`**
  - Test WAV PCM16 mono reading + normalization to `float32` `[-1, 1]`.
  - Test audio chunking (`chunk_audio`) splitting a 65-second synthetic array into overlapping <= 28s chunks without dropping samples.
  - Test `clean_transcript` trimming whitespace and joining chunks cleanly.
- [ ] **Step 2: Run `python -m pytest src/NotMEM.VoiceWorker/test_voice_worker.py` to confirm failure**
- [ ] **Step 3: Implement `voice_worker.py` (JSON-lines protocol: `init`, `transcribe`, `shutdown`, NPU->GPU->CPU fallback, offline `HF_HUB_OFFLINE=1` lock) and `setup_voice_env.py` (downloads chosen OpenVINO Whisper model to `data\models\<id>`)**
- [ ] **Step 4: Run `python -m pytest src/NotMEM.VoiceWorker/test_voice_worker.py` to confirm pass**
- [ ] **Step 5: Provision local `voice_runtime` venv (`openvino-genai`, `numpy`, `huggingface_hub`), download `OpenVINO/whisper-large-v3-turbo-fp16-ov` into `data/models/`, and run a real NPU/GPU/CPU smoke transcription test on a sample 16 kHz WAV**

---

### Task 3: Audio Recording, Transcriber Bridge & Notepad Appender (`NotMEM.App`)

**Files:**
- Modify: `src/NotMEM.App/NotMEM.App.csproj` (add `NAudio` package reference)
- Modify: `src/NotMEM.App/Interop/NativeMethods.cs` (add `EM_SETSEL`, `WM_PASTE`, `SendPasteAtEnd`)
- Create: `src/NotMEM.App/Services/AudioRecorderService.cs`
- Create: `src/NotMEM.App/Services/LocalTranscriberService.cs`

- [ ] **Step 1: Add `NAudio` NuGet package to `NotMEM.App.csproj` and `EM_SETSEL`/`WM_PASTE` helpers to `NativeMethods.cs`**
- [ ] **Step 2: Implement `AudioRecorderService.cs` (16 kHz / 16-bit / mono WAV recording, RMS level events, cancel cleanup, `ffmpeg` audio-file import conversion)**
- [ ] **Step 3: Implement `LocalTranscriberService.cs` (manages persistent `voice_worker.py` process, auto-detects `voice_runtime\Scripts\python.exe`, installs runtime/downloads model on demand with progress callback, runs async `TranscribeAsync`)**
- [ ] **Step 4: Run `dotnet build src/NotMEM.sln -c Release` and verify 0 warnings / 0 errors**

---

### Task 4: Voice UI Tab, Rail Mic Button & AppCoordinator Integration

**Files:**
- Modify: `src/NotMEM.App/Windows/RightDockWindow.xaml`
- Modify: `src/NotMEM.App/Windows/RightDockWindow.xaml.cs`
- Modify: `src/NotMEM.App/Services/TrayIconService.cs`
- Modify: `src/NotMEM.App/Services/AppCoordinator.cs`

- [ ] **Step 1: Add Mic (`เสียง`) button to `CollapsedRail` (with recording timer badge while active) and `เสียง` tab to `ExpandedPanel` (model selector, NPU/device status, format preset selector, auto-append checkbox, import audio button, setup/download progress bar, saved voice notes list with play/copy/append/delete)**
- [ ] **Step 2: Wire `TrayIconService` quick record/voice menu item and `AppCoordinator` recording -> local NPU transcription -> auto-append to active Notepad (`EM_SETSEL` + `WM_PASTE` with clipboard save/restore) -> `HistoryStore` persistence**
- [ ] **Step 3: Run full `dotnet build src/NotMEM.sln -c Release` and `dotnet test src/NotMEM.Tests/NotMEM.Tests.csproj -c Release` + `pytest`**
- [ ] **Step 4: Publish `NotMEM.exe` to root folder, launch live, verify all windows/tray/voice UI, and ensure `data/models/` works offline**
