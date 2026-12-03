#Requires -Version 5.1
<# Refresh local game references and a versioned source snapshot. Never launches Ravenfield. #>
[CmdletBinding()]
param(
    [string]$GameDir = $env:RAVENFIELD_DIR,
    [string]$ToolsDir
)

$ErrorActionPreference = 'Stop'
if (-not $ToolsDir) { $ToolsDir = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) '..\_tools' }
if (-not $GameDir) { $GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Ravenfield' }
$Managed = Join-Path $GameDir 'ravenfield_Data\Managed'
$Assembly = Join-Path $Managed 'Assembly-CSharp.dll'
$Decompiler = Join-Path $ToolsDir 'dnSpyEx-6.6.0\dnSpy.Console.exe'
foreach ($required in @($Assembly, $Decompiler)) {
    if (-not (Test-Path $required)) { throw "Missing required path: $required" }
}

$hash = (Get-FileHash $Assembly -Algorithm SHA256).Hash
$Refs = Join-Path $ToolsDir 'RavenfieldRefs'
$Snapshot = Join-Path $ToolsDir ("RavenfieldDecompiled\" + $hash.Substring(0, 16))
$Complete = Join-Path $Snapshot 'snapshot.json'
if (-not (Test-Path $Complete)) {
    New-Item -ItemType Directory -Force -Path $Snapshot | Out-Null
    & $Decompiler --no-color --no-resources --no-sln --dont-tokens --threads 4 `
        --asm-path $Managed -o $Snapshot $Assembly
    if ($LASTEXITCODE -ne 0) { throw "Decompilation failed: $LASTEXITCODE" }
    @{
        source = $Assembly
        sha256 = $hash
        sourceModifiedUtc = (Get-Item $Assembly).LastWriteTimeUtc.ToString('o')
        refreshedUtc = [DateTime]::UtcNow.ToString('o')
        decompiler = 'dnSpyEx 6.6.0'
    } | ConvertTo-Json | Set-Content $Complete -Encoding UTF8
}

# Keep the old reference set, and refresh every reference already used here, plus build references.
if (Test-Path (Join-Path $Refs 'Assembly-CSharp.dll')) {
    $oldHash = (Get-FileHash (Join-Path $Refs 'Assembly-CSharp.dll') -Algorithm SHA256).Hash
    $Backup = Join-Path $ToolsDir ("RavenfieldRefs-history\" + $oldHash.Substring(0, 16))
    if ($oldHash -ne $hash -and -not (Test-Path $Backup)) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Backup) | Out-Null
        Copy-Item $Refs $Backup -Recurse
    }
}
New-Item -ItemType Directory -Force -Path $Refs | Out-Null
$names = @('Assembly-CSharp.dll', 'Assembly-CSharp-firstpass.dll', 'AstarPathfindingProject.dll')
$names += @(Get-ChildItem $Refs -Filter '*.dll' -File | Select-Object -ExpandProperty Name)
$names += @(Get-ChildItem $Managed -Filter 'UnityEngine*.dll' -File | Select-Object -ExpandProperty Name)
foreach ($name in ($names | Select-Object -Unique)) {
    $source = Join-Path $Managed $name
    if (Test-Path $source) { Copy-Item $source (Join-Path $Refs $name) -Force }
}
foreach ($name in @('BepInEx.dll', '0Harmony.dll')) {
    Copy-Item (Join-Path $GameDir "BepInEx\core\$name") (Join-Path $Refs $name) -Force
}
Write-Host "References refreshed: $Refs"
Write-Host "Decompiled source: $Snapshot"
Write-Host "Assembly SHA-256: $hash"
