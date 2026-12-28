# Build the test harness (which builds the engine) and the CLI/GUI, then run the tests.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$art = Join-Path $root 'artifacts\build'
dotnet build (Join-Path $root 'VideoRepair.sln') --artifacts-path $art
if ($LASTEXITCODE) { exit $LASTEXITCODE }
dotnet (Join-Path $art 'bin\VideoRepair.Tests\debug\VideoRepair.Tests.dll') @args
exit $LASTEXITCODE
