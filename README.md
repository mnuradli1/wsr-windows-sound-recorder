# WSR — Windows Sound Recorder

A local-first meeting recorder for Windows. Capture your microphone, your system
audio, or both, then review everything on-device. **Transcribe** uploads a temporary
audio copy to the provider you select; **Summarize** sends the transcript to OpenAI.
Network requests start only after one of those explicit actions (plus any optional
OpenAI title generation you enabled for an OpenAI transcription).

```text
Record  ->  Review  ->  Transcribe  ->  Notes  ->  Export
```

- **Platform:** Windows 10/11 desktop (.NET 8, WPF)
- **Version:** 4.0.0
- **Privacy model:** recordings are plain files on your disk; audio is uploaded
  only by an explicit Transcribe action, and transcript text only by Summarize or
  optional OpenAI title generation.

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
- 📝 **Editable transcript**, generated summary, timestamped speaker segments, and a
  live **export preview**.
- 📤 **Export** to Markdown, plain text, SRT subtitles, or Word DOCX.
- 🎨 **Light / Dark / System** theme, Windows high-contrast support, custom window
  chrome, and a responsive, resizable layout.
- 🔒 **Local by default** — no telemetry, no account, no cloud storage. API keys
  are optional and can be stored in Windows Credential Manager.
- **Crash-safe sessions** recover interrupted recordings from durable segment
  manifests; Windows sleep pauses recording until you explicitly resume.
- **Faster uploads** encode WAV input to temporary 96 kbps M4A when Windows Media
  Foundation is available, with a safe WAV fallback.
- **Transcript-aware search**, WAV/MP3/M4A import, optional OpenAI titles, global
  `Ctrl+Alt+R`, minimize-to-tray, and English/Indonesian UI.

## Feature overview

### Capture
- Source picker: **Microphone**, **System audio**, or **Mic + System**.
- Device pickers for the input microphone and the system output to loop back.
- Mic + System requires both streams to start, records them simultaneously, and
  mixes them into a single stereo WAV on stop; source tracks are kept for crash
  recovery if finalization cannot complete.
- Live per-channel level meters and a rolling live waveform in the capture dock.
- Optional **silence detection** status hint while recording.

### Review & edit
- Waveform preview with click-to-seek and a playback scrubber.
- Playback speed control (0.75× – 2×).
- **Trim** by dragging the start/end handles on the waveform or by typing exact
  seconds; preview only that range, save a trimmed copy, or transcribe only the
  trimmed range. WSR shows the estimated upload size and duration before upload.
- Editable transcript text and a read-only, timestamped **speaker segments** grid;
  activate a timestamp button to jump playback to that point.
- One-click **Summarize** to produce a Markdown meeting summary, plus **Copy all**
  for a combined transcript-and-summary clipboard document.

### Library
- A flat, single-selection list automatically loads every valid WSR recording in
  the current recordings folder and watches that folder for changes. Loose audio
  files are never silently adopted; use Import to copy them into the library.
- Use the arrow, Home/End, and Page Up/Page Down keys to move the selection. From
  the search box, Down Arrow moves directly into the list; `F2` renames the
  selected recording without changing its physical storage key.
- Debounced search matches recording names, sources, and transcript contents;
  sort options cover newest, oldest, name, and duration.
- Badges show transcript, summary, imported, and recovered state.
- Right-click (or Shift+F10) menu: open in Explorer, copy path, play/pause,
  transcribe, delete.

### AI & queue
- Providers: **ElevenLabs** and **OpenAI** (selectable per your key).
- A global banner shows queue progress with **Cancel** and **Retry Failed** actions
  from any tab. Expand it to inspect the complete job list; cancelling the active
  job stops that drain predictably.
- Job state (queued / running / completed / failed, attempt count, trim range) is
  persisted next to each recording so it survives restarts.

### Export
- Formats: **Markdown**, **Text**, **SRT**, **Word DOCX** (built without any Office
  dependency).
- A live content preview is shown before you export.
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
| `Ctrl` + `T` | Transcribe the selected recording |
| `Ctrl` + `Alt` + `R` | Start / stop recording globally (when enabled) |
| `Ctrl` + `F` | Focus and select the library search text |
| `Ctrl` + `S` | Save transcript edits |
| `Ctrl` + `E` | Export transcript |
| `F5` | Refresh the library |
| `F2` | Rename the selected recording |
| Arrow keys / `Home` / `End` / `Page Up` / `Page Down` | Navigate the focused library list |
| `Shift` + `F10` | Recording context menu |

## AI transcription setup

Transcription requires a key for the selected provider. Summarization and optional
automatic titles require an OpenAI key. You can supply keys two ways:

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

Optional automatic titles use the same OpenAI text endpoint and run only after an
OpenAI transcription. An ElevenLabs transcript is not forwarded to OpenAI for
automatic naming.

