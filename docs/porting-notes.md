# MSR to WSR Porting Notes

Source app studied: `D:\GH\msr-mac-sound-recorder`

## What Carries Over

- Product flow: record, verify saved audio, transcribe, summarize, copy/export.
- Local-first storage with audio plus sidecar files.
- Metadata schema: `RecordingMetadata`, `AudioSource`, transcript text, transcript segments, summary markdown.
- Transcription queue concept using hidden `.transcription-<id>.json` files.
- Recovery-first recording lifecycle: write an in-progress manifest before capture, then finalize transactionally.
- Provider split: ElevenLabs for transcription by default, OpenAI for summaries.

## What Must Change for Windows

- Audio capture:
  - Mac uses `AVAudioRecorder` and `ScreenCaptureKit`.
  - Windows should use WASAPI loopback for system audio and a microphone capture source for mic audio.
  - `Mic + System` needs a Windows mixdown pipeline. NAudio can capture both, but mixing sample formats reliably needs a dedicated step.
- Permissions:
  - Mac checks Microphone and Screen Recording permissions.
  - Windows should show device availability, default input device, and loopback readiness instead.
- Secret storage:
  - Mac uses Keychain.
  - Windows should use Credential Manager or DPAPI-protected local storage.
- UI:
  - Mac is SwiftUI/AppKit.
  - Windows scaffold uses WPF/MVVM.
- Packaging:
  - Mac builds `.app`, zip, and dmg.
  - Windows should build MSIX or an installer after the capture path is stable.

## Recommended Milestones

1. Build and launch WPF shell.
2. Verify mic-only `.wav` recording.
3. Verify system-only WASAPI loopback `.wav` recording.
4. Implement `Mic + System` by writing separate temp tracks, then mix or encode on stop.
5. Port session manifests and interrupted-recording recovery.
6. Port transcription queue and provider clients.
7. Add Windows credential storage and setup health strip.
8. Package signed Windows build.

