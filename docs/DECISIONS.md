# Implementation decisions

Places where the spec was silent, ambiguous, or where reality differed from its
assumptions. Each one names the spec section it relates to.

## 1. A shortcut key during an established recording discards it (§3.4 / §6.1 / §11)

**The spec says both things.** §3.4 says "Any recording started by that Right Ctrl press
is discarded silently", and the §11 edge-case note says a Right Ctrl held past 250 ms
before the second key "starts a recording, then discards it on the second key… The start
cue will have played: an accepted minor glitch." But the transition list in §6.1 says
"Recording + any other key down (except Esc): ignore it… recording continues."

**Chosen: discard**, matching §3.4 and §11.

**Why:** if it kept recording, pressing Right Ctrl+C after a 300 ms hold would copy *and*,
on release, paste a stray dictation into the document. Losing a dictation you then redo is
the lesser harm, and it is consistent with "shortcuts always work". The behaviour is a
single named constant,
[`HotkeyStateMachine.DiscardRecordingOnOtherKey`](../src/VoxKey.Core/Hotkeys/HotkeyStateMachine.cs),
so flipping it is a one-line change with tests either side.

## 2. A long hold during hands-free does nothing (§6.1)

§6.1 says hands-free stops on "Right Ctrl down then up (a tap, < 250 ms, no other key
between)". Taken literally, holding the key for 400 ms and releasing does nothing. That is
what is implemented, because the alternative — treating any release as a stop — would make
a Right Ctrl+C shortcut stop the recording whenever the timing slipped. Worth watching in
the manual test pass; users may find it surprising.

## 3. Parakeet runs int8 on the CPU because the GPU is better spent on the LLM (§2, §12)

This entry has been rewritten twice, which is the point of keeping it.

First it said the CPU build was used because sherpa-onnx ships CUDA natives only as a GitHub
release archive. True, but it dressed up an unfinished job as a decision. The archive was then
fetched (only v2.0.1 has a Windows CUDA build; v2.0.2 and v2.0.3 are Linux-only, hence the
package pin) and everything was benchmarked:

| Export | Provider | Warm median | VRAM |
|---|---|---|---|
| int8 | CPU | 205 ms | — |
| int8 | CUDA | 469 ms | +195 MiB |
| fp32 | CUDA | **33 ms** | +3,375 MiB |

So the GPU *is* far better at this — with the fp32 export, 6x faster than the shipping setup.
int8 on CUDA is slower than on the CPU because ONNX Runtime has no efficient CUDA kernels for
quantised operators.

The deciding measurement was running fp32-on-GPU alongside Qwen. It fits, with 15 MiB spare,
and cleanup then collapses from 500 ms to 4,600–5,100 ms: **~705 ms total becomes ~4,935 ms**.
Trading 170 ms of ASR for 4.4 seconds of cleanup is a bad deal, and no headroom means anything
else touching the GPU breaks it.

Hence: int8 on the CPU for ASR, the whole GPU for the LLM. On a larger card the answer flips,
and `ParakeetService` discovers whichever export is in its model folder, so that is a
configuration change rather than a code change. Numbers in [MODELS.md](MODELS.md).

## 4. Text that cleans down to punctuation counts as nothing heard (§6.3, §6.2)

"Um, uh, erm." reduces to a bare "." once the fillers go. The rules in §6.3 do not cover
that, and pasting "." would be wrong, so `RulesCleanup` returns an empty string when
nothing with a letter or digit survives — which routes into §6.2's existing
"empty result → Didn't catch that" path.

## 5. Filler removal eats an adjacent comma on either side (§6.3)

§6.3 says fillers are removed "with optional adjacent comma" without saying which side.
Both are consumed, so "I think, um, that" becomes "I think that" rather than
"I think, that". Covered by tests in `RulesCleanupTests`.

## 6. The microphone stays open while Settings is visible (§3.6 vs §6.6)

§3.6 wants a live level meter while Settings is open; §6.6 wants the mic closed when idle
so Windows' "in use" indicator goes out. `AudioCaptureService` reference-counts the two
reasons to hold the device — a dictation and the meter — so the indicator is lit only
while Settings is actually on screen, which is a deliberate user action. A side benefit:
holding the hotkey with Settings open skips the device-open latency entirely.

## 7. Double-tap keeps the microphone open (§6.1)

A literal reading of §6.1 would stop capture on the second tap and start it again for
hands-free, paying the 30–100 ms device-open cost at the exact moment dictation starts.
Instead the buffer is reset and the stream kept
(`AudioCaptureService.RestartRecordingBuffer`), which is the same thing the "start capture
on key-down" rationale in §6.1 is arguing for.

