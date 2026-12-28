# Self-contained single-file WinForms GUI -> dist\gui
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
dotnet publish (Join-Path $root 'src\VideoRepair.Gui\VideoRepair.Gui.csproj') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    --artifacts-path (Join-Path $root 'artifacts\publish-gui') -o (Join-Path $root 'dist\gui')
exit $LASTEXITCODE
