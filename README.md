# WSR — Windows Sound Recorder

A local-first meeting recorder for Windows. Capture your microphone, your system
audio, or both; review the recording; and only when you choose to, send it to an
AI provider for transcription and summarization. Nothing leaves your PC until you
press **Transcribe**.

```text
Record  ->  Review  ->  Transcribe  ->  Notes  ->  Export
```

- **Platform:** Windows 10/11 desktop (.NET 8, WPF)
- **Version:** 3.0
- **Privacy model:** recordings are plain files on your disk; audio is uploaded
  only on an explicit Transcribe/Summarize action.

---

## Table of contents

- [Highlights](#highlights)
- [Feature overview](#feature-overview)
- [Screens & workflow](#screens--workflow)
- [Keyboard shortcuts](#keyboard-shortcuts)
- [AI transcription setup](#ai-transcription-setup)
- [Where your data lives](#where-your-data-lives)
- [Architecture](#architecture)
- [Getting started](#getting-started)
- [Packaging a portable build](#packaging-a-portable-build)
- [Testing](#testing)
- [Privacy & security](#privacy--security)
- [Tech stack](#tech-stack)

---

## Highlights

- 🎙️ **Three capture modes** — microphone only, system audio (WASAPI loopback)
  only, or a mixed **Mic + System** stereo recording.
- ⏸️ **Pause / resume** recording; paused time never counts toward the duration.
- 🌊 **Live waveform** while recording plus a **waveform review** with a scrubber,
  playback speed, and **draggable trim handles**.
- 🤖 **AI transcription** via ElevenLabs (diarized, speaker-labeled) or OpenAI,
  run through a background queue with retry and per-recording persistence.
- 📝 **Editable transcript & summary**, timestamped speaker segments, and a
  live **export preview**.
- 📤 **Export** to Markdown, plain text, SRT subtitles, or Word DOCX.
- 🎨 **Light / Dark / System** theme, custom window chrome, and a responsive,
  resizable layout.
- 🔒 **Local by default** — no telemetry, no account, no cloud storage. API keys
  are optional and can be stored in Windows Credential Manager.

## Feature overview

### Capture
- Source picker: **Microphone**, **System audio**, or **Mic + System**.
- Device pickers for the input microphone and the system output to loop back.
- Mic + System records both streams simultaneously and mixes them into a single
  stereo WAV on stop; it tolerates one of the two streams failing to start.
- Live per-channel level meters and a rolling live waveform in the capture dock.
- Optional **silence detection** status hint while recording.

### Review & edit
- Waveform preview with click-to-seek and a playback scrubber.
- Playback speed control (0.75× – 2×).
- **Trim** by dragging the start/end handles on the waveform or by typing exact
  seconds; save a trimmed copy, or transcribe only the trimmed range.
- Editable transcript text and an editable, timestamped **speaker segments** grid;
  click a timestamp to jump playback to that point.
- One-click **Summarize** to produce a Markdown meeting summary.

### Library
- Recordings grouped by **Today / Yesterday / This Week / This Month / older**.
- Search box and sort options (newest, oldest, name, duration).
- Badges show at a glance whether a recording already has a transcript / summary.
- Right-click (or Shift+F10) menu: open in Explorer, copy path, play/pause,
  transcribe, delete.

### AI & queue
- Providers: **ElevenLabs** and **OpenAI** (selectable per your key).
- A global banner shows queue progress and a **Retry Failed** action from any tab.
- Job state (queued / running / completed / failed, attempt count, trim range) is
  persisted next to each recording so it survives restarts.

### Export
- Formats: **Markdown**, **Text**, **SRT**, **Word DOCX** (built without any Office
  dependency).
- A live preview renders the exact output before you export.
- Exports are written next to the recording.

## Screens & workflow

1. **Pick a source** and press **Record** (or Ctrl+R). The capture dock expands to
   show meters, a large timer, and Stop / Pause.
2. **Stop** — the recording is saved locally and selected in the library.
3. Open the **Review** tab to listen, seek, and trim.
4. Press **Transcribe**. The audio is uploaded to your chosen provider and the
   transcript appears in the **Notes** tab (optionally **Summarize** it).
5. Use the **Export** tab to save Markdown / TXT / SRT / DOCX beside the recording.

## Keyboard shortcuts

| Shortcut | Action |
|----------|--------|
| `Ctrl` + `R` | Start / stop recording |
| `Ctrl` + `S` | Save transcript edits |
| `Ctrl` + `E` | Export transcript |
| `F5` | Refresh the library |
| `Shift` + `F10` | Recording context menu |

## AI transcription setup

Transcription and summarization require an API key for the selected provider. You
can supply keys two ways:

1. **Session key box** in Settings — paste a key to use it for the current run.
   Tick **Remember key** to store it in **Windows Credential Manager** (never in a
   plaintext file or in the repo).
2. **Environment variables** — set before launching the app:

   ```powershell
   $env:ELEVENLABS_API_KEY = "..."   # ElevenLabs speech-to-text (diarized)
   $env:OPENAI_API_KEY     = "..."   # OpenAI transcription + summaries
   ```

Provider details:

| Provider | Transcription model | Notes |
|----------|--------------------|-------|
| ElevenLabs | `scribe_v2` | Diarization on; produces speaker-labeled segments |
| OpenAI | `gpt-4o-transcribe` | Plain transcript text |

Summaries use the OpenAI Responses API. The model defaults to `gpt-4.1-mini` and
can be overridden:

```powershell
$env:OPENAI_SUMMARY_MODEL = "gpt-4.1-mini"
```

> **Never commit API keys.** Keys are read from the environment or Credential
> Manager at call time only.

## Where your data lives

**Recordings** default to:

```text
%USERPROFILE%\Music\WSR Recordings
```

(You can change the folder in Settings.) Each recording is a family of sidecar
files keyed by its display name — the same layout as the companion Mac app:

| File | Contents |
|------|----------|
| `<name>.wav` | The audio |
| `<name>.json` | Recording metadata |
| `<name>.transcript.txt` | Transcript text |
| `<name>.transcript.segments.json` | Timestamped speaker segments |
| `<name>.summary.md` | AI summary |
| `.transcription-<id>.json` | Per-recording transcription job state (hidden) |
| `.session-<id>.json` | In-progress recording manifest (hidden) |

**App settings** are stored at:

```text
%APPDATA%\WSR Windows Sound Recorder\settings.json
```

**API keys** (when "Remember" is enabled) are stored in Windows Credential Manager
under the `WSR.WindowsSoundRecorder.*` target names.

## Architecture

The solution is split into three projects plus an end-to-end harness:

```text
src/
  WSR.Core/       Pure models + file-based storage (no Windows/UI dependencies)
    Models/       Recording metadata, transcription jobs, AI DTOs, enums + JSON converters
    Storage/      RecordingLibrary, settings/job/session stores, TranscriptExporter
  WSR.Services/   Platform integrations
    Audio/        NAudio capture (WaveIn + WASAPI loopback), mixing, waveform, device catalog
    AI/           ProviderAIService (ElevenLabs / OpenAI HTTP)
  WSR.Windows/    WPF app
    ViewModels/   MainViewModel (recording state machine, playback, queue, settings)
    Themes/       Light.xaml / Dark.xaml palettes
    Services/     ThemeService, WindowsCredentialStore (P/Invoke to advapi32)
    MainWindow.xaml(.cs), App.xaml(.cs), UiConverters.cs
tests/
  WSR.E2E/        Console harness exercising the Core storage/export layer
```

Design notes:

- **Segment-based recording:** start writes a segment WAV; pause finalizes it and
  resume begins a new one; stop concatenates all segments into the final file.
  Duration is measured with a stopwatch, so paused time is excluded.
- **File-backed transcription queue:** jobs are saved as JSON and drained
  sequentially by a semaphore-guarded worker; trim ranges produce a temporary
  trimmed WAV that is uploaded and then deleted.
- **No database:** everything is plain files, which keeps the library portable and
  inspectable in Explorer.

## Getting started

### Prerequisites

- Windows 10 or 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)

### Build & run

```powershell
# restore + build the whole solution
dotnet build wsr-windows-sound-recorder.sln

# run the app
dotnet run --project src/WSR.Windows/WSR.Windows.csproj
```

Or build a single project:

```powershell
dotnet restore src/WSR.Windows/WSR.Windows.csproj
dotnet build   src/WSR.Windows/WSR.Windows.csproj
```

The built executable lands at:

```text
src\WSR.Windows\bin\Debug\net8.0-windows\WSR.Windows.exe
```

## Packaging a portable build

Create a self-contained portable ZIP (no .NET install required on the target PC):

```powershell
.\scripts\package-windows.ps1 -Configuration Release -Runtime win-x64
```

Output:

```text
artifacts\release\wsr-windows-sound-recorder-win-x64.zip
```

A GitHub Actions workflow (`.github/workflows/windows-release.yml`) builds, runs
the E2E harness, and publishes this ZIP on pushes to `main` and version tags.

## Testing

The E2E harness validates the storage and export layer end-to-end with a generated
tone WAV:

```powershell
dotnet run --project tests/WSR.E2E/WSR.E2E.csproj
```

Optionally exercise a real ElevenLabs transcription with a speech WAV:

```powershell
$env:ELEVENLABS_API_KEY = "..."
dotnet run --project tests/WSR.E2E/WSR.E2E.csproj -- --elevenlabs-audio C:\path\to\speech.wav
Remove-Item Env:\ELEVENLABS_API_KEY
```

## Privacy & security

- **Local-first:** recordings, transcripts, summaries, and settings never leave
  your machine except during an explicit Transcribe/Summarize call to the provider
  you selected.
- **No telemetry / no account.**
- **API keys** are read from the environment or Windows Credential Manager at call
  time; they are not written to the recordings folder or committed to source.
- Deleting a recording removes its audio and all sidecar files from disk.

## Tech stack

- **.NET 8** / **C#**
- **WPF** with the **CommunityToolkit.Mvvm** MVVM framework
- **NAudio** for microphone (`WaveInEvent`) and system (`WasapiLoopbackCapture`)
  capture, mixing, and resampling
- **System.Text.Json** for all persistence
- Windows **Credential Manager** via P/Invoke (`advapi32`) for optional key storage
