<#
.SYNOPSIS
    Builds the project and launches the game (or the Godot editor, or the tests).

.EXAMPLE
    .\run            # build and play
    .\run -Editor    # build and open the Godot editor
    .\run -Test      # run the unit tests

.NOTES
    Finds Godot from the GODOT environment variable, or else the newest
    Godot_*_mono_win64 folder on your Desktop.
#>
param(
    [switch]$Editor,
    [switch]$Test
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if ($Test) {
    dotnet test (Join-Path $root 'tests/Core.Tests')
    exit $LASTEXITCODE
}

function Find-Godot {
    if ($env:GODOT -and (Test-Path $env:GODOT)) { return $env:GODOT }
    $desktop = [Environment]::GetFolderPath('Desktop')
    $exe = Get-ChildItem $desktop -Directory -Filter 'Godot_*_mono_win64' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending |
        ForEach-Object { Get-ChildItem $_.FullName -Filter 'Godot_*_mono_win64.exe' } |
        Where-Object { $_.Name -notlike '*_console.exe' } |
        Select-Object -First 1
    if (-not $exe) {
        throw "Godot (.NET) not found. Put it on your Desktop or set the GODOT environment variable to its .exe."
    }
    return $exe.FullName
}

$godot = Find-Godot

Write-Host 'Building...' -ForegroundColor Cyan
dotnet build (Join-Path $root 'AutomsSurvival.csproj') --nologo -v quiet
if ($LASTEXITCODE -ne 0) { Write-Host 'Build failed.' -ForegroundColor Red; exit $LASTEXITCODE }

if ($Editor) {
    Write-Host 'Opening editor...' -ForegroundColor Cyan
    Start-Process $godot -ArgumentList '--path', "`"$root`"", '--editor'
} else {
    Write-Host 'Launching game...' -ForegroundColor Cyan
    Start-Process $godot -ArgumentList '--path', "`"$root`""
}
