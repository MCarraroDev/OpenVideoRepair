# OpenVideoRepair

**Recover broken `.mp4` / `.mov` recordings, using a healthy file from the same camera as a reference.**

[![CI](https://github.com/MCarraroDev/OpenVideoRepair/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/MCarraroDev/OpenVideoRepair/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-green)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![C#](https://img.shields.io/badge/language-C%23-239120)](src)
[![Windows x64](https://img.shields.io/badge/platform-Windows%20x64-0078D4)](#quick-start)
[![WinForms GUI](https://img.shields.io/badge/GUI-WinForms-5C2D91)](#gui)
[![Native AOT CLI](https://img.shields.io/badge/CLI-Native%20AOT-0A7BBB)](#quick-start)
[![Status: beta](https://img.shields.io/badge/status-beta-orange)](docs/LIMITATIONS.md)

## What it does

A recording cut off by a power loss, a full card or a camera crash often keeps its media data but loses the index (`moov`). OpenVideoRepair scans the raw bytes for video and audio samples, borrows stream parameters from a reference movie, and writes a new playable file. The damaged input is never modified.

> [!IMPORTANT]
> OpenVideoRepair is an independent implementation. It is **not affiliated with or endorsed by the vendor of any commercial repair product**. It contains no license bypass or activation logic, bundles no third-party binaries, and works only on files you supply. See [how it was built](docs/REVERSE_ENGINEERING.md).
>
> It is **beta** software, tested on generated fixtures and not yet on real camera files. Keep a copy of your originals.

## Features

| Area | Support |
|---|---|
| Video recovery | H.264, HEVC (closed/open GOP, CRA/BLA POC), ProRes, MPEG-2 / XDCAM, MJPEG |
| Basic scanners | JPEG and DV (including `dvcp` PAL) |
| Audio recovery | PCM in gaps (multi-chunk, multi-track, 16/24/32-bit and float), AAC with ADTS headers or raw AAC frames matching the reference audio track |
| Canon | REPI records (HEVC, video + LPCM); CRM payload fallback |
| Containers | MP4/QuickTime reading and writing, 64-bit `mdat`, multiple tracks |
| Raw output | `-ov` (Annex B for H.264/HEVC), `-oa` |
| Scanning controls | `-start` / `-stop` / `-startofs` / `-stopofs` window; `-nfd` clip splitting |
| Diagnostics | `-verify`, `-verout`, `-dump`, `-entropy`, `-sim`, `-simcorr` deterministic corruption |
| QT fallback | `-qtrc` rebuilds samples from stray `stsc`/`stco`/`stsz`/`ctts`/`co64` atoms |
| GUI | Repair profiles, batch mode, HTML report and log, optional re-encode and preview |

## Architecture

```mermaid
flowchart LR
    CLI["VideoRepair.Cli<br/>Native AOT"] --> ENG["VideoRepair.Engine<br/>class library"]
    GUI["VideoRepair.Gui<br/>WinForms, single file"] --> ENG
    TST["VideoRepair.Tests<br/>console harness"] --> ENG
    ENG --> IN[("damaged + reference files")]
    ENG --> OUT[("repaired MP4/MOV, raw streams")]
```

| Project | Role |
|---|---|
| [`src/VideoRepair.Engine`](src/VideoRepair.Engine) | All parsing, scanning and writing |
| [`src/VideoRepair.Cli`](src/VideoRepair.Cli) | Console front end |
| [`src/VideoRepair.Gui`](src/VideoRepair.Gui) | Desktop front end |
| [`tests/VideoRepair.Tests`](tests/VideoRepair.Tests) | Test harness without NuGet packages |
| [`scripts`](scripts) | Build, test and publish scripts |

More in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Tech choices

| Need | Choice |
|---|---|
| Reading large damaged files | `RandomAccess.Read` through a `FileWindow` with pooled buffers (8 MB scan, 4 MB side reader) |
| Marker search | `Span<byte>` and `SearchValues<byte>` |
| Bitstream and box parsing | `ref struct` readers, `BinaryPrimitives` |
| Output | Streaming `FileStream`: `mdat` first, `moov` at the end |
| Responsive GUI | `Task.Run`, `IProgress<T>`, `CancellationToken` |
| Distribution | Native AOT CLI; self-contained single-file GUI |

## Quick start

Requirements: Windows x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```powershell
git clone https://github.com/MCarraroDev/OpenVideoRepair.git
cd OpenVideoRepair
dotnet build VideoRepair.sln -c Release

# Repair with the CLI
dotnet run --project src/VideoRepair.Cli -c Release -- -i broken.mp4 -ref good.mp4 -o repaired.mp4 -auto -verout

# Start the GUI
dotnet run --project src/VideoRepair.Gui -c Release
```

The reference must be an intact file from the same camera with the same recording settings.

## CLI reference

Key options. The full table is in [docs/CLI.md](docs/CLI.md).

| Option | Meaning |
|---|---|
| `-i <file>` / `-ref <file>` | Damaged input / healthy reference |
| `-o <file>` | Repaired movie |
| `-ov <file>` / `-oa <file>` | Raw video / raw audio |
| `-auto` | Auto-select Canon and no-`ctts` modes |
| `-noctts` | No composition offsets |
| `-vf`, `-fps` | Force video codec, frame rate |
| `-af`, `-ac`, `-ar`, `-ab`, `-at` | Force audio codec, channels, sample rate, bits, track count |
| `-canonrepi`, `-canoncrm` | Canon recovery modes |
| `-verify`, `-verout` | Compare with reference offsets / check the written file |
| `-dump`, `-entropy <KB>`, `-sim` | Box tree, entropy map, simulated scan |
| `-start`, `-stop`, `-startofs`, `-stopofs` | Scan window (percent or absolute offsets; `-stop 0` = unlimited) |
| `-simcorr <seed>`, `-corrlvl <1-10>` | Deterministic read-only corruption overlay for testing |
| `-nfd`, `-qtrc` | Split output into clips; rebuild samples from QT atoms |
| `-v <n>` | Verbosity |
| `-single`, `-strictfnc`, `-pcmcut` | Accepted, **no effect in this release** |
| `-key`, `-save` | Accepted and ignored; there is no license logic |

## GUI

- **Repair**: pick the damaged movie, the reference and an output folder, then **Scan**. Output keeps the input file name.
- **Batch repair**: several files share one reference and output folder.
- **Options**: FPS, repair profile, custom engine parameters, logging, re-encode preset, preview app, delete empty outputs.
- Each run writes `report.html`; with logging on it also appends to `logfile.html`.
- Re-encoding and `mplayer` preview are optional and need `ffmpeg`, `mencoder` or `mplayer` on `PATH`. None is bundled.
- Scan start/stop percentages are passed to the engine. The `h264_*` / `h265_*` quality profiles only add `-strictfnc`, which is currently accepted without effect.

## Build, test, publish

```powershell
.\scripts\build-and-test.ps1        # build + test harness (needs ffmpeg and ffprobe on PATH)
.\scripts\publish-gui.ps1           # self-contained single-file GUI -> dist\gui
.\scripts\publish-cli-aot.ps1       # Native AOT CLI -> dist\cli
```

Native AOT publishing also needs the Visual Studio "Desktop development with C++" tools. The harness accepts `--cli <exe>` to test a published CLI and `--gui <exe>` to add GUI smoke tests and real WinForms end-to-end automation (`--e2e` and `--e2e-stop`, using hidden switches of the GUI executable).

Verified in local validation: **26/26 test groups pass, 0 skipped** with the published Native AOT CLI and the self-contained single-file GUI, including `-qtrc`, `-nfd`, HEVC open-GOP, 2× longer MPEG-2, MJPEG/PCM layouts and real GUI Scan/Stop automation. The GUI stop test generates a large (~400 MB) temporary fixture so the scan is still running when Stop is clicked. `scripts\gui-e2e.ps1` runs the same GUI checks standalone. The CI badge above reports the current state of the workflow.

## Compatibility and limitations

- Tested with `ffmpeg`-generated fixtures only, not real camera files.
- Raw AAC is recovered when frames can be matched against the reference audio track; AAC without ADTS whose bytes differ from the reference is not split, so audio may be lost.
- Canon CRM: payload scan and generic re-mux only; no full `ftyp/moov/free/mdat` container reconstruction or 24-bit audio repair.
- MPEG-2, ProRes, DV and MJPEG with PCM pass synthetic fixtures including 2× reference length, mono/stereo, 44.1/48 kHz and multi-chunk gaps. Remaining edge cases: two-track final odd chunk, variable 512-byte audio padding, zero-filled video taken as silence, truncated last picture, MPEG-2 field-picture pairs.
- HEVC open-GOP/CRA ordering and PTS after a lost frame are covered by synthetic tests; real camera streams are untested.
- `-nfd` needs at least 30 samples per clip and does not combine with `-canoncrm` / `-qtrc`; `-qtrc` handles stray `stsc`/`stco`/`co64`/`stsz`/`ctts` atoms without crashing when tables are missing.
- ICOD/AIC and MP4V scanners are not implemented; DV without a reference needs explicit audio parameters (`-af`).

Details: [docs/LIMITATIONS.md](docs/LIMITATIONS.md).

## Roadmap

See the [roadmap](docs/LIMITATIONS.md#roadmap).

## Contributing

Issues and pull requests are welcome. Read [CONTRIBUTING.md](CONTRIBUTING.md) first: never submit proprietary code, binaries or keys.

## Security and privacy

No telemetry and no network calls. Reports and logs contain local file paths, so check them before sharing. See [SECURITY.md](SECURITY.md).

## License

[MIT](LICENSE)
