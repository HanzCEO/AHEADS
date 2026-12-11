#Requires -Version 5.1
# Runs the voice server tests against the Pocket TTS installed for the game.
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$GameDir = $env:RAVENFIELD_DIR
if (-not $GameDir) { $GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Ravenfield' }
$Pocket = Join-Path $GameDir 'BepInEx\plugins\MissionGunner\voice\pocket'

$Python = Join-Path $Pocket 'runtime\python.exe'
if (-not (Test-Path -LiteralPath $Python -PathType Leaf)) {
    $Python = Join-Path $Pocket 'runtime\Scripts\python.exe'
}
foreach ($required in @($Python, (Join-Path $Pocket 'ready'), (Join-Path $Pocket 'server.py'))) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Missing $required. Build and prepare Pocket TTS first."
    }
}

& $Python -I -u (Join-Path $Root 'tests\voice-server.tests.py') (Join-Path $Pocket 'server.py')
if ($LASTEXITCODE -ne 0) { throw 'Voice server tests failed' }
