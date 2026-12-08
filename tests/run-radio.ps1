#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$Out = Join-Path $Root 'dist\RadioLocalization.Tests.exe'
New-Item -ItemType Directory -Force -Path (Split-Path -Parent $Out) | Out-Null
$Csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
& $Csc /nologo /warn:4 /codepage:65001 /target:exe "/out:$Out" `
    (Join-Path $Root 'src\MissionGunner\Features\Lltb\RadioLocalization.cs') `
    (Join-Path $Root 'tests\RadioLocalization.Tests.cs')
if ($LASTEXITCODE -ne 0) { throw 'Radio test compilation failed' }
& $Out
if ($LASTEXITCODE -ne 0) { throw 'Radio localization tests failed' }
