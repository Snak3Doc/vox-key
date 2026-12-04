# Models and native libraries

## What gets downloaded

On first run VoxKey fetches these into `%LocalAppData%\VoxKey\models\`, verifying each
file's SHA-256 against [`ModelCatalog.cs`](../src/VoxKey.Core/Downloads/ModelCatalog.cs)
before it is used. `manifest.json` in that folder records what has been verified; it is
never trusted to decide *what* to download.

| Model | Files | Size |
|---|---|---|
| `parakeet-tdt-0.6b-v2` | `encoder.int8.onnx`, `decoder.int8.onnx`, `joiner.int8.onnx`, `tokens.txt` | ~661 MB |
| `qwen3.5-4b-instruct-q4_k_m` | `Qwen3.5-4B-Q4_K_M.gguf` | ~2.74 GB |

The Qwen download is skipped entirely when the GPU has under 5,800 MiB of VRAM.

### Why the int8 Parakeet export

The spec left the precision open until the spike. The int8 export is pinned because:

- it is ~661 MB against several gigabytes for fp32, and on the 6 GB cards this app
  targets Qwen wants most of the VRAM;
- the non-int8 repository splits its weights into ONNX external-data files, so it is not
  a drop-in swap (its `encoder.onnx` is only 42 MB — the weights live elsewhere);
- it is published by the sherpa-onnx maintainer, so it is the canonical export.

## Re-pinning after a model is updated

If a repository publishes a new revision, the pinned checksum will stop matching and the
download will be refused — by design. To re-pin:

```powershell
dotnet run --project tools/VoxKey.Spike -- catalog "https://huggingface.co/.../encoder.int8.onnx"
```

It prints the URL, exact byte count and SHA-256 in exactly the shape `ModelCatalog.cs`
uses. For Hugging Face LFS files the checksum comes from the `x-linked-etag` header, so
nothing is downloaded; anything else is streamed and hashed.

## CUDA native libraries for sherpa-onnx

**Optional, and measured to be slower here — see "GPU acceleration" below before bothering.**

sherpa-onnx publishes its managed bindings and **CPU** natives on NuGet, but its CUDA
build only as a GitHub release archive, and only up to **v2.0.1**: v2.0.2 and v2.0.3 ship
Linux GPU builds only. The sherpa-onnx packages are pinned to 2.0.1 so the managed bindings
match a native build that actually exists for Windows. VoxKey therefore:

1. looks for `native-cuda\sherpa-onnx-c-api.dll` next to `VoxKey.exe` and loads it first
   if present (an absolute `NativeLibrary.Load` also makes Windows resolve that DLL's own
   dependencies — ONNX Runtime, cuDNN, cuBLAS — from the same folder);
2. otherwise falls back to the CPU natives from NuGet.

`ParakeetService` then asks ONNX Runtime for the `cuda` provider and falls back to `cpu`
if that fails, logging which one it ended up on. The Settings footer and the log both
report it.

To try the CUDA build:

```powershell
./scripts/fetch-cuda-redist.ps1    # cuBLAS, which the CUDA provider also links against
./scripts/fetch-sherpa-cuda.ps1    # the sherpa-onnx CUDA build itself
dotnet build VoxKey.slnx
```

Then check the log for `Loaded CUDA natives` and `Parakeet loaded on cuda`. Delete
`native-cuda/` to go back to the CPU build.

This is the one piece the spec marked as the project's main technical risk (§12): running
ONNX Runtime CUDA and llama.cpp CUDA in one process. The CPU fallback for Parakeet is the
agreed answer if those fight, and it is wired in rather than bolted on — int8 on CPU is
still quick for a single utterance, and it leaves the whole GPU to the LLM.

## GPU acceleration: measured

The spike (`VoxKey.Spike pipeline`) was run on an RTX 3060 Laptop (6 GB, driver 617.42,
CUDA 13.4). Both models load together and the whole pipeline works.

| Stage | Where it runs | Measured |
|---|---|---|
| Parakeet (int8) | CPU, by choice | 3.0 s of audio in **~205 ms** (realtime factor 0.07) |
| Qwen3.5 4B Q4_K_M | **GPU**, 33/33 layers | **464–603 ms** per cleanup, 2,603 MiB model buffer |
| Both loaded | — | **2,853 MiB** of 6,144 MiB VRAM |

That is comfortably inside the spec's exit criteria: a short utterance goes through ASR and
cleanup in well under a second, and the two models together stay far below the ~5 GB bar.

### Parakeet runs int8 on the CPU — the full comparison

sherpa-onnx's NuGet natives are CPU-only, and asking them for `provider=cuda` does not fail:
they print `Please compile with -DSHERPA_ONNX_ENABLE_GPU=ON ... Fallback to cpu!` and carry
on. `ParakeetService` therefore only asks for CUDA when the CUDA natives are really loaded,
so the provider it reports is the truth.

Both exports were then benchmarked on both providers, warm, over a 3.0 s clip
(`VoxKey.Spike asrbench`):

| Export | Provider | Warm median | RTF | VRAM |
|---|---|---|---|---|
| int8 | CPU | **205 ms** | 0.068 | — |
| int8 | CUDA | 469 ms | 0.156 | +195 MiB |
| fp32 | CPU | 243 ms | 0.081 | — |
| fp32 | **CUDA** | **33 ms** | **0.011** | **+3,375 MiB** |

fp32 on the GPU is in a different league — 6x faster than the shipping configuration, 14x
faster than int8 on CUDA. int8 on CUDA is *slower* than on the CPU because ONNX Runtime's
CUDA provider has no efficient kernels for quantised operators, while the CPU build uses
AVX-512 / VNNI across 16 threads.

### But fp32 on the GPU starves the LLM, and loses overall

The fp32 encoder's weights are a 2,323 MB external-data file. Running it on the GPU alongside
Qwen was tried, and it technically fits — with **15 MiB to spare**:

| Configuration | ASR | Cleanup | Total | VRAM |
|---|---|---|---|---|
| **int8 CPU + Qwen GPU** (shipping) | 205 ms | 500 ms | **~705 ms** | 2,853 / 6,144 MiB |
| fp32 GPU + Qwen GPU | 35 ms | **4,600–5,100 ms** | **~4,935 ms** | 6,129 / 6,144 MiB |
| fp32 GPU, no AI cleanup | 35 ms | — | 35 ms | 3,525 / 6,144 MiB |

With no headroom, llama.cpp's generation collapses by a factor of ten and the pipeline ends up
**7x slower overall** — a 170 ms saving on ASR bought at the cost of 4.4 seconds on cleanup.
It would also break the moment anything else touched the GPU (a browser, a game; Steam was
already resident during these runs).

So the shipping configuration is int8 on the CPU for ASR and the whole GPU for the LLM. That
is the §12 trade-off the spec pre-authorised, now chosen on measurements rather than assumed.

On a card with more VRAM the answer flips: fp32 on the GPU is clearly the one to use, and
`scripts/fetch-sherpa-cuda.ps1` plus the fp32 export make that a configuration change rather
than a code change — `ParakeetService` discovers whichever export is in its model folder.

### Could a smaller LLM free up room for fp32 ASR on the GPU?

Yes, and it is tempting. Qwen3.5 ships at 0.8B, 2B, 4B, 9B and up; Qwen3.5-2B at Q6_K is
1,502 MiB against the 4B Q4_K_M's 2,614 MiB — and Q6_K is *less* quantised than the Q4 the
4B uses, so the only thing being given up is parameters.

Everything then fits comfortably, and is faster:

| Configuration | ASR | Cleanup | Total | VRAM | Headroom |
|---|---|---|---|---|---|
| int8 CPU + 4B Q4 GPU (shipping) | 205 ms | 424–791 ms | ~705 ms | 2,853 MiB | 3,291 MiB |
| fp32 GPU + 4B Q4 GPU | 35 ms | 4,600–5,100 ms | ~4,935 ms | 6,129 MiB | 15 MiB |
| **fp32 GPU + 2B Q6 GPU** | **35 ms** | **219–367 ms** | **~315 ms** | 5,029 MiB | 1,115 MiB |

Twice as fast end to end, with a gigabyte to spare. **But the 2B is measurably worse at the
two edits that matter most.** Run on identical fp32 ASR output:

| Case | 4B Q4_K_M | 2B Q6_K |
|---|---|---|
| "on Tuesday. No, Wednesday." | "on **Wednesday**." | "on **Tuesday. No, Wednesday**." |
| custom vocabulary "SnakeDoc" | "**SnakeDoc**" | "**SnakeDock**" |

The 2B left a self-correction unresolved (spec §6.4) and failed to honour a custom vocabulary
term (§3.11) — the two behaviours that make the cleanup pass worth having at all. Those look
like capability rather than quantisation noise, so a higher quant of the same 2B is unlikely
to recover them.

Keeping the 4B's weights *and* fp32 ASR on the card is not possible: 2,603 MiB plus 3,375 MiB
is 5,978 MiB of weights alone, leaving 166 MiB for every compute buffer. Shrinking the LLM
context does not bridge that, and the 4B's smaller quants (Q3_K_M at 2,187 MiB, IQ4_XS at
2,362 MiB) still overflow once buffers are counted.

So on a 6 GB card it is a straight choice: **best cleanup at ~705 ms, or twice the speed with
worse cleanup**. VoxKey ships the former, because 705 ms is already fast enough that halving
it changes nothing a user would notice, while dropping a self-correction is visible in the
pasted text every time.

Switching the LLM is a configuration change, not a code change — point `LlmCleanupService` at
a 2B GGUF.

Putting the fp32 export on the GPU is **no longer a manual step**: VoxKey now does it by
itself on a card with at least **10 GB** of VRAM, downloading the fp32 export and sherpa-onnx's
CUDA build on first run. 10 GB rather than the 8 GB first guessed at here, because the pair
needs 6,076 MiB of weights before any compute buffer, and the table above shows what happens
to llama.cpp when headroom runs out — 8 GB would leave about 2 GB, which is more than the
1,115 MiB that worked but close enough to the 15 MiB that did not that it is not worth
guessing on someone else's hardware. See decision 34.

### Would a higher quantisation of the 4B be better?

With Parakeet on the CPU the GPU has ~3.3 GB spare, so the 4B's larger quants fit easily and
the constraint that led the spec to Q4_K_M is gone. Q6_K (3,363 MiB) was downloaded and run
against the same 12-case set as Q4_K_M (2,614 MiB):

| Quant | Cases passed | Safety-net rejections | Mean cleanup |
|---|---|---|---|
| **Q4_K_M** | 12/12 | 0 | **491–519 ms** |
| Q6_K | 12/12 | 0 | 578 ms |

**The outputs were byte-identical on all twelve cases**, and Q6_K was slower. For a tightly
prompted transformation task with few-shot examples, the extra precision changes nothing
observable, so Q4_K_M stays: +749 MiB of VRAM and +900 MB of first-run download for no gain
is not a trade worth making.

### Long recordings are split, because Parakeet's cost is not linear

Measured with `VoxKey.Spike asrbench`, warm medians, int8 on the CPU:

| Audio | ASR | ms per second of audio |
|---|---|---|
| 3 s | 206 ms | 69 |
| 10 s | 633 ms | 63 |
| 30 s | 1,943 ms | 65 |
| 60 s | 4,897 ms | 82 |
| 120 s | 13,833 ms | 115 |
| 300 s | ~63,000 ms | ~210 |

Cost per second of audio is flat to about 30 s and then climbs steeply: the encoder's
attention grows with the square of the sequence length, so a hundred times the audio costs
far more than a hundred times the work. A real five-minute hands-free dictation took **90 s
to transcribe and 12 s to clean** — a 103-second wait before any text appeared.

`AudioChunker` therefore splits anything over 40 s into roughly 30-second pieces — the last
point on the curve where the cost is still flat — and the transcripts are joined afterwards.

**Cuts only ever land in a real pause.** The longest quiet stretch just before each target
boundary is preferred, found with the same windowed RMS that `SpeechDetector` uses. If the
speaker has not paused by then the search keeps looking ahead, and if they never pause at all
the remainder is transcribed whole, however long that takes. Waiting is the better trade: a
cut through speech would have Parakeet invent a plausible wrong word on both sides of the
join, and a wrong word is worse than a slow one.

Extrapolating from the table above — ten pieces at 1,943 ms each — suggested about 19 s. The
real figure is worse: `VoxKey.Spike handsfree 300 --transcribe` drives the whole path and
measures **28.9 s for 300 s of audio**, over 12 pieces of 16–29 s, at a realtime factor of
0.096 that stays flat across piece sizes.

The gap is the extrapolation's fault, not the chunker's. The 1,943 ms came from `asrbench`,
which reports a warm median over six passes of the same clip; a real dictation transcribes
each piece exactly once. **90 s → 29 s** is still the win, and the flat per-piece cost is the
thing that mattered — but 19 s was never measured and should not have been quoted as though
it had been.

Short recordings, which is nearly all of them, are passed through untouched and are
byte-for-byte unaffected.

### Using the GPU for ASR anyway

```powershell
./scripts/fetch-cuda-redist.ps1    # cuBLAS
./scripts/fetch-sherpa-cuda.ps1    # the sherpa-onnx CUDA build
# plus cuDNN 9 (about 575 MB unpacked) in native-cuda/, which the fp32 export needs
dotnet build VoxKey.slnx
```

Note that ONNX Runtime loads cuDNN by plain file name at runtime, which the process DLL search
order must cover — `NativeLibraryLoader` calls `SetDefaultDllDirectories` and `AddDllDirectory`
for exactly that reason. Without it, cuDNN sitting right next to the provider still fails with
`LoadLibrary failed for cudnn64_9.dll with error 2`.

### Getting llama.cpp onto the GPU took three fixes

All three are now handled by the build and by `LlamaRuntime`; this is what was wrong:

1. **LLamaSharp never looked in the CUDA folder.** It decides for itself whether CUDA is
   available, and on a machine with only the NVIDIA driver — no CUDA toolkit, so no
   `CUDA_PATH` — it decides no, logs `UseCuda: False`, and probes `vulkan` then `avx2`.
   `WithCuda(true)` does not override that. `LlamaRuntime` now names the library outright
   with `WithLibrary`, which skips the guess entirely.

2. **The CUDA backend folder is missing `ggml-cpu.dll`.** `ggml.dll` imports it, but the
   package ships it only in the CPU backend folders, so the CUDA folder cannot load at all.
   The `CompleteCudaBackend` MSBuild target copies it across from `avx2`.

3. **cuBLAS is not redistributed by anyone in the chain.** `ggml-cuda.dll` imports
   `cublas64_13.dll`, which LLamaSharp does not ship and the driver does not provide
   (drivers carry `nvcuda.dll` only).

   **The app downloads it on first run**, alongside the speech models and through the same
   verified, resumable machinery: `CudaRuntimeService` fetches NVIDIA's own 404 MB package,
   checks its SHA-256, extracts the two libraries into
   `%LocalAppData%\VoxKey
