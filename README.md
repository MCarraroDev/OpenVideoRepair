# VideoRepair clean-room clone (C# / .NET 10)

C# port of the Python clone in `../clone/`, built from the reverse-engineering notes in `../notes/`.
No code, data or binary of the original software is executed or embedded. There is no licensing, activation or demo limit; `-key` and `-save` are accepted and ignored.

## Architecture

| Project | Role |
|---|---|
| `src/VideoRepair.Engine` | class library; all parsing, scanning and writing. Entry point `RepairEngine.Run(args, onLine, onProgress, cancellationToken)` |
| `src/VideoRepair.Cli` | console front end, movdump-compatible arguments |
| `src/VideoRepair.Gui` | WinForms front end (`net10.0-windows`) |
| `tests/VideoRepair.Tests` | console test harness, no NuGet packages |

## Technical choices (design targets)

| Need | Choice |
|---|---|
| Reading large damaged files | `RandomAccess.Read` at explicit offsets |
| Start-code and marker search | spans and `SearchValues` |
| Allocation-free bitstream/box parsing | `ref struct` readers |
| Output | streaming MP4 writer (`mdat` first, `moov` at the end) |
| Responsive GUI | `Task.Run` + `IProgress<T>` + `CancellationToken` |
| GUI distribution | self-contained single file, win-x64 |
| CLI distribution | Native AOT, win-x64 |

## Build, test, publish

Requires the .NET 10 SDK. Tests need `ffmpeg` and `ffprobe` on PATH. Native AOT publish needs the Visual Studio C++ build tools.

```powershell
.\scripts\build-and-test.ps1        # dotnet build + tests (extra args go to the harness)
.\scripts\publish-gui.ps1           # -> dist\gui
.\scripts\publish-cli-aot.ps1       # -> dist\cli
```

Harness options:

- `--cli <exe>`: test a movdump executable (for example the AOT build) as a subprocess instead of the in-process engine.
- `--gui <exe>`: add a GUI smoke test (the process must still be alive after 3 s).

Fixtures are generated into `tests/fixtures` when missing. If ffmpeg cannot generate one, it is copied from `../clone/tests/fixtures`.

## Features (parity target with the Python clone)

| Area | Behaviour |
|---|---|
| MP4/QuickTime parser and writer | sample tables, `avcC/hvcC/colr/esds/lpcm`, 64-bit `mdat`, `elst`, multiple tracks |
| Video recovery | H.264, HEVC, ProRes, MPEG-2/XDCAM; basic JPEG and DV scanners |
| Audio recovery | PCM in the gaps between video frames; AAC ADTS |
| Canon | REPI records; CRM payload recovery |
| Raw output | `-ov` (Annex B for AVC/HEVC), `-oa` |
| Diagnostics | `-verify`, `-verout`, `-dump`, `-entropy`, `-sim` |

## Known limits (inherited from the Python clone)

- Raw AAC without ADTS headers is not split into frames, so audio may be lost.
- Canon CRM: payload scan only; no full `ftyp/moov/free/mdat` container reconstruction or 24-bit audio repair.
- `-qtrc` and `-simcorr` are not implemented; `-start/-stop` do not restrict the scanner; `-nfd` does not split clips.
- Standalone `-pcm`/`-aac` scan filters and ICOD/AIC, MP4V scanners are not implemented.
- AVC: only `pps_id == 0` slices; partial coverage of POC type 1. HEVC: no POC/open-GOP computation.
- Never compared against output of the original binary, nor tested on real camera files.

## Porting status (2026-12-28)

- **Engine, CLI, GUI: portati e verificati.** `dotnet build VideoRepair.sln` -> 0 warning, 0 error.
- Test in-process: 10/10 gruppi (stessi fixture ffmpeg; output byte-identico al clone Python sui fixture, salvo encoding di `©` in `-dump`).
- Test con CLI **Native AOT** (`dist\cli\VideoRepair.Cli.exe`, ~1,5 MB) e GUI **self-contained single-file** (`dist\gui\VideoRepair.Gui.exe`, ~116 MB): **11/11**, incluso `gui smoke`.
- `SearchValues<byte>`: usato in `Scanners.cs` (`ZeroByteSearch`) per la scansione dei prefissi di lunghezza NAL; `Span<byte>.IndexOf` per le altre firme.
- Test aggiuntivi dell'agente engine (non presenti nell'harness): file 78–309 MB su 5 codec (0,1–0,35 s in debug, decodifica identica), cancellazione durante scan/scrittura, 4000 input corrotti senza eccezioni.
- Publish: `scripts\publish-cli-aot.ps1` -> `dist\cli`; `scripts\publish-gui.ps1` -> `dist\gui`; GUI self-contained single-file.
- Non provato: scansione reale pilotata dalla UI WinForms, file di camera reali, audio LPCM REPI, CRM multi-traccia.
- Il parser `parser_helpers` interno del test Python è sostituito da un self-check del reader MP4 del test C#.
