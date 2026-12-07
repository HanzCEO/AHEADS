#Requires -Version 5.1
param([string]$GameDir = $env:RAVENFIELD_DIR)

$ErrorActionPreference = 'Stop'
if (-not $GameDir) { $GameDir = 'C:\Program Files (x86)\Steam\steamapps\common\Ravenfield' }
$Root = Split-Path -Parent $PSScriptRoot
$Managed = Join-Path $GameDir 'ravenfield_Data\Managed'
$Unity = Join-Path $Managed 'UnityEngine.CoreModule.dll'
$OutDir = Join-Path $Root 'dist\suppression-tests'
$Out = Join-Path $OutDir 'SuppressionGeometry.Tests.exe'
$Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Copy-Item -LiteralPath $Unity -Destination $OutDir
& $Csc /nologo /warn:4 /target:exe "/out:$Out" "/r:$Unity" "/r:$(Join-Path $Managed 'netstandard.dll')" `
    (Join-Path $Root 'src\MissionGunner\SuppressionGeometry.cs') `
    (Join-Path $Root 'src\MissionGunner\SuppressionResponse.cs') `
    (Join-Path $Root 'tests\SuppressionGeometry.Tests.cs')
if ($LASTEXITCODE -ne 0) { throw 'Test compilation failed' }
& $Out
if ($LASTEXITCODE -ne 0) { throw 'Suppression tests failed' }
