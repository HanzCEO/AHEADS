#Requires -Version 5.1
<#
    Mission Gunner - build and deploy.

    Compiles every .cs file under src\MissionGunner against the game's own assemblies and copies the
    result into BepInEx\plugins\MissionGunner. Also deploys the Pocket TTS server and its GPU probe.

    Usage:
        .\build.ps1                  # build + deploy
        .\build.ps1 -BuildOnly       # build only, no deploy
        .\build.ps1 -Package         # build, deploy and create the player ZIP
        .\build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Ravenfield"

    The game directory is also read from the RAVENFIELD_DIR environment variable.
#>
[CmdletBinding()]
param(
    [string]$GameDir = $env:RAVENFIELD_DIR,
    [string]$PocketModelRepo = $env:MISSIONGUNNER_POCKET_MODEL_REPO,
    [ValidateSet('French', 'German')][string[]]$PocketRadioLanguages,
    [switch]$BuildOnly,
    [switch]$Package
)

$ErrorActionPreference = 'Stop'
if ($BuildOnly -and $Package) { throw '-Package includes deployment.' }
if ($PocketRadioLanguages -and -not $PocketModelRepo) { throw '-PocketRadioLanguages requires -PocketModelRepo.' }

$ProjectRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$SourceDir   = Join-Path $ProjectRoot 'src\MissionGunner'
$OutDir      = Join-Path $ProjectRoot 'dist'
$ConfigDir   = $SourceDir

if (-not $GameDir) {
    $GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Ravenfield'
}

$Managed = Join-Path $GameDir 'ravenfield_Data\Managed'
$Core    = Join-Path $GameDir 'BepInEx\core'

foreach ($required in @($SourceDir, (Join-Path $Managed 'Assembly-CSharp.dll'), (Join-Path $Core 'BepInEx.dll'))) {
    if (-not (Test-Path $required)) {
        throw "Missing required path: $required"
    }
}

# Every .cs file under the source folder is part of the plugin; obj\ and bin\ belong to IDE builds.
$Sources = @(Get-ChildItem -Path $SourceDir -Filter '*.cs' -Recurse -File |
    Where-Object { $_.FullName -notmatch '\\(obj|bin)\\' } |
    Sort-Object FullName |
    ForEach-Object { $_.FullName })
if ($Sources.Count -eq 0) {
    throw "No .cs files found under $SourceDir"
}

