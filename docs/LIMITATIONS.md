# Limitations and roadmap

OpenVideoRepair is beta software. Its tests use `ffmpeg`-generated fixtures; it has not been validated on real camera files.

## Recovery

- **Raw AAC:** frames without ADTS headers are recovered by matching exact frames against the reference audio track (hash/size dictionary). Audio whose bytes differ from the reference is not split, because there is no standalone AAC syntax decoder. ADTS streams are parsed directly.
- **Canon CRM:** payload scan and generic re-mux only. No full `ftyp/moov/free/mdat` container reconstruction and no 24-bit audio repair. Multi-track CRM is untested.
- **Canon REPI:** video and LPCM records are implemented (LPCM sizes accept big- and little-endian); real camera REPI files are untested.
- **H.264:** only slices with `pps_id == 0`; partial coverage of picture order count type 1.
- **HEVC:** `hvc1` and `hev1` accepted; `ctts` beyond the reference and open-GOP/CRA ordering (including a lost frame and a scan starting at a CRA) are computed from POC and covered by synthetic tests. Real camera streams remain untested.
- **PCM gaps:** multi-chunk, truncated, multi-track, mono/stereo, 44.1/48 kHz, 16/24/32-bit and float (`fl32`; `fl64` untested) layouts are supported when they follow the reference layout. Known edge cases:
  - With two audio tracks, a final odd-length chunk (about 40 ms) can be lost.
  - Audio chunks padded to 512 bytes with varying padding can be incomplete or misaligned.
  - Zero-filled video can be taken as silent audio; heavily damaged/noisy PCM can be dropped.
  - A picture truncated at end of file is kept and may give decode errors.
- **MPEG-2:** inputs longer than the reference (2× tested) produce exact picture boundaries with no stray audio; slice macroblocks are parsed. Field-picture pairs are still separate samples (untested); streams taller than 2800 lines use the old heuristic.
- **MJPEG, ProRes, DV with PCM:** synthetic fixtures pass byte-exact, including `dvcp` PAL and MJPEG segment boundaries. DV without a reference needs explicit audio parameters (`-af`). Real files untested.
- **JPEG and DV scanners** are basic. ICOD/AIC and MP4V scanners are not implemented.

## Options

- `-start`, `-stop`, `-startofs`, `-stopofs` restrict scanning (samples must start inside the window; a sample started before stop is not cut). `-stop 0` means unlimited. `-entropy` still reads the whole file; `-sim` ignores the window.
- `-simcorr <seed>` / `-corrlvl` overlay deterministic corruption on reads of the input `mdat` payload (also when writing output); the input file is unchanged.
- `-qtrc` reconstructs samples from stray `stsc`/`stco`/`co64`/`stsz`/`ctts` atoms. Without tables it logs an error and recovers nothing. Covered by synthetic tests with `stco`, `co64`, shifted files, H.264 + PCM, missing/partial tables.
- `-nfd` writes clips (`out.mp4`, `out_2.mp4`, ...) when new-clip atoms are detected. Needs at least 30 samples per clip; no effect with `-canoncrm` or `-qtrc`; existing `_2`/`_3` files are overwritten. Covered by synthetic tests.
- `-single`, `-strictfnc`, `-pcmcut` have no effect; `-pcm` / `-aac` only disable the corresponding gap-audio paths; standalone PCM/AAC scanners are not implemented. See [CLI.md](CLI.md#accepted-but-without-effect).

## GUI

- Scan start/stop percentages reach the engine.
- The `h264_*` / `h265_*` quality profiles only add `-strictfnc`, which is currently accepted without effect, so best/low profiles behave alike.
- Hidden automation modes (`--e2e`, `--e2e-stop`) drive the real WinForms controls: Scan, progress, clip list, `report.html`, `logfile.html` and Stop cancellation. `scripts\gui-e2e.ps1` and the test harness (`--gui <exe>`) exercise them on generated fixtures.
- Stop automation uses a large (~400 MB) temporary fixture so a scan is still running; smaller files finish before Stop and intentionally fail that check. Stopping during the write phase, file dialogs, window-close-during-scan, batch, preview and re-encode are not automated.

## Performance

- A 300 MB file with a non-matching AAC reference takes roughly 10 s in a Debug build (about 1–2 s otherwise): the reference-frame dictionary cannot match and the scanner falls back to ADTS search. Release/AOT builds are faster.

## Third-party tools

None are bundled. `ffmpeg`, `mencoder` and `mplayer` are optional and must be on `PATH` for tests, re-encode and preview. GUI automation tests use `ffmpeg` to build fixtures and need no browser/UI automation packages.

## Roadmap

- Validate against real, legally shareable camera samples (H.264, HEVC, ProRes, XDCAM, Canon CRM/REPI).
- Standalone AAC decoding for raw AAC that does not match the reference.
- Complete Canon CRM container reconstruction and 24-bit audio repair.
- Broader H.264 parameter-set/reference-B support; remaining PCM padding/track edge cases.
- Implement `-single`, `-strictfnc`, `-pcm`/`-aac` filters and ICOD/AIC, MP4V scanners.
- GUI automation coverage for batch, preview, re-encode and window-close paths.