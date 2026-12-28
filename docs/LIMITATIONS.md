# Limitations and roadmap

OpenVideoRepair is beta software. Its tests use `ffmpeg`-generated fixtures; it has not been validated on real camera files.

## Recovery

- **Raw AAC:** frames without ADTS headers are recovered by matching exact frames against the reference audio track (hash/size dictionary). Audio whose bytes differ from the reference is not split, because there is no standalone AAC syntax decoder. ADTS streams are parsed directly.
- **Canon CRM:** payload scan and generic re-mux only. No full `ftyp/moov/free/mdat` container reconstruction and no 24-bit audio repair. Multi-track CRM is untested.
- **Canon REPI:** video and LPCM records are implemented (LPCM sizes accept big- and little-endian); real camera REPI files are untested.
- **H.264:** only slices with `pps_id == 0`; partial coverage of picture order count type 1.
- **HEVC:** `hvc1` and `hev1` accepted; `ctts` beyond the reference is computed from POC. Open-GOP timestamps after lost frames keep an offset until the next IDR.
- **PCM gaps:** multi-chunk, truncated and multi-track gaps are recovered from the reference chunk layout. Heavily damaged or loud-noise PCM gaps may be dropped; zero-filled damage may become silence; 8-bit audio is not checked.
- **MPEG-2:** if the input is longer than the reference, the last picture can keep some stray audio; a window opening mid-GOP starts at the next sequence header; replacing a frame with garbage can lose one audio chunk.
- **ProRes, DV, MJPEG with PCM:** pass synthetic fixtures; real files untested.
- **JPEG and DV scanners** are basic. ICOD/AIC and MP4V scanners are not implemented.

## Options

- `-start`, `-stop`, `-startofs`, `-stopofs` restrict scanning (samples must start inside the window; a sample started before stop is not cut). `-stop 0` means unlimited. `-entropy` still reads the whole file; `-sim` ignores the window.
- `-simcorr <seed>` / `-corrlvl` overlay deterministic corruption on reads of the input `mdat` payload (also when writing output); the input file is unchanged.
- `-qtrc` reconstructs samples from stray `stsc`/`stco`/`co64`/`stsz`/`ctts` atoms. Without tables it logs an error and recovers nothing; it has no dedicated regression assertion yet.
- `-nfd` writes clips (`out.mp4`, `out_2.mp4`, ...) when new-clip atoms are detected. Needs at least 30 samples per clip; no effect with `-canoncrm` or `-qtrc`; existing `_2`/`_3` files are overwritten.
- `-single`, `-strictfnc`, `-pcmcut` have no effect; `-pcm` / `-aac` only disable the corresponding gap-audio paths; standalone PCM/AAC scanners are not implemented. See [CLI.md](CLI.md#accepted-but-without-effect).

## GUI

- Scan start/stop percentages now reach the engine.
- The `h264_*` / `h265_*` quality profiles only add `-strictfnc`, which is currently accepted without effect, so best/low profiles behave alike.
- The GUI scan path is covered by smoke/self-check tests, not by a full UI automation run.

## Performance

- A 300 MB file with a non-matching AAC reference takes roughly 10 s in a Debug build (about 1–2 s otherwise): the reference-frame dictionary cannot match and the scanner falls back to ADTS search. Release/AOT builds are faster.

## Third-party tools

None are bundled. `ffmpeg`, `mencoder` and `mplayer` are optional and must be on `PATH` for tests, re-encode and preview.

## Roadmap

- Validate against real, legally shareable camera samples (H.264, HEVC, ProRes, XDCAM, Canon CRM/REPI).
- Standalone AAC decoding for raw AAC that does not match the reference.
- Complete Canon CRM container reconstruction and 24-bit audio repair.
- Broader H.264 parameter-set/reference-B support; HEVC open-GOP handling.
- Implement `-single`, `-strictfnc`, `-pcm`/`-aac` filters and ICOD/AIC, MP4V scanners.
- GUI automation tests and real end-to-end scan through the WinForms front end.