#Requires -Version 5.1
<#
    Mission Gunner - build and deploy.

    Compiles every .cs file under src\MissionGunner against the game's own assemblies and copies the
    result into BepInEx\plugins\MissionGunner. Also builds the squad voice server (voice\server) and
    deploys it with its models to BepInEx\plugins\MissionGunner\voice.

    Usage:
        .\build.ps1                  # build + deploy
        .\build.ps1 -BuildOnly       # build only, no deploy
        .\build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Ravenfield"

    The game directory is also read from the RAVENFIELD_DIR environment variable.
#>
[CmdletBinding()]
param(
    [string]$GameDir = $env:RAVENFIELD_DIR,
    [string]$PocketModelRepo = $env:MISSIONGUNNER_POCKET_MODEL_REPO,
    [switch]$BuildOnly
)

$ErrorActionPreference = 'Stop'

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
$CscArgs += $Sources

Write-Host "Compiling MissionGunner.dll..." -ForegroundColor Cyan
& $Csc $CscArgs
if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Build succeeded: $Dll" -ForegroundColor Green

# --- Squad voice server ----------------------------------------------------------------------
# A separate x64 exe the mod starts; it needs C# 7 and ONNX Runtime, so it is built with Visual
# Studio's Roslyn compiler and NuGet packages fetched into voice\build\packages. The models come
# from voice\export. Without either, the mod builds and runs voiceless.
$VoiceSourceDir = Join-Path $ProjectRoot 'voice\server'
$VoiceOutDir    = Join-Path $ProjectRoot 'voice\build\server'
$VoiceModels    = Join-Path $ProjectRoot 'voice\build\models'
$VoicePackages  = Join-Path $ProjectRoot 'voice\build\packages'
$VoiceBuilt     = $false

# Package, version, and the files of it the server ships with.
$VoiceRuntime = @(
    @('Microsoft.ML.OnnxRuntime.Managed', '1.20.1', 'lib\netstandard2.0\Microsoft.ML.OnnxRuntime.dll'),
    @('Microsoft.ML.OnnxRuntime.DirectML', '1.20.1', 'runtimes\win-x64\native\onnxruntime.dll'),
    @('Microsoft.AI.DirectML', '1.15.2', 'bin\x64-win\DirectML.dll'),
    @('System.Memory', '4.5.5', 'lib\net461\System.Memory.dll'),
    @('System.Buffers', '4.5.1', 'lib\net461\System.Buffers.dll'),
    @('System.Numerics.Vectors', '4.5.0', 'lib\net46\System.Numerics.Vectors.dll'),
    @('System.Runtime.CompilerServices.Unsafe', '4.5.3', 'lib\net461\System.Runtime.CompilerServices.Unsafe.dll')
)