# The in-box .NET Framework compiler is the only one guaranteed to exist here.
$Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $Csc)) {
    throw "C# compiler not found at $Csc"
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$Dll = Join-Path $OutDir 'MissionGunner.dll'

$References = @(
    'mscorlib.dll', 'netstandard.dll', 'System.dll', 'System.Core.dll',
    'Assembly-CSharp.dll', 'AstarPathfindingProject.dll', 'UnityEngine.dll', 'UnityEngine.CoreModule.dll', 'UnityEngine.TerrainModule.dll',
    'UnityEngine.PhysicsModule.dll', 'UnityEngine.AnimationModule.dll', 'UnityEngine.IMGUIModule.dll', 'UnityEngine.InputLegacyModule.dll', 'UnityEngine.AudioModule.dll',
    'UnityEngine.TextRenderingModule.dll', 'UnityEngine.UIModule.dll', 'UnityEngine.UI.dll', 'UnityEngine.AssetBundleModule.dll', 'UnityEngine.ScreenCaptureModule.dll',
    'UnityEngine.ImageConversionModule.dll',
    'Unity.Postprocessing.Runtime.dll', 'com.rlabrecque.steamworks.net.dll'
)

$CscArgs = @('/nologo', '/noconfig', '/target:library', '/nostdlib+', '/warn:4', "/out:$Dll")
foreach ($ref in $References) {
    $CscArgs += "/r:$(Join-Path $Managed $ref)"
}
$CscArgs += "/r:$(Join-Path $Core 'BepInEx.dll')"
$CscArgs += "/r:$(Join-Path $Core '0Harmony.dll')"
$CscArgs += "/resource:$(Join-Path $SourceDir 'Assets\MagazineNextgenSilhouette.png'),MissionGunner.MagazineNextgenSilhouette.png"
foreach ($clip in (Get-ChildItem -LiteralPath (Join-Path $SourceDir 'Assets\Suppression') -Filter '*.wav' -File | Sort-Object Name)) {
    $CscArgs += "/resource:$($clip.FullName),MissionGunner.Suppression.$($clip.Name)"
}
$CscArgs += $Sources

Write-Host "Compiling MissionGunner.dll..." -ForegroundColor Cyan
& $Csc $CscArgs
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Build succeeded: $Dll" -ForegroundColor Green

$PocketSource = Join-Path $ProjectRoot 'voice\pocket'
$Devices = Join-Path $OutDir 'MissionGunner.VoiceDevices.exe'
& $Csc /nologo /target:exe /platform:x64 "/out:$Devices" (Join-Path $PocketSource 'VoiceDevices.cs')
if ($LASTEXITCODE -ne 0) {
    throw "Voice device probe compilation failed with exit code $LASTEXITCODE"
}

if ($BuildOnly) { return }

$PluginDir = Join-Path $GameDir 'BepInEx\plugins\MissionGunner'
New-Item -ItemType Directory -Force -Path $PluginDir | Out-Null

# The game holds the plugin DLL open while running, so wait for the lock to clear.
$Target = Join-Path $PluginDir 'MissionGunner.dll'
if (Get-Process ravenfield -ErrorAction SilentlyContinue) {
    Write-Host "Ravenfield is running - waiting for it to close so the DLL can be replaced..." -ForegroundColor Yellow
}

$Copied = $false
for ($attempt = 1; $attempt -le 30; $attempt++) {
    try {
        Copy-Item $Dll $Target -Force
        $Copied = $true
        break
    }
    catch {
        Start-Sleep -Seconds 1
    }
}
if (-not $Copied) {
    throw "Could not replace $Target after 30s. Close Ravenfield and run build.ps1 again."
}

$ConfigTemplate = Join-Path $ConfigDir 'MissionGunner.cfg.example'
$InstalledConfig = Join-Path $GameDir 'BepInEx\config\local.missiongunner.cfg'
if ((Test-Path $ConfigTemplate) -and -not (Test-Path $InstalledConfig)) {
    Copy-Item $ConfigTemplate $InstalledConfig
    Write-Host "Installed default config." -ForegroundColor DarkGray
}

$PocketDir = Join-Path $PluginDir 'voice\pocket'
New-Item -ItemType Directory -Force -Path $PocketDir | Out-Null
Copy-Item -LiteralPath $Devices -Destination $PocketDir -Force
Copy-Item -LiteralPath (Join-Path $PocketSource 'server.py') -Destination $PocketDir -Force
if ($PocketModelRepo) {
    $PocketInstallArgs = @{
        ModelRepo = $PocketModelRepo
        Destination = $PocketDir
        References = Join-Path $ProjectRoot 'voice\build\references'
        Manifest = Join-Path $PocketSource 'voices.json'
    }
    if ($PocketRadioLanguages) { $PocketInstallArgs.RadioLanguages = $PocketRadioLanguages }
    & (Join-Path $PocketSource 'install.ps1') @PocketInstallArgs
}

if ($Package) {
    $Python = Join-Path $PocketDir 'runtime\python.exe'
    if (-not (Test-Path -LiteralPath $Python -PathType Leaf)) {
        $Python = Join-Path $PocketDir 'runtime\Scripts\python.exe'
    }
    if (-not (Test-Path -LiteralPath $Python -PathType Leaf) -or
        -not (Test-Path -LiteralPath (Join-Path $PocketDir 'ready') -PathType Leaf)) {
        throw 'Install Pocket TTS with -PocketModelRepo before packaging the mod.'
    }
    & $Python -I (Join-Path $PocketSource 'package.py') $Dll $PocketDir (Join-Path $OutDir 'MissionGunner-player.zip')
    if ($LASTEXITCODE -ne 0) { throw 'Player packaging failed.' }
}

Write-Host "Deployed to $PluginDir" -ForegroundColor Green