## 8. Injected keystrokes are ignored by the hook

Not in the spec, but necessary: the `SendInput` Ctrl+V from a paste comes back round
through the low-level hook. Without filtering `LLKHF_INJECTED`, a paste from one queued
dictation would register as "another key pressed" and discard a recording the user had
just started — exactly the queued-dictations case §3.15 is meant to support.

## 9. The hook stays tiny; Esc swallowing is a flag

§12 warns that Windows silently unhooks slow callbacks. The callback classifies the key,
reads one `volatile bool` to decide whether to swallow Esc, raises an event and returns;
the state machine runs on the UI thread. The Esc key-up is swallowed alongside the
key-down, so the target app never sees half a keypress.

## 10. A missed timer tick does not lose audio (§6.1)

The 250 ms promotion is driven by a 25 ms timer. If the UI thread stalls past the
threshold and the key is then released, the state machine submits the recording rather
than discarding it as a tap — the user held the key long enough, so the audio is real.

## 11. Window placement is done in physical pixels (§6.7)

WPF's `Left`/`Top` are device-independent units relative to the window's current DPI,
which is wrong while the overlay is moving to a monitor with different scaling. Placement
goes through `SetWindowPos` with physical coordinates from `GetMonitorInfo` and
`GetDpiForMonitor`, and repositions on `DpiChanged`.

## 12. Compiled XAML uses relative pack URIs; runtime code uses absolute ones

A relative pack URI in compiled XAML resolves against the *entry* assembly. That is right
for `VoxKey.exe` but breaks when another host loads these windows, so `ThemeService` and
the asset loaders use absolute `pack://application:,,,/VoxKey;component/...` URIs, and the
UI preview tool supplies its own `App.xaml`.

## 13. Single instance uses `createdNew`, not `WaitOne`

A named mutex is reentrant for the thread that owns it, so `WaitOne` hands a second caller
*in the same process* a false win. `new Mutex(false, name, out var createdNew)` does not.
Caught by a test before it could ever be seen in the app.

## 14. The clipboard snapshot is best-effort per format (§6.5)

§6.5 lists six formats to preserve. One awkward format (a delayed-render image, say) must
not cost the rest of the snapshot, so each is copied in its own try/catch and whatever
succeeds is restored. Formats outside that list are a documented casualty, as the spec
allows.

## 15. Thinking is disabled by prefilling the empty block (§6.4)

§6.4 says Qwen's thinking "must be disabled (via the chat template's no-thinking option)".
`LLamaSharp.LLamaTemplate` does not expose that flag, and the spike showed why it matters:
once the model was on the GPU it sometimes genuinely reasoned out loud, blew through
`maxTokens` mid-thought, and the truncated reply still contained `<transcript>` tags — so
the safety net threw the whole thing away and that dictation lost its cleanup.

`LlmCleanupService` now appends `<think>\n\n</think>\n\n` to the prompt after the
assistant header, which is exactly what Qwen's own template emits when `enable_thinking` is
false: the model resumes after a thinking block it believes it has already finished. With
that in place the spike shows no `<think>` output at all and every case accepted.
`LlmSafetyNet.Unwrap` still strips the tags, as the spec asks, but as a second line of
defence rather than the mechanism.

## 16. GPU usage is measured, never assumed (§6.9, §12)

Both sherpa-onnx and llama.cpp fall back to the CPU *silently* when their CUDA libraries
cannot load. Reporting the provider we asked for would make the Settings footer and the
log lie. So `ParakeetService` only requests CUDA when the CUDA natives are really loaded,
and `LlmCleanupService` measures VRAM across the model load and reports what actually
happened. See [MODELS.md](MODELS.md) for the measurements.

## 17. The CUDA backend is completed at build time, not documented as a manual step

LLamaSharp's CUDA backend package is not self-sufficient: `ggml.dll` imports `ggml-cpu.dll`,
which ships only in the CPU folders, and `ggml-cuda.dll` imports cuBLAS, which nothing in the
chain redistributes. Rather than leave two "copy these files" steps in a README that someone
will skip, the `CompleteCudaBackend` target in the app and spike projects copies both into
place on every build, and warns when cuBLAS is absent. Fetching cuBLAS stays a deliberate
opt-in (`scripts/fetch-cuda-redist.ps1`) because it is a 404 MB download from NVIDIA.

## 18. A loaded ASR model is smoke-tested before it is called Ready (§6.9)