function Get-VoicePackage([string]$Id, [string]$Version) {
    $name = "$($Id.ToLowerInvariant()).$Version"
    $dir = Join-Path $VoicePackages $name
    if (Test-Path $dir) { return $dir }

    New-Item -ItemType Directory -Force -Path $VoicePackages | Out-Null
    $zip = Join-Path $VoicePackages "$name.zip"
    if (-not (Test-Path $zip)) {
        Write-Host "Downloading $Id $Version..." -ForegroundColor DarkGray
        $url = "https://api.nuget.org/v3-flatcontainer/$($Id.ToLowerInvariant())/$Version/$name.nupkg"
        [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
        (New-Object Net.WebClient).DownloadFile($url, "$zip.part")
        Move-Item "$zip.part" $zip
    }

    Expand-Archive -Path $zip -DestinationPath "$dir.part" -Force
    Move-Item "$dir.part" $dir
    return $dir
}

$Vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$Roslyn = $null
if (Test-Path $Vswhere) {
    $Roslyn = & $Vswhere -latest -prerelease -products * -requires Microsoft.Component.MSBuild `
        -find 'MSBuild\**\Bin\Roslyn\csc.exe' | Select-Object -First 1
}

if (-not $Roslyn) {
    Write-Warning "Visual Studio (or its Build Tools) not found; skipping the voice server."
}
else {
    New-Item -ItemType Directory -Force -Path $VoiceOutDir | Out-Null
    foreach ($package in $VoiceRuntime) {
        $dir = Get-VoicePackage $package[0] $package[1]
        Copy-Item (Join-Path $dir $package[2]) $VoiceOutDir -Force
    }

    $Framework = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $VoiceSources = @(Get-ChildItem -Path $VoiceSourceDir -Filter '*.cs' -File | Sort-Object FullName | ForEach-Object { $_.FullName })
    $VoiceArgs = @('-nologo', '-noconfig', '-nostdlib+', '-langversion:latest', '-optimize+', '-platform:x64',
        '-target:exe', '-utf8output', "-out:$(Join-Path $VoiceOutDir 'MissionGunner.Voice.exe')")
    foreach ($ref in 'mscorlib.dll', 'System.dll', 'System.Core.dll', 'netstandard.dll', 'System.Web.Extensions.dll') {
        $VoiceArgs += "-r:$(Join-Path $Framework $ref)"
    }
    foreach ($ref in 'Microsoft.ML.OnnxRuntime.dll', 'System.Memory.dll', 'System.Buffers.dll') {
        $VoiceArgs += "-r:$(Join-Path $VoiceOutDir $ref)"
    }
    $VoiceArgs += $VoiceSources

    Write-Host "Compiling MissionGunner.Voice.exe..." -ForegroundColor Cyan
    & $Roslyn $VoiceArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Voice server compilation failed with exit code $LASTEXITCODE"
    }

    Write-Host "Build succeeded: $VoiceOutDir" -ForegroundColor Green
    $VoiceBuilt = $true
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

# Copies the files of $From that are missing or different under $To; the models are large.
# With -Prune, files under $To that $From no longer has are removed.
function Sync-Directory([string]$From, [string]$To, [switch]$Prune) {
    $changed = 0
    if ($Prune -and (Test-Path $To)) {
        foreach ($file in Get-ChildItem -Path $To -File -Recurse) {
            if (-not (Test-Path (Join-Path $From $file.FullName.Substring($To.Length).TrimStart('\')))) {
                Remove-Item $file.FullName
                $changed++
            }
        }
    }

    foreach ($file in Get-ChildItem -Path $From -File -Recurse) {
        $target = Join-Path $To $file.FullName.Substring($From.Length).TrimStart('\')
        $existing = Get-Item $target -ErrorAction SilentlyContinue
        if ($existing -and $existing.Length -eq $file.Length -and $existing.LastWriteTimeUtc -eq $file.LastWriteTimeUtc) {
            continue
        }

        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item $file.FullName $target -Force
        $changed++
    }
    return $changed
}

if ($VoiceBuilt) {
    $VoiceDir = Join-Path $PluginDir 'voice'
    if (-not (Test-Path (Join-Path $VoiceModels 'voices.json'))) {
        Write-Warning "No voice models in $VoiceModels; run voice\export first. Skipping the voice server."
    }
    elseif (Get-Process MissionGunner.Voice -ErrorAction SilentlyContinue) {
        Write-Warning "The voice server is running; close Ravenfield to deploy it. Skipping the voice server."
    }
    else {
        $changed = (Sync-Directory $VoiceOutDir $VoiceDir) + (Sync-Directory $VoiceModels (Join-Path $VoiceDir 'models') -Prune)
        Write-Host "Voice server deployed to $VoiceDir ($changed files updated)" -ForegroundColor Green
    }
}

$PocketDir = Join-Path $PluginDir 'voice\pocket'
$PocketSource = Join-Path $ProjectRoot 'voice\pocket'
if ($PocketModelRepo) {
    & (Join-Path $PocketSource 'install.ps1') -ModelRepo $PocketModelRepo -Destination $PocketDir `
        -References (Join-Path $ProjectRoot 'voice\build\references') -Manifest (Join-Path $VoiceModels 'voices.json')
}
elseif (Test-Path (Join-Path $PocketDir 'ready')) {
    Copy-Item (Join-Path $PocketSource 'server.py') (Join-Path $PocketDir 'server.py') -Force
}

Write-Host "Deployed to $PluginDir" -ForegroundColor Green
