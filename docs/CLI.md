# Command line reference

The executable is `VideoRepair.Cli`. Options start with `-`; values follow as the next argument and cannot themselves start with `-`. Integers accept decimal, `0x`, `0o` and `0b`.

Exit code `0` means success, `1` an error or cancellation. Without `-i` the program prints a one-line description and exits `0`.

## Files

| Option | Meaning |
|---|---|
| `-i <file>` | Damaged input |
| `-ref <file>` | Healthy reference from the same camera. Defaults to the input |
| `-o <file>` | Repaired MP4/MOV |
| `-ov <file>` | Raw video (Annex B for H.264/HEVC) |
| `-oa <file>` | Raw audio |

## Stream overrides

| Option | Meaning |
|---|---|
| `-vf <code>` | Video codec: `avc1`, `hvc1`, `apch`, `apcn`, `apcs`, `apco`, `ap4h`, `ap4x`, `MPG2`, `jpeg`, `dvc ` (common aliases are remapped) |
| `-fps <number>` | Frame rate |
| `-fw <n>`, `-fh <n>` | Width, height |
| `-af <code>` | Audio codec: `mp4a`, `sowt`, `twos`, `in24`, `lpcm`, `raw ` |
| `-ac <n>`, `-ar <n>`, `-ab <n>`, `-at <n>` | Channels, sample rate, bits, audio track count |
| `-refprio` | Prefer reference parameters over those read from the input |

## Recovery behaviour

| Option | Meaning |
|---|---|
| `-auto` | Auto-select CRM payload / wrapped / QT reconstruction, REPI and no-`ctts` modes |
| `-noctts` | Write no composition offsets |
| `-canonrepi` | Canon REPI recovery (used when the video codec is HEVC) |
| `-canoncrm` | Canon CRM payload recovery |
| `-canoncrmleading` | Implies `-canoncrm` |
| `-nfd` | Split output into clips when new-clip atoms are detected (`out.mp4`, `out_2.mp4`, ...) |
| `-qtrc` | Reconstruct samples from stray QT atoms (`stsc`, `stco`/`co64`, `stsz`, `ctts`) |
| `-pcm`, `-aac` | Disable the matching gap-audio recovery paths; standalone PCM/AAC scanners are not implemented |

## Scan window and diagnostics

| Option | Meaning |
|---|---|
| `-start <pct>`, `-stop <pct>` | Scan window as percent of file (defaults 0 and 100; `-stop 0` means unlimited) |
| `-startofs <byte>`, `-stopofs <byte>` | Absolute scan window; override the percent options |
| `-verify` | Count recovered sample offsets that match the reference sample tables |
| `-verout` | Re-read the `-o` file and check samples, format and timing |
| `-dump` | Print the box tree of `-i` and exit |
| `-entropy <KB>` | Entropy per block of the given size, scaled 0 to 1 (whole file) |
| `-sim` | Skip scanning and use the reference sample tables |
| `-simcorr <seed>`, `-corrlvl <1-10>` | Deterministic corruption overlay on reads of the input `mdat` payload; input file stays unchanged |
| `-v <n>` | Up to 4 (default) info, 5 to 9 debug, 10 or more trace |
| `-log` | Also write the log to `movdump.txt` in the current directory |

## Accepted but without effect

These are parsed so that existing command lines do not fail.

`-single`, `-strictfnc`, `-pcmcut`, `-canoncrmnotailfade`, `-atomdump`, `-test`, `-check`, `-dump4`, `-dumpqt`.

`-key` and `-save` are accepted and ignored. There is no license, activation or demo logic.

## Examples

```powershell
# Typical repair with verification
VideoRepair.Cli -i broken.mp4 -ref good.mp4 -o fixed.mp4 -auto -verout

# Extract raw streams only
VideoRepair.Cli -i broken.mov -ref good.mov -ov video.264 -oa audio.raw -auto

# Force parameters when the reference is incomplete
VideoRepair.Cli -i broken.mov -ref good.mov -o fixed.mov -vf avc1 -fps 25 -af sowt -ac 2 -ar 48000 -ab 16

# Inspect a file
VideoRepair.Cli -dump -i file.mp4

# Scan only the second half and split output into clips
VideoRepair.Cli -i broken.mp4 -ref good.mp4 -o fixed.mp4 -auto -start 50 -nfd

# Test robustness with deterministic simulated corruption (input file is not modified)
VideoRepair.Cli -i good.mp4 -ref good.mp4 -o corrupted.mp4 -sim -simcorr 1234 -corrlvl 5
```