sherpa-onnx's C API signals a failed initialisation by returning a null handle rather than
throwing, so `new OfflineRecognizer(config)` "succeeds" and the failure only surfaces as a
`NullReferenceException` on the first real dictation. Found for real: the fp32 export on CUDA
without cuDNN present. The app would have logged "Hotkey is live" and then failed every
dictation, with no fallback taken.

`ParakeetService` now decodes 100 ms of silence before reporting `Ready`, so a provider that
failed quietly is caught while there is still a CPU fallback to take. Verified: with cuDNN
missing the log shows the smoke test failing and the provider falling back to CPU, and
transcription then works.

## 19. The CUDA folder is added to the process DLL search path (§6.9)

`NativeLibrary.Load` with an absolute path resolves that module's own static imports from its
folder, but nothing more. ONNX Runtime loads cuDNN, cuBLAS and the rest *later*, by plain file
name, and that search uses the process DLL search order — which does not include wherever the
provider came from. So cuDNN sat next to the provider and still failed to load.
`NativeLibraryLoader` now calls `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS)`
and `AddDllDirectory` for the CUDA folder.

## 20. A smaller LLM would fit everything on the GPU, and is still the wrong trade (§3.11, §6.4)

Qwen3.5-2B at Q6_K (1,502 MiB) leaves room for the fp32 ASR export on the GPU: 5,029 MiB of
6,144 with 1,115 MiB spare, and ~315 ms end to end against the shipping ~705 ms. Twice as
fast, comfortably within VRAM.

It was rejected on measured quality. Given identical fp32 ASR output, the 2B left
"on Tuesday. No, Wednesday." unresolved where the 4B produced "on Wednesday.", and spelled a
custom vocabulary term "SnakeDock" where the 4B produced "SnakeDoc". Resolving self-corrections
and honouring the vocabulary are the two reasons the LLM pass exists, so losing them to save
390 ms on an already sub-second path is a bad trade. Numbers in [MODELS.md](MODELS.md).

## 21. Q4_K_M stays, because Q6_K produced identical output (§2)

The spec chose Q4_K_M when the plan had Parakeet sharing the GPU. It does not, so ~3.3 GB is
free and the larger quants fit. Q6_K (3,363 MiB) was tested against the 12-case cleanup set
and produced **byte-identical output on all twelve**, at a slightly slower 578 ms against
519 ms. No gain, +749 MiB VRAM, +900 MB download: Q4_K_M stays.

## 22. The Light prompt pins British spelling (§6.4)

The 12-case set caught the model rewriting "summarise" as "summarize" — an edit "keep the
speaker's own words" forbids, and one no amount of extra precision fixes, since it is an
instruction gap rather than a quantisation artefact. The prompt now forbids converting
British spellings, `CleanupPromptBuilderTests` guards the rule, and the case passes.

## 23. Capture starts on key-down, and that settled the pre-roll question (§4, §6.1)

§6.1 opens the microphone the moment the hotkey goes down, before the 250 ms hold threshold
decides whether this is a recording at all, so a tap simply throws away a few hundred
milliseconds of audio. The pre-roll ring buffer in §4 was the fallback if that proved
insufficient.

Hand-testing found no clipped first syllables, so the fallback is unnecessary and the stretch
goal can be closed rather than carried. Had capture started at the 250 ms mark instead, the
first word would have been cut every time.

## 24. VoxKey cannot respond at all while an elevated window has focus (§3.14, §11)

Hand-testing found something the spec did not anticipate. §11 lists pasting into elevated
windows as unsupported, with "clipboard + notice" as the fallback, which assumes the hotkey
still works and only the paste fails.

It does not work at all. A `WH_KEYBOARD_LL` hook installed by a medium-integrity process is
skipped for input destined for a higher-integrity window — User Interface Privilege Isolation,
working as designed. VoxKey runs `asInvoker`, because §2 and §10 step 27 chose a per-user
install with no admin rights, so while an admin window has focus it never receives the hotkey:
no recording, no overlay, no notice.

The three ways out were all rejected:

- **Run VoxKey elevated.** Works, but forces a UAC prompt at every launch, breaks the
  no-admin install, stops `Start with Windows` working through the HKCU Run key, and puts a
  system-wide keyboard hook inside an administrator process. A large security cost for
  dictating into a terminal.
- **`uiAccess="true"`.** The documented middle path, and the right one in principle, but it
  requires an Authenticode-signed binary installed under Program Files. §2 ships unsigned on
  purpose.
- **Accept and document.** Chosen.

