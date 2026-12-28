# GUI end-to-end check on generated ffmpeg fixtures. -Exe tests an existing (published) GUI executable.
param([string]$Exe, [string]$WorkDir = (Join-Path ([IO.Path]::GetTempPath()) "ovr-gui-e2e"), [int]$Loops = 7)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
if (-not $Exe) {
    dotnet build (Join-Path $root 'src\VideoRepair.Gui\VideoRepair.Gui.csproj') -c Release -o (Join-Path $WorkDir 'bin')
    if ($LASTEXITCODE) { exit $LASTEXITCODE }
    $Exe = Join-Path $WorkDir 'bin\VideoRepair.Gui.exe'
}
New-Item -ItemType Directory -Force $WorkDir | Out-Null
$ref = Join-Path $WorkDir 'ref.mp4'
$long = Join-Path $WorkDir 'long.mp4'

# An explicit array: splatting $args would split "-c:v" into two arguments.
function Invoke-Ffmpeg([string[]]$a) { ffmpeg -hide_banner -loglevel error -y $a; if ($LASTEXITCODE) { throw "ffmpeg failed: $a" } }
# moov sits at the end of a plain mp4, so keeping the first 90% gives a damaged recording.
function New-Damaged($source, $target) {
    $in = [IO.File]::OpenRead($source); $out = [IO.File]::Create($target)
    try {
        $left = [long]($in.Length * 0.9); $buffer = [byte[]]::new(1MB)
        while ($left -gt 0 -and ($n = $in.Read($buffer, 0, [Math]::Min($left, $buffer.Length)))) { $out.Write($buffer, 0, $n); $left -= $n }
    } finally { $in.Dispose(); $out.Dispose() }
}

Invoke-Ffmpeg ('-f', 'lavfi', '-i', 'testsrc2=size=1920x1080:rate=30,noise=alls=40:allf=t', '-f', 'lavfi', '-i', 'sine=frequency=440', '-t', '5',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-b:v', '80M', '-g', '30', '-pix_fmt', 'yuv420p', '-c:a', 'aac', $ref)
Invoke-Ffmpeg ('-stream_loop', "$Loops", '-i', $ref, '-c', 'copy', $long)
New-Damaged $ref (Join-Path $WorkDir 'damaged.mp4')
New-Damaged $long (Join-Path $WorkDir 'damaged-long.mp4')
Remove-Item $long

$failed = 0
foreach ($case in @(@('--e2e', 'damaged.mp4', 'out'), @('--e2e-stop', 'damaged-long.mp4', 'out-stop'))) {
    $out = Join-Path $WorkDir $case[2]
    # Piping makes PowerShell wait for a GUI-subsystem exe and set $LASTEXITCODE.
    & $Exe $case[0] (Join-Path $WorkDir $case[1]) $ref $out | Out-Null
    $code = $LASTEXITCODE
    Write-Host "$($case[0]) exit $code"
    Get-Content (Join-Path $out 'e2e-result.json')
    if ($code) { $failed = 1 }
}
exit $failed
