#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Out = Join-Path $Root 'dist\AheadsInput.Tests.exe'
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Out) | Out-Null
$Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $Csc /nologo /target:exe "/out:$Out" `
    (Join-Path $Root 'src\MissionGunner\AheadsInput.cs') `
    (Join-Path $Root 'tests\AheadsInput.Tests.cs')
if ($LASTEXITCODE -ne 0) { throw 'Input test compilation failed' }
& $Out
if ($LASTEXITCODE -ne 0) { throw 'Input tests failed' }
