# WSR Windows Sound Recorder - UI/UX Design Brief

Date: 2026-07-08

## Product Job

WSR is a local-first Windows recorder for one person who wants to capture meeting audio without adding a bot, cloud workspace, or complex project system.

The core job:

```text
Record safely -> confirm audio exists -> transcribe on demand -> summarize/copy/export
```

The UI should feel like a calm Windows utility: fast to scan, hard to misuse, and explicit about when audio stays local versus when it is uploaded.

## Primary Use Cases

1. Record a meeting from microphone only.
2. Record system audio only.
3. Record microphone plus system audio.
4. Immediately verify the saved audio with playback.
5. Rename a recording while the context is still fresh.
6. Transcribe a selected recording with ElevenLabs.
7. Read/copy transcript and summary.
8. Reopen older recordings from local history.
9. Understand readiness before recording: source, folder, AI key.

## User Anxiety To Design Around

- "Did it actually capture audio?"
- "Did I pick the right source?"
- "Where did the file go?"
- "Will this upload my private meeting?"
- "Can I recover if something breaks?"
- "Which action is safe to click while recording?"

## Recommended Information Architecture

### Persistent Top Area

Purpose: recording readiness and active recording control.

Contains:

- Source selector
- Mic/system meters
- Timer
- Primary Record/Stop button
- Compact readiness strip: folder, source, AI key

Avoid:

- Large API key field in global chrome
- Dense secondary actions around the Record button
- Showing selected-recording metadata as if it were the next recording source

### Left Pane: Local History

Purpose: choose the artifact.

Each row should show:

- Display name
- Date/time
- Duration
- Source
- Status badges: Transcript, Summary, Warning

Avoid:

- File name as primary metadata
- Weak selected state
- Tiny repeated cards that feel like web dashboard tiles

### Main Pane: Recording Workbench

Purpose: review and transform the selected recording.

Sections:

- Selected recording header: name, path, metadata, confidence/readiness note
- Review actions: Play, Rename, Show folder, Delete
- AI action: Transcribe, Summarize, Copy notes
- Output panels: Transcript and Summary

### Settings / AI Session

Purpose: configure provider without dominating daily recording.

Should be:

- A right-side panel, flyout, or compact row in the workbench
- Clearly session-scoped if not persisted
- Privacy explicit: "Audio uploads only when you press Transcribe."

## Critical States

1. Empty state
   - No recording selected.
   - Show a short message and keep destructive/AI actions disabled.

2. Ready state
   - Source selected.
   - Folder writable.
   - Record button primary.

3. Recording state
   - Source locked.
   - History and selected-recording actions disabled.
   - Timer and levels dominate.
   - Stop button uses red/danger styling.

4. Saved/review state
   - Show confirmation near selected recording: duration, source, folder.
   - Make Play and Transcribe natural next actions.

5. Transcribing state
   - Keep selected recording stable.
   - Show inline progress in transcript panel.
   - Disable selection or prevent async writes to wrong target.

6. Error state
   - Error appears near the action that caused it, not only in footer.
   - Use human copy, not raw provider body.

## Design Principles

1. Trust first.
   Make capture source, local folder, and upload boundary visible.

2. Workflow over widgets.
   The layout should guide: Record -> Review -> Transcribe -> Summarize.

3. Windows-native calm.
   Use restrained surfaces, clear selection, semantic buttons, and predictable panes.

4. Disable impossible actions.
   Buttons should not rely on silent returns inside the ViewModel.

5. Generated text is read-only unless explicit save exists.
   Transcript/summary editors should be read-only until manual editing is supported.

## Candidate UI Directions

### Direction A - Recorder Workbench

Best default direction.

Layout:

- Top recorder console
- Left local library
- Right selected-recording workspace
- Transcript/Summary tabs or split panes

Strength:

- Fits the product flow.
- Easy WPF implementation.
- Works for frequent daily use.

Risk:

- Needs strong empty and busy states to avoid looking like a generic admin app.

### Direction B - Meeting Notes Studio

More editorial and transcript-focused.

Layout:

- Left recording session panel
- Center transcript reader
- Right summary/action items panel

Strength:

- Best after transcription.
- Makes transcript the hero artifact.

Risk:

- Recording controls may feel secondary during live capture.

### Direction C - Compact Command Center

Dense utility style.

Layout:

- Horizontal toolbar for source/timer/record
- Table-like recording history
- Bottom/right detail drawer

Strength:

- Efficient for power users with many recordings.

Risk:

- Less reassuring for first-time recording and less polished emotionally.

## Recommended Path

Use Direction A for V1.

Then borrow:

- Direction B's transcript focus after transcription exists.
- Direction C's dense history table only after recordings grow beyond simple history cards.

