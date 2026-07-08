# WSR UI Concept Board

This document pairs with:

- `artifacts/wsr-ui-concepts.svg`

## Flow Foundation

All UI directions are based on the same product loop:

```text
Choose Source -> Record Locally -> Review Playback -> Transcribe Explicitly -> Summarize -> Copy/Export
```

The app should optimize for:

- Capture confidence before and during recording.
- Clear local-first privacy boundaries.
- Fast review after stop.
- Explicit AI upload action.
- Calm repeated use on Windows.

## Concept 1 - Fluent Capture Console

Best default candidate for V1.

Shape:

- Top capture command strip.
- Left local library.
- Right selected-recording workspace.
- Transcript and summary in split panels.

Why it works:

- Closest to a native Windows productivity utility.
- Easy to implement with WPF Grid, Border, ListBox, TabControl, and Button.
- Keeps the recorder, library, and outputs visible without heavy navigation.

Potential issue:

- Needs strong empty/busy/error states so it does not feel like a generic admin screen.

## Concept 2 - Waveform Studio

Best if the product should feel more like an audio recorder than a notes tool.

Shape:

- Central waveform/timeline as the hero.
- Source and meters around the capture stage.
- Right inspector for metadata and AI session.
- Transcript/summary below or in tabs.

Why it works:

- Strong recording confidence.
- Makes playback review feel natural.
- Creates a distinctive visual identity.

Potential issue:

- Requires waveform rendering and more responsive layout work.

## Concept 3 - Notes Workspace

Best if the main value is transcript and meeting-note output.

Shape:

- Compact capture dock.
- Left recording library.
- Center transcript document.
- Right summary/export panel.

Why it works:

- Makes the useful artifact, not the raw audio file, the center.
- Scales well for speaker labels, timestamps, and exported notes.

Potential issue:

- Recording controls can feel secondary unless the capture dock is very clear.

## Recommendation

Use **Concept 1: Fluent Capture Console** for the next implementation pass.

Borrow from:

- Concept 2: waveform/level confidence strip after core stability.
- Concept 3: richer transcript and notes workspace after transcription UX matures.

