#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Out = Join-Path $Root 'dist\InventoryGrid.Tests.exe'
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Out) | Out-Null
$Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $Csc /nologo /target:exe "/out:$Out" `
    (Join-Path $Root 'src\MissionGunner\Features\InventoryGrid.cs') `
    (Join-Path $Root 'src\MissionGunner\Features\Inventory.Equipment.cs') `
    (Join-Path $Root 'src\MissionGunner\InventoryApi.cs') `
    (Join-Path $Root 'tests\InventoryGrid.Tests.cs')
if ($LASTEXITCODE -ne 0) { throw 'Inventory test compilation failed' }
& $Out
if ($LASTEXITCODE -ne 0) { throw 'Inventory tests failed' }