So §3.14's "Admin window – copied" is reachable only by the other route: dictate into an
ordinary window, then switch to an elevated one while the job is still processing, which
§6.5's "paste wherever focus is now" explicitly allows. Decision 25 is about getting that
route right.

## 25. The elevation check was reading a refusal that never came (§6.5)

§6.5 says to treat a foreground process whose token cannot be read as elevated. The original
code looked for `ERROR_ACCESS_DENIED` from `OpenProcess` — but
`PROCESS_QUERY_LIMITED_INFORMATION` is *granted* across integrity levels by design, so that
call succeeds against an elevated process and reveals nothing. The refusal arrives one step
later, from `OpenProcessToken`, and that was being treated as "could not determine" and so as
"not elevated".

The effect: VoxKey would fire Ctrl+V at a window that ignores it under UIPI, show no notice,
and then restore the clipboard 150 ms later — losing the dictation silently. `TryGetIntegrityLevel`
now reports access-denied distinctly and the caller treats it as elevated.

This cannot be covered by a unit test, since it needs a real elevated process, so
`VoxKey.UiPreview elevation` prints the paste step's verdict for whatever window has focus.

Confirmed in use afterwards: a dictation begun in Notepad and finished with an elevated
Command Prompt in focus logged "An elevated window has focus; leaving the text on the
clipboard" and `paste AdminWindow`, with the text preserved on the clipboard.

## 26. Silence is rejected before ASR, because Parakeet invents words for short clips (§6.2)

Hand-testing found that tapping the hotkey just past the hold threshold and saying nothing
pasted a word the user never said: "Okay.", "Yeah.", "Mm-hmm.", "True." The log split cleanly
— every clip of 0.2–0.6 s produced a word, every clip over 1.2 s correctly produced nothing.
Parakeet returns an empty string for a second or more of silence, but on a very short silent
clip it emits its highest-prior token instead.

Nothing downstream could catch it. §6.3 deliberately keeps "okay" and "yeah" because they
carry meaning, and §6.4 skips the LLM under four words, so a single invented word reaches the
clipboard untouched. §6.2's "empty result → Didn't catch that" never fires, because the result
is not empty.

`SpeechDetector` therefore gates the pipeline ahead of the ASR call: a clip needs at least
100 ms of audio above −50 dBFS to be transcribed at all. Both numbers are measured rather
than guessed:

- Room noise on the test machine sat at −61 to −75 dBFS and speech at a normal distance
  reaches −40 to −20 dBFS, so −50 sits in the gap with margin either side.
- The 100 ms floor stops a single click passing, which matters because VoxKey's own start cue
  is ~18 ms at about −19 dBFS — a per-window check would have been tripped by the app's own
  sound. Even a short word runs well past 100 ms.

Confirmed by hand afterwards: eight silent taps of 0.5–0.9 s were all rejected, while single
spoken words of 0.7–0.8 s and deliberately quiet speech still transcribed. The gate also
skips the ASR call, so a stray tap now costs nothing.

## 27. The machine checks the real key state, because key-ups go missing (§6.1)

Found by hand: hold the hotkey in an ordinary window, switch to an elevated one, release it
there. The release is never delivered to our hook — the same UIPI boundary as decision 24, but
this time it is the *up* that is lost — and three things went wrong at once.

The machine stayed in `Recording` with the microphone open, so releasing appeared to do
nothing. Esc then cancelled it, which correctly discards (§3.5) but costs the user the
dictation they had just spoken. And because the auto-repeat guard in `HandleIdle` still had
the key marked as physically down, the *next* press was swallowed as a repeat; only the press
after that worked, because the intervening release finally cleared the flag.

`SyncHotkeyState` now reconciles the machine against `GetAsyncKeyState` on every 25 ms pulse,
and a release that never arrived is handled exactly as a release would have been. A stranded
recording therefore completes and pastes rather than being lost, and the stale flag clears so
the next press arms normally. `NeedsTicks` had to widen to cover `Recording` and any state
where the key is believed held, since those are precisely the cases that need watching, and
`ForceIdle` now clears the flag too — the microphone-disconnect path had the same trap.

The general lesson, and the reason this is recorded rather than quietly patched: input state
cached from a hook is a guess, not a fact, because the hook is not guaranteed to see every
event. Anything derived from it needs a way back to the truth.

## 28. Long recordings are transcribed in pieces (§3.3, §6.2)

§3.3 allows hands-free recordings up to five minutes, and one was finally tried. It worked,
and took 103 seconds to produce text: 90 s of transcription and 12 s of cleanup.

