# Native AOT CLI -> dist\cli. Needs the Visual Studio "Desktop development with C++" tools.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
# The AOT linker lookup calls vswhere.exe by name; the VS installer folder is not on PATH by default.
$env:PATH += ";${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer"
dotnet publish (Join-Path $root 'src\VideoRepair.Cli\VideoRepair.Cli.csproj') -c Release -r win-x64 `
    -p:PublishAot=true -p:StripSymbols=true `
    --artifacts-path (Join-Path $root 'artifacts\publish-cli') -o (Join-Path $root 'dist\cli')
exit $LASTEXITCODE