> **Never commit API keys.** Keys are read from the environment or Credential
> Manager at call time only.

## Where your data lives

**Recordings** default to:

```text
%USERPROFILE%\Music\WSR Recordings
```

(You can change the folder in Settings.) New and migrated recordings use an
immutable `recording-<32-hex-id>` storage key, so renaming changes only the display
name and cannot detach audio from its sidecars. Older display-name-keyed recordings
remain readable and migrate on their next explicit write:

| File | Contents |
|------|----------|
| `recording-<id>.<audio-extension>` | The audio |
| `recording-<id>.json` | Versioned recording metadata, including the display name |
| `recording-<id>.transcript.txt` | Transcript text |
| `recording-<id>.transcript.segments.json` | Timestamped speaker segments |
| `recording-<id>.summary.md` | AI summary |
| `.transcription-<job-id>.json` | Persisted transcription job state (hidden) |
| `.session-<session-id>.json` | In-progress recording manifest (hidden) |

**App settings** are stored at:

```text
%APPDATA%\WSR Windows Sound Recorder\settings.json
```

**API keys** (when "Remember" is enabled) are stored in Windows Credential Manager
under the `WSR.WindowsSoundRecorder.*` target names.

## Architecture

The solution is split into three projects plus automated tests and an end-to-end harness:

```text
src/
  WSR.Core/       Pure models + file-based storage (no Windows/UI dependencies)
    Models/       Recording metadata, transcription jobs, AI DTOs, enums + JSON converters
    Storage/      RecordingLibrary, settings/job/session stores, TranscriptExporter
  WSR.Services/   Platform integrations
    Audio/        NAudio capture (WaveIn + WASAPI loopback), mixing, waveform, device catalog
    AI/           ProviderAIService (ElevenLabs / OpenAI HTTP)
  WSR.Windows/    WPF app
    ViewModels/   Main shell + RecordingSession, Library, Playback, Queue, Settings VMs
    Themes/       Light.xaml / Dark.xaml / HighContrast.xaml palettes
    Services/     ThemeService, WindowsCredentialStore (P/Invoke to advapi32)
    MainWindow.xaml(.cs), App.xaml(.cs), UiConverters.cs
tests/
  WSR.Core.Tests/ Core model, serialization, state transition, and export unit tests
  WSR.Services.Tests/ Audio mixing, recovery, and platform-service unit tests
  WSR.Windows.Tests/ Presentation, localization, and child-view-model tests
  WSR.E2E/        Storage/export, crash-recovery, and M4A compression harness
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
artifacts\release\wsr-windows-sound-recorder-win-x64.zip.sha256
```

A GitHub Actions workflow (`.github/workflows/windows-release.yml`) builds and runs
the unit and E2E tests for pull requests and pushes. Pushes to `main` also package
and smoke-test the portable app, publish the ZIP/checksum workflow artifact, and
create a build-provenance attestation. Version tags create a GitHub Release. A tag
such as `v4.0.0` also sets the published assembly version to `4.0.0`; local builds
use the fallback version in `Directory.Build.props`.

Version tags also generate WinGet portable manifests from the release ZIP and
verified checksum. To generate and validate them locally (without submitting):

```powershell
.\scripts\generate-winget-manifests.ps1 -Version 4.0.0
```

The manifests use package ID `mnuradli1.WSR` and are written under
`artifacts\release\winget\manifests`. Tagged releases submit an update through
WingetCreate only when `WINGET_CREATE_GITHUB_TOKEN` is configured and an initial
package version has already been accepted. Because this repository currently has
no declared license file, the generator uses `License: Proprietary` by default;
confirm or replace that value before submitting the first manifests.

Portable builds are unsigned unless the optional signing-certificate environment
variables are supplied to the packaging script (the release workflow accepts the
same values as repository secrets). Windows SmartScreen may warn for an unsigned
build; verify the published SHA-256 checksum before running it.

## Testing

Run the repeatable unit tests:

```powershell
dotnet test tests/WSR.Core.Tests/WSR.Core.Tests.csproj
dotnet test tests/WSR.Services.Tests/WSR.Services.Tests.csproj
dotnet test tests/WSR.Windows.Tests/WSR.Windows.Tests.csproj
```

The E2E harness validates storage/export, interrupted-session recovery, and M4A
upload compression end-to-end with generated tone WAVs:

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
  your machine except for the explicit provider operations described below.
- **Transcribe:** uploads a temporary audio copy with a neutral filename to the
  selected provider. WAV input is temporarily compressed to M4A when supported;
  the original recording remains unchanged and the temporary file is removed.
- **Summarize:** sends transcript text to OpenAI. Optional automatic naming sends
  an excerpt only for recordings transcribed with OpenAI; ElevenLabs transcripts
  are not forwarded to OpenAI for titles.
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