Benchmarking across durations showed why. Parakeet's cost per second of audio is flat at
about 65 ms up to 30 s, then rises — 82 at 60 s, 115 at 120 s, around 210 at 300 s — because
the encoder's attention is quadratic in sequence length. Transcribing a long recording whole
is the wrong shape of operation.

`AudioChunker` splits anything over 40 s into ~30 s pieces, cutting in the middle of the
longest pause near each boundary. The pieces are transcribed in order and the transcripts
joined. Measured end to end since, with `VoxKey.Spike handsfree 300 --transcribe`: **28.9 s
for five minutes** rather than 63–90 s. An earlier extrapolation here said 19 s; that came
from a warm benchmark median rather than a single pass per piece, and was never measured.

**A cut is only ever made at a genuine pause.** The first version forced a cut at the target
when the speaker had not paused, trading accuracy for latency; that was the wrong default and
was corrected. The search now looks ahead instead, and if there is no pause left the
remainder is transcribed whole however long it takes. The reasoning is that a cut through
speech makes Parakeet invent a plausible wrong word on *both* sides of the join — a silent
corruption of the user's words — whereas the cost of not cutting is only waiting. Latency is
visible and recoverable; a wrong word in pasted text is neither.

Recordings at or under 40 s — nearly all of them — take exactly the old path, so the common
case carries no risk from this.

The remaining cost for a five-minute dictation is then the LLM's ~12 s, which is a separate
question: its 2,048-token context is close to full at that length.

## 29. cuBLAS is downloaded on first run, not bundled (§10 step 27)

The installer had a choice: bundle NVIDIA's cuBLAS (523 MB) so GPU cleanup works out of the
box, or leave it out and have everyone silently fall back to CPU cleanup at ten seconds a
dictation.

Neither. VoxKey downloads it on first run, beside the speech models, through the same
`FileDownloader` the models already use — pinned URL, pinned SHA-256, resumable, with a row
in the existing download window. The installer stays around 15 MB, which is small enough to
send over chat, and a machine on an older driver never fetches half a gigabyte it cannot use.
Measured: 404 MB downloaded, verified and extracted in 17 seconds.

The extracted libraries live in `%LocalAppData%\VoxKey
untime\cuda13`, which is added to
the process DLL search path at startup. Verified afterwards that llama.cpp still reports
`offloaded 33/33 layers to GPU` loading cuBLAS from there rather than from the build output.

Outstanding before distribution: NVIDIA's redistribution terms should be checked now that
VoxKey performs the download itself rather than the user running a script (spec §10 step 28).

## 30. llama.cpp's CUDA backend is bundled, cuBLAS is not (§10 step 27)

Two GPU binaries, two different answers, for a reason worth writing down.

`ggml-cuda.dll` is 135 MB and is **bundled**, which makes the installer 128.5 MB. It is MIT
licensed, so redistributing it raises nothing, and the installer goes out as a private GitHub
Release where 128 MB is unremarkable and downloaded once per person. Moving it to first run
would save 113 MB on a file nobody downloads twice, at the cost of another required step in
the first-run path — the most fragile part of the app — and it is dwarfed by the 3.2 GB of
models fetched there anyway.

cuBLAS is 523 MB and is **downloaded** (decision 29). The size is the obvious difference, but
not the deciding one: it is NVIDIA's redistributable, so fetching it from NVIDIA rather than
shipping a copy sidesteps a licensing question entirely.

Both are useless on a driver too old for CUDA 13, but only one of them is worth the extra
machinery to avoid sending.

An earlier estimate in conversation put the bundled installer at about 15 MB. That was wrong
by eight times: it accounted for cuBLAS and overlooked `ggml-cuda.dll`. The real figure is
128.5 MB, measured.

## 31. The published CUDA backend needed completing too (§10 step 27)

Installing the built installer found a bug nothing else could. `CompleteCudaBackend` copies
`ggml-cpu.dll` into the CUDA backend folder — `ggml.dll` imports it and the CUDA package does
not ship it (decision, MODELS.md) — but that target runs `AfterTargets="Build"` and writes to
`$(OutDir)`. `dotnet publish` writes somewhere else, so the published folder never got the
file, and the installer shipped a CUDA backend that could not load.

The symptom in the installed app: `Failed Loading ... ggml.dll`, then AI cleanup silently
never starting. Every user would have had CPU-only cleanup at ten seconds a dictation, with
one log line to explain it. The build was clean, 267 tests passed, and running from the build
folder worked perfectly, because that folder *had* been completed.

A second target now does the same for `$(PublishDir)`, and errors the build if the file is
missing from a publish rather than letting it ship broken.

