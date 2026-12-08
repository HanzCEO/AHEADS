#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$GameDir = $env:RAVENFIELD_DIR,
    [ValidatePattern('^(cpu|cuda:[0-9]+)$')][string]$Device = 'cuda:0'
)

$ErrorActionPreference = 'Stop'
if (-not $GameDir) {
    $GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Ravenfield'
}

$Pocket = Join-Path $GameDir 'BepInEx\plugins\MissionGunner\voice\pocket'
$Python = Join-Path $Pocket 'runtime\Scripts\python.exe'
$Server = Join-Path $Pocket 'server.py'
foreach ($Required in @($Python, $Server, (Join-Path $Pocket 'ready'))) {
    if (-not (Test-Path -LiteralPath $Required -PathType Leaf)) {
        throw "Pocket TTS is missing $Required. Install it with build.ps1 -PocketModelRepo first."
    }
}

& $Python -u $Server --prewarm --device $Device
if ($LASTEXITCODE -ne 0) {
    throw "Pocket TTS prewarm exited with code $LASTEXITCODE."
}
