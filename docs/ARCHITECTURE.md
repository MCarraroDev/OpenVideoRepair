# Architecture

```mermaid
flowchart TD
    A[Arguments] --> B[Options parser]
    B --> C[Load input and reference boxes]
    C --> D[Merge stream parameters]
    D --> E[Auto-select]
    E --> F[Codec scanner]
    F --> G[Sample list: offset, size, ctts, track]
    G --> H[MP4 writer / raw writers]
    H --> I[Optional output verification]
```

## Modules

| File (in `src/VideoRepair.Engine`) | Responsibility |
|---|---|
| `EngineApi.cs` | Public entry point `RepairEngine.Run(args, onLine, onProgress, cancellationToken)` |
| `Options.cs` | Command line and logger |
| `Engine.cs` | Orchestration, parameter merging, auto-select, scan window, clip splitting, entropy |
| `Scanners.cs` | H.264, HEVC, ProRes, MPEG-2, JPEG/MJPEG, DV, Canon REPI and CRM scanners; signature search with `SearchValues<byte>` |
| `H264.cs` | SPS and slice header parsing (`ref struct` bit reader) |
| `Hevc.cs` / `HevcOrder.cs` | HEVC slice header helpers; POC/composition ordering for closed and open GOP (IDR/BLA/CRA, lost frames) |
| `Mpeg2.cs` | MPEG-2 picture/slice boundary parsing (exact picture end, GOP/B-frames) |
| `FrameDictionary.cs` | Reference audio frame hash dictionary for raw AAC gap recovery |
| `GapAudio.cs` | PCM/AAC audio recovery between video samples, multi-chunk and multi-track |
| `Atoms.cs` | Stray atom collection for `-qtrc` reconstruction and `-nfd` clip detection |
| `SimCorruption.cs` | Deterministic `-simcorr` read overlay (splitmix64 blocks) |
| `FileWindow.cs` | Sliding window over the file (`RandomAccess.Read`, pooled buffers, reusable) |
| `Mp4Reader.cs` / `Mp4Writer.cs` | Box parsing and streaming muxing |
| `Output.cs` | Writing, raw outputs and verification |

The front ends only pass arguments in and read log lines and progress out. The GUI (`RepairJob.cs`) builds an argument list, runs the engine in-process on a worker thread and parses its log lines for the report. Hidden GUI switches `--e2e` and `--e2e-stop` drive the real form controls for WinForms end-to-end automation; `--smoke` only opens and closes the window.

## Data flow

1. **Parameters.** Command line values win. Missing ones come from the input, then the reference (`-refprio` swaps the two), then defaults (29.97 fps, AAC, 2 channels, 48 kHz, 16 bit). The video scanner defaults to H.264.
2. **Regions.** If top-level boxes are intact, only `mdat` payloads are scanned; otherwise the whole file.
3. **Scanning** produces sample records that point into the input. Payloads are not held in memory.
4. **Writing** copies those ranges into a new file: `ftyp`, `mdat`, then `moov`.

Progress is 0-50% for scanning and 50-100% for writing.

## Decisions and constraints

- **`RandomAccess` with pooled windows**, so large files are read in blocks and are not memory-mapped or loaded whole.
- **Spans, `SearchValues`, `ref struct`** keep the scan loops free of allocations.
- **`moov` last** allows a single streaming pass. An incomplete `-o` file is deleted on failure or cancel.
- **Inputs are protected**: an output path equal to the input or reference is rejected.
- **Invariant culture** during a run, because the GUI parses log numbers.
- **Cancellation** is checked before block reads; the CLI maps Ctrl+C to it.
- **AOT compatible**: the engine sets `IsAotCompatible` and has no package dependencies.
