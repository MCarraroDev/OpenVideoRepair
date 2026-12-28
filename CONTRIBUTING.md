# Contributing

## Independent implementation rules

- Do not paste decompiled or disassembled code, proprietary binaries, resources, keys or license data.
- Do not add license-bypass or activation-related features.
- Describe formats from public specifications or from your own observation of files you have the right to use.
- Do not attach private or copyrighted footage. Prefer `ffmpeg`-generated samples.

## Before opening a pull request

```powershell
.\scripts\build-and-test.ps1
```

- Requires the .NET 10 SDK, plus `ffmpeg` and `ffprobe` on `PATH`.
- Keep the build free of warnings.
- Add or extend a test group in `tests/VideoRepair.Tests` for new recovery behaviour.
- Keep `RepairEngine.Run` stable: the CLI, GUI and tests use it.
- Update [docs/CLI.md](docs/CLI.md) and [docs/LIMITATIONS.md](docs/LIMITATIONS.md) when behaviour changes.

## Scope

Recovery of damaged movie files: parsers, scanners, the MP4 writer, the CLI and the GUI. No NuGet dependencies without a clear reason, and no bundled third-party tools.