The lesson is about where testing stops: "it works when I run it" and "it works when a user
installs it" are different claims, and only the second one is the product. Everything about
this bug lived in the gap between them.

## 32. The cuBLAS licence was checked, and downloading beats bundling for it (§10 step 28)

Spec step 28 asked for the redistribution terms to be checked. They were.

NVIDIA's cuBLAS is under the CUDA Toolkit EULA (LicenseRef-NVIDIA-Proprietary), which ships
inside the package itself as License.txt. Attachment A lists `cublas.dll` and `cublasLt.dll`
among the files that "may be distributed with applications developed by you, including
certain variations of these files that have version number or architecture specific
information", so bundling them would most likely have been permitted too.

VoxKey meets every condition in §1.1.2 either way — material additional functionality, the
libraries accessed only by VoxKey, unmodified, never standalone, no endorsement implied. But
downloading rather than bundling means VoxKey never redistributes NVIDIA's binary at all: the
user's machine fetches NVIDIA's own published package from NVIDIA's own publisher account.
Decision 29 chose that for size and first-run reasons; it turns out to be the more
conservative licensing position as well.

Two points the EULA does not settle, noted in THIRD-PARTY-NOTICES.txt rather than guessed at:
Attachment A names `cublas.dll` and not `cublas64_13.dll`, and the EULA does not address an
application triggering a download as distinct from redistributing a copy. NVIDIA's own
contact for this is nvidia-compute-license-questions@nvidia.com.

One clause constrains VoxKey's own licence: §1.2(5) forbids using the SDK "in any manner that
would cause it to become subject to an open source software license", including one requiring
it to be "Redistributable at no charge". A permissive licence for VoxKey's code is unaffected;
a strong copyleft one would want thought, though the question is weaker still given nothing of
NVIDIA's is redistributed.

This is a reading of the licence text, not legal advice.

## 33. The CUDA backend is chosen by the card's architecture, and downloaded (§10 step 27)

A friend's GTX 1080 Ti exposed this. CUDA 13 dropped every architecture below compute
capability 7.5 — Maxwell, Pascal and Volta — and NVIDIA's libraries followed, so a 1080 Ti
(sm_61) cannot use the CUDA 13 backend at any driver version. The build shipped CUDA 13 only,
which silently excluded every GTX 900 and 1000 series card and the Titan V from GPU cleanup.

Decision 30 chose CUDA 13 over CUDA 12 because `ggml-cuda.dll` was 141 MB rather than 537 MB,
and described the cost as "needs a 580-series driver". That was wrong: it is an architecture
cutoff, permanent for those cards, not a driver version.

Shipping both backends would mean 670 MB in the installer to cover one card or the other.
Instead VoxKey now bundles neither: `GpuService` reads the compute capability through NVML,
`CudaCatalog` picks the newest backend the card can run, and `CudaRuntimeService` downloads
that one with the NVIDIA libraries it needs — cuBLAS for both, plus the CUDA runtime for
CUDA 12, which does not link it statically the way CUDA 13 does.

| Card | Backend | Download |
|---|---|---|
| Turing and newer (≥ 7.5) | cuda13 | ~527 MB |
| Maxwell to Volta (5.0–7.2) | cuda12 | ~758 MB |
| Older than Maxwell | none | CPU cleanup, explained in the log |

The installer went from 128.5 MB to **13.3 MB**, since only the CPU backend is bundled now —
and that bundle is what supplies `ggml-cpu.dll`, which both CUDA packages import but neither
ships (decision 31). The service copies it into the downloaded folder and refuses to report
success without it.

This reverses decision 30, which was made without knowing CUDA 13's architecture floor.

## 34. Speech-to-text moves onto the GPU on a card with 10 GB of VRAM (§12)

The measurements in decision 15 were taken on a 6 GB RTX 3060 Laptop, where fp32 ASR on the
GPU is 6x faster (33 ms against 205 ms) but leaves the cleanup model 15 MiB of headroom and
collapses it from 500 ms to ~4,900 ms. That made the whole pipeline 7x slower, so the shipping
configuration put ASR on the CPU — a conclusion about *that card*, not about the approach.

A card with room makes it a clear win. VoxKey now decides per machine:

| VRAM | Speech-to-text | Extra first-run download |
|---|---|---|
| < 10 GB | int8 on the CPU, 205 ms | none |
| ≥ 10 GB | fp32 on the GPU, 33 ms | fp32 export (2.3 GB) + sherpa-onnx CUDA build and cuDNN (0.8 GB on CUDA 13, 1.3 GB on CUDA 12) |