untime\cuda13` and deletes the package. About 17 seconds on a
   normal connection. `NativeLibraryLoader.AddSearchDirectory` puts that folder on the
   process DLL search path, so llama.cpp finds the libraries by plain name exactly as if they
   sat beside it.

   This keeps the installer at roughly 15 MB rather than 540 MB, and a machine that cannot
   use the GPU never downloads half a gigabyte it has no use for. For a build that has them
   in its output instead, `scripts/fetch-cuda-redist.ps1` puts them in `cuda-redist/` and the
   MSBuild target copies them across; the service checks both locations and skips the
   download when either has them.

Until step 3 is done the build prints a warning and the app runs AI cleanup on the CPU, which
takes **9–23 s per dictation** instead of half a second. `LlmCleanupService` measures VRAM
across the model load and reports `RunningOnGpu`, so this is visible in the log and the
Settings footer rather than silent.

### What this costs in the installer

| File | Size | Source |
|---|---|---|
| `ggml-cuda.dll` | 135 MB | `LLamaSharp.Backend.Cuda13.Windows` |
| `cublasLt64_13.dll` | 471 MB | NVIDIA redistributable |
| `cublas64_13.dll` | 52 MB | NVIDIA redistributable |
| everything else | ~5 MB | |

About **660 MB** of native libraries. The CUDA 12 backend is worse: its `ggml-cuda.dll` alone
is 537 MB and it additionally needs `cudart64_12.dll`, for roughly 1.07 GB. VoxKey therefore
targets **CUDA 13**, which requires a 580-series or newer driver — if a friend is on a 12.x
driver, switch the package back to `LLamaSharp.Backend.Cuda12.Windows`, change `cuda13` to
`cuda12` in `LlamaRuntime.FindCudaBackend` and the MSBuild target, and fetch the CUDA 12
cuBLAS instead.

## Licences

Parakeet TDT 0.6B v2 is NVIDIA's, under their Community Model License; the sherpa-onnx
export is redistributed under CC-BY-4.0. Qwen3.5 is under its own licence. Neither is
bundled: both are downloaded from Hugging Face on first run.

cuBLAS is under the CUDA Toolkit EULA and was checked against spec §10 step 28 — see
[DECISIONS.md](DECISIONS.md) entry 32 and `THIRD-PARTY-NOTICES.txt`. Short version:
Attachment A lists it as distributable with applications, VoxKey meets the §1.1.2
conditions, and downloading it rather than bundling means VoxKey never redistributes it at
all.
