# VoxKey

A Windows-only, system-tray dictation app that runs entirely on your own NVIDIA GPU.
Hold **Right Ctrl**, speak, let go — the text is transcribed, tidied and pasted into
whatever has focus. Nothing leaves the machine.

See [resources/SPEC.md](resources/SPEC.md) for the full specification this implements.

## Requirements

- Windows 10 1809+ or Windows 11, x64
- An NVIDIA GPU with a CUDA 12+ driver (the app refuses to start without one)
- 6 GB+ VRAM for the optional AI cleanup pass; below that it runs with rule-based cleanup only
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build

## Build and run

```powershell
./scripts/fetch-cuda-redist.ps1
dotnet build VoxKey.slnx
dotnet test --solution VoxKey.slnx
dotnet run --project src/VoxKey.App
```

The first line fetches the cuBLAS libraries llama.cpp needs to put the cleanup model on the
GPU (a 404 MB download from NVIDIA, checksum-verified). Skip it and everything still works,
but AI cleanup runs on the CPU at roughly ten seconds per dictation instead of half a second
— see [docs/MODELS.md](docs/MODELS.md).

On first run VoxKey downloads its speech models (~3.4 GB) into
`%LocalAppData%\VoxKey\models`, verifying every file against a SHA-256 pinned in
[`ModelCatalog.cs`](src/VoxKey.Core/Downloads/ModelCatalog.cs). Downloads resume if
interrupted.

## How it is laid out

| Project | What's in it |
|---|---|
| `src/VoxKey.Core` | Everything testable without a UI: settings, the hotkey state machine, audio capture, cleanup rules, the LLM safety net, the job pipeline, model downloads, GPU detection |
| `src/VoxKey.App` | WPF: tray icon, overlay pill, Settings, dialogs, the keyboard hook, paste mechanics, theming |
| `tests/VoxKey.Tests` | xUnit v3 — 220 tests covering the state machine, cleanup rules, safety net, settings, downloads and the pipeline |
| `tools/VoxKey.GpuCheck` | Tiny NVML probe the installer runs before copying any files |
| `tools/VoxKey.Spike` | Developer smoke tests: list microphones, record a clip, query the GPU, re-pin model checksums, and run the whole model pipeline headlessly |
| `tools/VoxKey.UiPreview` | Renders every window to PNG in both themes, so styling can be checked without clicking through the app |

## Status

Working end to end on an RTX 3060 Laptop: a 4-second dictation goes from speech to pasted
text in about a second (ASR ~250 ms on the CPU, AI cleanup ~700 ms on the GPU). Push-to-talk,
hands-free, Esc-cancel, shortcut passthrough and the no-text-field fallback are all verified
by hand; see [docs/TESTING.md](docs/TESTING.md) for what is checked and what is left.

**Known limitation:** VoxKey does not respond while an administrator window has focus — not
even the overlay. Windows does not deliver keystrokes to a normal app's keyboard hook when an
elevated window is in front, so the hotkey is never seen. Running VoxKey as administrator
would fix it at the cost of a UAC prompt on every launch; see
[docs/DECISIONS.md](docs/DECISIONS.md) entry 24.

Not done: the rest of the manual app matrix (other editors, elevated windows, multi-monitor
DPI, the 5-minute cap) and compiling the installer, which needs Inno Setup.

## Using it

| Action | Key |
|---|---|
| Push to talk | Hold **Right Ctrl** (longer than 250 ms) |
| Hands-free | Double-tap **Right Ctrl**; a single tap stops it. Auto-stops after 5 minutes |
| Cancel | **Esc** while recording — swallowed only then, so Esc works normally otherwise |
| Shortcuts | Right Ctrl is never swallowed, so Right Ctrl+C still copies. Any recording that press started is discarded |

Left-click the tray icon for Settings; right-click for the status line, **Copy last
transcription** and **Quit**.

## Where things are stored

| What | Where |
|---|---|
| Settings | `%AppData%\VoxKey\settings.json` |
| Models | `%LocalAppData%\VoxKey\models\` |
| Logs | `%LocalAppData%\VoxKey\logs\voxkey-YYYYMMDD.log` (7 days, never any transcript text) |
| Start with Windows | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |

Audio is never written to disk and only the most recent transcript is kept, in memory,
until the app exits.

## Further reading

- [docs/MODELS.md](docs/MODELS.md) — model files, CUDA natives, re-pinning checksums
- [docs/DECISIONS.md](docs/DECISIONS.md) — where the implementation had to choose, and why
- [docs/TESTING.md](docs/TESTING.md) — the automated suite and the manual test matrix
