<#
.SYNOPSIS
    Builds the project and launches the game, a server, the Godot editor, or the tests.

.EXAMPLE
    .\run                          # single-player
    .\run -Host                    # play and let others join (port 24680)
    .\run -Join 192.168.1.20       # join someone (address defaults to this PC)
    .\run -Server                  # dedicated server in this terminal (Ctrl+C to stop)
    .\run -Join -Name Alex         # set your player name
    .\run -Seed 12345              # world seed (single-player, host, server)
    .\run -Editor                  # open the Godot editor
    .\run -Test                    # run the unit tests

.NOTES
    Finds Godot from the GODOT environment variable, or else the newest
    Godot_*_mono_win64 folder on your Desktop.
#>
param(
    [switch]$Editor,
    [switch]$Test,
    [switch]$Server,
    [Alias('Host')][switch]$HostGame,
    [string]$Join,
    [string]$Name,
    [string]$Seed,
    [string]$World,
    [int]$Port
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot

if ($Test) {
    dotnet test (Join-Path $root 'tests/Core.Tests')
    exit $LASTEXITCODE
}

function Find-Godot([switch]$Console) {
    $suffix = if ($Console) { '_console.exe' } else { '.exe' }
    if ($env:GODOT -and (Test-Path $env:GODOT)) {
        $candidate = $env:GODOT -replace '(_console)?\.exe$', $suffix
        if (Test-Path $candidate) { return $candidate }
        return $env:GODOT
    }
    $desktop = [Environment]::GetFolderPath('Desktop')
    $exe = Get-ChildItem $desktop -Directory -Filter 'Godot_*_mono_win64' -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending |
        ForEach-Object { Get-ChildItem $_.FullName -Filter 'Godot_*_mono_win64*.exe' } |
        Where-Object { ($_.Name -like '*_console.exe') -eq [bool]$Console } |
        Select-Object -First 1
    if (-not $exe) {
        throw "Godot (.NET) not found. Put it on your Desktop or set the GODOT environment variable to its .exe."
    }
    return $exe.FullName
}

# Compile methods with loops optimized on first use, never swapped for a faster version in
# the middle of a loop (that stalled the game for up to 20 ms at a time). The project sets this
# too, but Godot only reads it from the environment when run from the editor's tools.
$env:DOTNET_TC_QuickJitForLoops = '0'

Write-Host 'Building...' -ForegroundColor Cyan
dotnet build (Join-Path $root 'AutomsSurvival.csproj') --nologo -v quiet
if ($LASTEXITCODE -ne 0) { Write-Host 'Build failed.' -ForegroundColor Red; exit $LASTEXITCODE }

# New or changed assets (sounds, textures) must go through Godot's importer before the game can load them.
$stamp = Join-Path $root '.godot\assets.stamp'
$assets = Join-Path $root 'assets'
if (Test-Path $assets) {
    $newest = Get-ChildItem $assets -Recurse -File | Where-Object { $_.Extension -ne '.import' } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($newest -and (-not (Test-Path $stamp) -or $newest.LastWriteTime -gt (Get-Item $stamp).LastWriteTime)) {
        Write-Host 'Importing assets...' -ForegroundColor Cyan
        & (Find-Godot -Console) --headless --path $root --import *> $null
        New-Item -ItemType File -Force $stamp | Out-Null
    }
}

if ($Editor) {
    Write-Host 'Opening editor...' -ForegroundColor Cyan
    Start-Process (Find-Godot) -ArgumentList '--path', "`"$root`"", '--editor'
    exit 0
}

# Game options go after "++" so Godot passes them to the game.
$gameArgs = @()
if ($Server) { $gameArgs += '--server' }
elseif ($HostGame) { $gameArgs += '--host' }
elseif ($Join) { $gameArgs += "--join=$Join" }
if ($Name) { $gameArgs += "--name=$Name" }
if ($Seed) { $gameArgs += "--seed=$Seed" }
if ($World) { $gameArgs += "--world=$World" }
if ($Port) { $gameArgs += "--port=$Port" }

if ($Server) {
    Write-Host 'Starting dedicated server (Ctrl+C to stop)...' -ForegroundColor Cyan
    & (Find-Godot -Console) --headless --path $root '++' @gameArgs
    exit $LASTEXITCODE
}

$launchArgs = @('--path', "`"$root`"")
if ($gameArgs.Count -gt 0) { $launchArgs += '++'; $launchArgs += $gameArgs }
Write-Host 'Launching game...' -ForegroundColor Cyan
Start-Process (Find-Godot) -ArgumentList $launchArgs
