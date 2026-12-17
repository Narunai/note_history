# NotMEM

**NotMEM** is a Windows 11 desktop companion wrapper for Windows Notepad (`NotepadTracker` + `RightDockWindow` + `ImageOverlayWindow`) featuring version history, floating image overlays, cross-tab **Blink** navigation links, and offline local voice recording & Whisper transcription via OpenVINO (Intel AI Boost NPU / GPU / CPU).

## Features

- **Version History (`Ctrl+S` & Manual Snapshot):** Captures versions of tracked `.txt` files and live Notepad tabs into `data/files/` with preview, copy, restore, and delete actions.
- **Image Overlays:** Paste screenshots (`Win+Shift+S` / clipboard) or drop image files onto the Notepad viewport; drag, resize, rotate, adjust opacity, or click-through lock overlays per note.
- **Blink Navigation:** Link highlighted keywords in Notepad to jump directly to another open Notepad tab or reopen its target file.
- **Local Voice Recording & Multi-Attempt Transcription (`NPU` / `GPU` / `CPU`):**
  - Record microphone audio (`NAudio`, 16 kHz mono WAV) or import `.wav`/`.mp3`/`.m4a` clips first without forcing immediate transcription.
  - Transcribe on demand using `openvino-genai` (`WhisperPipeline`) with OpenVINO Whisper models (`whisper-large-v3-turbo-fp16-ov`, `whisper-large-v3-turbo-int8-ov`, `whisper-large-v3-fp16-ov`), keeping multiple attempts per recording to compare quality across models and devices.
  - Automatically routes runtime, model, and cache paths through pure-ASCII junctions under `%LOCALAPPDATA%\NotMEM\` for Intel NPU compatibility.

## Project Structure

- `src/NotMEM.Core/` — Core models (`VersionEntry`, `OverlayItem`, `BlinkLink`, `VoiceNoteEntry`), `HistoryStore`, `FileSaveWatcher`, `LiveVersionSession`, `GeometryMath`, `VoiceTextFormatter`
- `src/NotMEM.App/` — WPF + Win32 Windows desktop app (`net10.0-windows`)
- `src/NotMEM.Tests/` — xUnit test suite (`net10.0`)
- `src/NotMEM.VoiceWorker/` — Python OpenVINO GenAI worker (`voice_worker.py`), model downloader (`setup_voice_env.py`), and `pytest` tests
- `voice_worker/` — Runtime copy of the Python worker scripts placed alongside `NotMEM.exe`
- `docs/` — Design specs and implementation plans

## Build & Test

### Prerequisites
- Windows 11 with [.NET 10 SDK](https://dotnet.microsoft.com/) (`net10.0-windows`)
- Python 3.14 + `openvino-genai`, `numpy`, `huggingface_hub` (for the local voice worker)
- Optional: `ffmpeg` on `PATH` for converting non-WAV imported audio files

### Run Tests
```powershell
dotnet test src\NotMEM.sln --verbosity minimal
```

### Build & Publish `NotMEM.exe`
```powershell
dotnet publish src\NotMEM.App\NotMEM.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=None -o .\publish
```
Copy `publish\NotMEM.exe` next to `voice_worker\` and launch `NotMEM.exe`.

