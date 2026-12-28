# Provenance and methodology

OpenVideoRepair reimplements the behaviour of a movie repair workflow for interoperability and data recovery.

## Method

1. The behaviour of an existing repair tool was studied by reverse engineering, and written up as notes on formats, heuristics and command line behaviour.
2. A prototype was written from those notes.
3. The C# code in this repository is a port of that prototype.

This is an independent implementation, not a formally audited two-team clean-room process. The repository contains no code, data or binary from the original software, and nothing from it is executed. Licensing and activation were out of scope: they are neither implemented nor circumvented.

Outputs have never been compared against the original software.

## Formats implemented

- ISO BMFF / QuickTime boxes and sample tables, including `avcC`, `hvcC`, `colr`, `esds`, `lpcm`, `elst`, 64-bit `mdat`
- H.264 and HEVC length-prefixed NAL units
- ProRes, MPEG-2 video, JPEG and DV frame markers
- PCM gap audio (multi-chunk/multi-track) and AAC: ADTS headers, plus raw AAC frames matched against the reference audio track
- Canon REPI records (`vide`, `lpcm`, `tmcd`) and CRM payload records
- Stray QuickTime sample-table atoms for `-qtrc`; deterministic read-overlay corruption simulation (`-simcorr`)

No proprietary internals, decompiled listings or dumps are published here.