**Why 10 GB and not 8, and why that is a guess.** The two models are 2,701 MiB and 3,375 MiB
of weights, 6,076 MiB before a single compute buffer. An 8 GB card clears that with about
2,100 MiB spare — and the one configuration measured near that much headroom (fp32 speech plus
the 2B cleanup model, 1,115 MiB spare) ran fine, at 219–367 ms. **On the evidence, 8 GB should
work.**

10 GB is not a measured requirement, then; it is a margin, chosen because the failure mode is
not graceful (llama.cpp spilling, cleanup going ten times slower) and nobody here has an 8 GB
card to find the cliff on. The specific thing unmeasured is the gap between a model's load
footprint and its peak during a decode: ONNX Runtime's CUDA allocator grows its arena as it
runs, and every VRAM figure in this repo was taken at load. The margin covers a quantity
nobody put a number on.

So the number is held loosely, three ways. `CudaCatalog.GpuSpeechVramThresholdMiB` is a single
constant. The Settings override (below) lets a card decide for itself. And
`VoxKey.Spike gpuspeech --install` now measures the missing number directly — peak VRAM while
decoding 3 s, 10 s and 30 s of audio, plus cleanup timed with and without the speech model
resident. The first 8 GB or 10 GB card to run it settles this properly, and the gate should
move to match what it finds rather than staying at a round number chosen for comfort.

**Three things had to be separated.** The fp32 export is a different Hugging Face repo and
keeps its encoder weights in an external 2.4 GB `encoder.weights` file, so it gets its own
model folder. sherpa-onnx's CUDA build is a different package from llama.cpp's CUDA backend
and needs cuDNN, which llama.cpp does not, so it installs into `{flavour}-speech` alongside
rather than into the cleanup backend's folder. A card can therefore have cleanup on the GPU
and speech on the CPU, which is what every card under the gate does.

**It still has to prove it worked.** sherpa-onnx's CPU build accepts `provider="cuda"`, prints
"Fallback to cpu!" and carries on, which would have VoxKey reporting the GPU while running on
the CPU. `ParakeetService` asks for CUDA only once the CUDA natives are loaded, runs a
one-frame decode, and checks that VRAM actually grew by more than 512 MiB — if it did not, the
load is treated as failed and `AppHost` falls back to the int8 model on the CPU, which is why
that model is downloaded on every machine regardless.

**The gate can be overridden.** 10 GB is a guess with a margin on it, and the card it is most
likely wrong about is the 8 GB one, where the pair fits on paper and nobody here can test it.
Rather than pick a number and make everyone else live with it, Settings has a **Run
speech-to-text on the GPU** toggle, off by default, that ignores the VRAM gate.

**One gate, but not one message.** The first version of this told every card under the gate
the same thing, which served none of them: a 6 GB card was measured failing badly here, while
an 8 GB card has more projected headroom than the one configuration measured running well.
Both are "under 10 GB". `CudaCatalog.OutlookFor` splits them on projected headroom —
discouraged under 500 MiB, uncertain to 1,500, promising above — and Settings and
`VoxKey.Spike gpuspeech` both read from it, so the advice cannot drift between them. A 6 GB
card is now told not to; an 8 GB card is told it has room and what it would cost. The gate
itself does not move: "promising" is advice, not a decision, and the card still waits to be
asked. The outlook also accounts for AI cleanup being switched off, which frees the 2,701 MiB
it would have held and turns the same 6 GB card from "don't" into "fine".

**It overrides the gate in both directions.** The first version only let a card turn GPU
speech *on*, and disabled the checkbox once a card cleared the gate — nothing to override,
the reasoning went. That was wrong: the speech model holds about 3.3 GB of VRAM, and someone
with a 12 GB card may well want it back for a game. So the setting is a `bool?` — true, false,
or null meaning "let the gate decide" — and the checkbox is live on any card that can run GPU
speech at all. A card past the gate gets it ticked by default and can untick it; a card under
the gate can tick it. An explicit choice has to beat the gate in both directions, or an
unticked box would silently re-tick itself on the next launch.

The one thing no preference can do is conjure a runtime for an architecture that has none.
`CudaCatalog.CanRunGpuSpeech` is a hard capability check that sits outside the setting, so a
Kepler card stays on the CPU however the box is left, and there the checkbox is disabled
because ticking it could only mislead.

