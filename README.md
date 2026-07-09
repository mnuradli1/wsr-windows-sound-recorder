# WSR Windows Sound Recorder

WSR is the Windows port target for `msr-mac-sound-recorder`.

The product shape mirrors the Mac app:

```text
Record -> confirm audio -> transcribe -> useful notes -> copy/export
```

## Stack

- .NET 8
- WPF desktop UI
- NAudio for microphone and WASAPI loopback capture
- Folder-based local recording library compatible with the Mac sidecar layout
- ElevenLabs/OpenAI service layer planned to match MSR provider behavior

## Implemented

- Core recording metadata models
- Folder-based recording library
- WPF recording console with mic, system, or mic + system capture
- Pause/resume recording using local recording segments
- Device picker for microphone and system loopback output
- Searchable and sortable recording library
- Right-click recording context menu with Explorer/path/delete actions
- Audio review with waveform, scrubber, playback speed, and trim range
- Editable transcript text and timestamped speaker segments
- Transcript export to Markdown, TXT, SRT, and DOCX
- ElevenLabs/OpenAI provider selection, background transcription queue, retry state, and local job persistence
- Optional API-key persistence in Windows Credential Manager
- v2.1 KISS/RGB UI with a compact recorder dock, simplified library, tabbed review/transcript/summary/export workspace, masked settings, and trim-range-safe transcription jobs
- GitHub Actions portable Windows ZIP release workflow

## Build

Install the .NET 8 SDK on Windows, then run:

```powershell
dotnet restore src/WSR.Windows/WSR.Windows.csproj
dotnet build src/WSR.Windows/WSR.Windows.csproj
dotnet run --project src/WSR.Windows/WSR.Windows.csproj
```

This repo now includes a solution file:

```powershell
dotnet build wsr-windows-sound-recorder.sln
```

## Package

Create a portable Windows ZIP:

```powershell
.\scripts\package-windows.ps1 -Configuration Release -Runtime win-x64
```

The package is written to:

```text
artifacts\release\wsr-windows-sound-recorder-win-x64.zip
```

## Test

Local storage/sidecar E2E:

```powershell
dotnet run --project tests/WSR.E2E/WSR.E2E.csproj
```

ElevenLabs E2E with a speech WAV:

```powershell
$env:ELEVENLABS_API_KEY = "..."
dotnet run --project tests/WSR.E2E/WSR.E2E.csproj -- --elevenlabs-audio C:\path\to\speech.wav
Remove-Item Env:\ELEVENLABS_API_KEY
```

Do not commit API keys. The WPF app can also load an ElevenLabs key for the current process from the top-right session key box.

## Recording Files

The recording folder defaults to:

```text
%USERPROFILE%\Music\WSR Recordings
```

Sidecars follow the Mac app pattern:

- `<recording-name>.<audio-extension>`
- `<recording-name>.json`
- `<recording-name>.transcript.txt`
- `<recording-name>.transcript.segments.json`
- `<recording-name>.summary.md`
