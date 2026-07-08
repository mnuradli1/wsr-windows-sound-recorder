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

## Current Scaffold

This repo is an initial Windows port scaffold, not a finished recorder.

Implemented now:

- Core recording metadata models
- Folder-based recording library
- Transcription job model/store
- WPF shell with source picker, record/stop button, and local history
- NAudio recorder contract with mic/system capture as the first implementation target
- Basic ElevenLabs/OpenAI HTTP clients using environment variables

Important next items:

- Finish and verify Windows `Mic + System` mixdown.
- Add recovery manifests around recording segments.
- Wire transcription and summary flows into the WPF UI.
- Add Windows credential storage.
- Add installer/package workflow.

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