Renaming the setting needed care: the boolean it replaced could only ever mean "force on", so
a stored `false` carried no choice at all. `Normalise` folds a legacy `true` into the new
setting and leaves a legacy `false` as null, rather than inventing an explicit "off" that
would then override the gate on a large card.
It takes effect at startup rather than instantly, because switching may mean a 3.2 GB
download (3.6 GB on a CUDA 12 card, whose speech runtime is larger), and the log says plainly when the GPU path was forced rather than chosen, so a
"why did cleanup get slow" report has the answer in it.

One trap had to be closed. Cancelling a first-run download normally exits VoxKey, which is
right when the download is the speech model it cannot work without. For a download the user
triggered only by flipping this toggle, it would have been a trap: the app exits before the
tray or Settings exist, so the next launch asks again, and there is no way back to the
checkbox to undo it. When everything VoxKey actually needs is already on disk and the only
thing cancelled was the optional GPU speech path, it turns the setting back off, says so in
the log, and starts normally on the CPU.

**There is a way to check before committing.** `VoxKey.Spike gpuspeech` reports what the gate
makes of the card, exactly what the override would download and where, and what the VRAM
arithmetic predicts, without fetching anything. Where the arithmetic is comfortable but the
gate still says no — an 8 GB card — it says so plainly rather than hiding the disagreement.

With `--install` it measures instead of estimating: cleanup timed alone, then the
full-precision model loaded and verified to be in VRAM (sherpa-onnx's CPU build accepts
`provider="cuda"` and silently falls back, so the VRAM delta is the only honest check), then
peak VRAM sampled every 5 ms while decoding 3 s, 10 s and 30 s, then the same cleanups timed
again with both resident. On the 6 GB card here the dry run correctly says not to.

**Untested on real hardware.** Nobody on this project has a 10 GB card. The fp32-on-GPU and
VRAM numbers are measured, but the cuDNN download, the Pascal path and the whole gate above
10 GB are unverified — a 1080 Ti is the intended first test. The fallback exists for exactly
this reason, and the override is there so the threshold being wrong costs a checkbox rather
than a release.

## 35. Start with Windows is off by default (§3.19)

§3.19 specifies the toggle default as ON. It is now OFF, for two reasons.

The first is that the default could never take effect. `StartWithWindows.Reconcile` lets the
registry win over `settings.json`, which is right — the user may have turned the entry off in
Task Manager, and that choice has to outlive a settings file. But on a fresh install there is
no `VoxKey` value under HKCU `Run`, and the installer does not write one, so the first launch
read the absent key as "turned off", overrode the default and persisted `false`. Every new
install was already starting with Windows disabled; the spec's default was unreachable.

The second is that it is the better default anyway. A dictation tool that adds itself to every
login unasked is the kind of thing people resent finding later, and the checkbox is two clicks
away in Settings.

The fix is the smaller half: `AppSettings.StartWithWindows` now defaults to `false`, so the
code says what the app does. The reconcile logic is unchanged.

## 36. Quitting threw, because disposal crossed off the UI thread (§6.9)

Quitting from the tray logged an unhandled exception every time:

```
[ERR] Unhandled exception on the UI thread. | AggregateException: One or more errors
occurred. (The calling thread cannot access this object because a different thread owns it.)
   at VoxKey.App.App.OnExit(ExitEventArgs e) in App.xaml.cs:line 49
```

`AppHost.DisposeAsync` awaited `_pipeline.DisposeAsync().ConfigureAwait(false)` and then
disposed the overlay and the tray icon. The continuation after that await runs on a
thread-pool thread, and both of those are `DispatcherObject`s — `_overlay.Dispose()` closes a
`Window`, `_tray.Dispose()` disposes a `TaskbarIcon` — so each one failed its thread check.

Marshalling the continuation back is not available: `App.OnExit` blocks the UI thread on
`.Wait(5s)`, so a `Dispatcher.Invoke` would deadlock instead of throwing. Everything the UI
thread owns is therefore disposed *before* the await, while the method is still on that
thread. Nothing is lost by the reordering: `_disposed` is set first, and every callback that
could reach those objects is posted through the dispatcher, which is shutting down.

The app exited anyway before this fix — the handler logs and swallows UI-thread exceptions by
design (§10 step 25) — but the throw cut the rest of the teardown short. In the old order the
overlay came after the pipeline, audio, ASR and LLM but before the sound cues, the theme
service and the Settings view-model, so those three were never disposed, the theme's
`SystemEvents.UserPreferenceChanged` handler was left subscribed, and `_log.Dispose()` never
ran: no log in `%LocalAppData%\VoxKey\logs` contains the "VoxKey stopped." line it is
supposed to end with. Harmless at process exit, but it is also the reason the failure went
unnoticed for so long.
