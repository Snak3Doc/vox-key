# VoxKey

**[Download the installer](https://github.com/Snak3Doc/vox-key/releases/latest)** — Windows,
NVIDIA GPU required, no admin rights needed.

A Windows-only, system-tray dictation app that runs entirely on your own NVIDIA GPU.
Hold **Right Ctrl**, speak, let go — the text is transcribed, tidied and pasted into
whatever has focus. Nothing leaves the machine.

See [resources/SPEC.md](resources/SPEC.md) for the full specification this implements.

## Requirements

- Windows 10 1809+ or Windows 11, x64
- An NVIDIA GPU with a CUDA 12+ driver (the app refuses to start without one)
- 6 GB+ VRAM for the optional AI cleanup pass; below that it runs with rule-based cleanup only
- For cleanup **on the GPU**, a card of compute capability 5.0 or newer (GTX 900 series and
  up). VoxKey detects the architecture and downloads the CUDA build that card can use — CUDA
  13 for Turing and newer, CUDA 12 for Maxwell, Pascal and Volta, which CUDA 13 dropped.
  Anything older falls back to CPU cleanup, which works but takes seconds per dictation
  rather than half a second — see [docs/MODELS.md](docs/MODELS.md)
- 10 GB+ VRAM puts **speech-to-text on the GPU too**, which is 6x faster (33 ms against
  205 ms). VoxKey decides this per machine and fetches the full-precision model and
  sherpa-onnx's CUDA build on first run — 3.2 GB extra on a CUDA 13 card, 3.6 GB on CUDA 12,
  so cards below the threshold are not asked to download it. 10 GB is a conservative margin
  rather than a measured requirement — an 8 GB card very likely works — so Settings has a
  **Run speech-to-text on the GPU** toggle that overrides it in either direction — a card
  past the threshold can turn it off again to keep its VRAM free. Settings says something
  different to each card — an 8 GB card is told it has room, a 6 GB one is told not to — and
  `VoxKey.Spike gpuspeech --install` measures the question properly on a given card. See
  [docs/DECISIONS.md](docs/DECISIONS.md) entry 34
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

On first run VoxKey downloads its speech models (~3.4 GB, or ~7 GB on a card that clears the
10 GB VRAM gate and runs speech on the GPU) into
`%LocalAppData%\VoxKey\models`, verifying every file against a SHA-256 pinned in
[`ModelCatalog.cs`](src/VoxKey.Core/Downloads/ModelCatalog.cs). Downloads resume if
interrupted.

## Building the installer

```powershell
dotnet publish src/VoxKey.App -c Release -r win-x64 --self-contained false -o publish
dotnet publish tools/VoxKey.GpuCheck -c Release -r win-x64 --self-contained false -o publish/gpucheck
& "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe" installer/VoxKey.iss
```

Produces `installer/Output/VoxKey-1.0.0-setup.exe`, about 13 MB: a per-user install needing
no admin rights, which runs the bundled NVML probe first and refuses to install without a
usable NVIDIA GPU. No CUDA libraries are bundled — VoxKey reads the card's architecture on
first run and downloads the backend it can actually use, since CUDA 13 and CUDA 12 cover
different generations. See [docs/DECISIONS.md](docs/DECISIONS.md) entries 29–33.

It is unsigned, so the first person to run it sees SmartScreen's "More info → Run anyway".

## How it is laid out

| Project | What's in it |
|---|---|
| `src/VoxKey.Core` | Everything testable without a UI: settings, the hotkey state machine, audio capture, cleanup rules, the LLM safety net, the job pipeline, model downloads, GPU detection |
| `src/VoxKey.App` | WPF: tray icon, overlay pill, Settings, dialogs, the keyboard hook, paste mechanics, theming |
| `tests/VoxKey.Tests` | xUnit v3 — 331 tests covering the state machine, cleanup rules, safety net, settings, downloads, CUDA backend selection, audio gating and chunking, and the pipeline |
| `tools/VoxKey.GpuCheck` | Tiny NVML probe the installer runs before copying any files |
| `tools/VoxKey.Spike` | Developer smoke tests: list microphones, record a clip, query the GPU, re-pin model checksums, dry-run the GPU speech path (`gpuspeech`), drive the five-minute hands-free cap without talking for five minutes (`handsfree`), and run the whole model pipeline headlessly |
| `tools/VoxKey.UiPreview` | Renders every window to PNG in both themes (Settings twice: at its shipping height and tall enough to show every section), checks the clipboard round-trip, and probes what the paste step makes of the focused window |

## Status

Working end to end on an RTX 3060 Laptop (6 GB, CUDA 13.4). A four-second dictation goes from
speech to pasted text in about a second — ASR ~250 ms on the CPU, AI cleanup ~700 ms on the
GPU, with 2.7 GB of VRAM in use.

Verified by hand: push-to-talk, hands-free start and stop, Esc-cancel, shortcut passthrough,
the no-text-field and admin-window fallbacks, microphone unplug and reconnect, back-to-back
dictations, and Discord and Chrome as paste targets. The five-minute hands-free cap is the
one check from the spec's manual matrix that has not been run. Real use
found five bugs that the unit tests did not, all since fixed:

- the cleanup model reasoning out loud and blowing its token budget
- the elevation check reading a refusal that never came, so text was pasted at a window that
  ignored it and then lost
- short silent taps pasting words the user never said ("Okay.", "Yeah.")
- a hotkey release lost behind an elevated window, stranding the recording and swallowing the
  next press
- five-minute recordings taking 90 s to transcribe, because the encoder's cost is quadratic

See [docs/TESTING.md](docs/TESTING.md) for what is checked and what is left, and
[docs/DECISIONS.md](docs/DECISIONS.md) for why each call was made.

**Known limitation:** VoxKey does not respond while an administrator window has focus — not
even the overlay. Windows does not deliver keystrokes to a normal app's keyboard hook when an
elevated window is in front, so the hotkey is never seen. Running VoxKey as administrator
would fix it at the cost of a UAC prompt on every launch and a system-wide keyboard hook in
an elevated process; that trade was declined. Starting a dictation in an ordinary window and
*finishing* it with an admin window in focus does work: the text is left on the clipboard with
an "Admin window – copied" notice. See [docs/DECISIONS.md](docs/DECISIONS.md) entries 24–25.

Not done, and worth being plain about: nothing here has run on a card other than a 6 GB
RTX 3060 Laptop. The CUDA 12 path for Pascal and the GPU speech-to-text path above 10 GB of
VRAM are both built and unit-tested but have never executed on hardware that would take them
— a GTX 1080 Ti is the intended first test of both. Each has a measured fallback (CPU cleanup,
CPU speech) that VoxKey drops to when the GPU attempt does not verify. The Settings override
exists so an 8 GB card can try the GPU speech path without a rebuild; whether it is a good
idea there is genuinely unknown. `VoxKey.Spike gpuspeech` answers that on a given card
without committing to the switch — see [docs/TESTING.md](docs/TESTING.md).

Also outstanding: the remaining manual checks (VS Code, Slack, Windows Terminal, multi-monitor
at mixed DPI, theme switching while running), and installing on a machine that has never had
VoxKey, where the first run has to fetch everything from scratch.

## Using it

| Action | Key |
|---|---|
| Push to talk | Hold **Right Ctrl** (longer than 250 ms) |
| Hands-free | Double-tap **Right Ctrl**; a single tap stops it. Auto-stops after 5 minutes |
| Cancel | **Esc** while recording — swallowed only then, so Esc works normally otherwise |
| Shortcuts | Right Ctrl is never swallowed, so Right Ctrl+C still copies. Any recording that press started is discarded |

Left-click the tray icon for Settings; right-click for the status line, **Copy last
transcription** and **Quit**.

Two behaviours worth knowing about:

- **Silence is never transcribed.** A clip needs at least 100 ms of audio above −50 dBFS, so
  tapping the hotkey and saying nothing shows "Didn't catch that" rather than pasting a word
  the engine guessed at.
- **Long recordings are split at pauses.** Past 40 seconds the audio is cut into ~30-second
  pieces at natural pauses and transcribed separately, which keeps a five-minute dictation to
  roughly 29 seconds instead of 90. Cuts only ever land in silence; if you never pause, the
  whole thing is transcribed in one go and simply takes longer.

## Where things are stored

| What | Where |
|---|---|
| Settings | `%AppData%\VoxKey\settings.json` |
| Models | `%LocalAppData%\VoxKey\models\` |
| Logs | `%LocalAppData%\VoxKey\logs\voxkey-YYYYMMDD.log` (7 days, never any transcript text) |
| Start with Windows | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` |

Audio is never written to disk and only the most recent transcript is kept, in memory,
until the app exits.

## Licences

VoxKey's own code is [MIT](LICENSE). It bundles llama.cpp's CUDA backend (MIT) and
sherpa-onnx with ONNX Runtime (Apache-2.0 and MIT). The speech models and NVIDIA's cuBLAS are **not** bundled: they are downloaded on
first run, from Hugging Face and from NVIDIA's own published package respectively, each
verified against a pinned SHA-256. `THIRD-PARTY-NOTICES.txt` has the detail, including the
CUDA EULA terms that were checked.

## Further reading

- [docs/MODELS.md](docs/MODELS.md) — model files, CUDA natives, re-pinning checksums
- [docs/DECISIONS.md](docs/DECISIONS.md) — where the implementation had to choose, and why
- [docs/TESTING.md](docs/TESTING.md) — the automated suite and the manual test matrix
