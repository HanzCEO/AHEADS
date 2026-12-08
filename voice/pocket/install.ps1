#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ModelRepo,
    [Parameter(Mandatory = $true)][string]$References,
    [Parameter(Mandatory = $true)][string]$Manifest,
    [Parameter(Mandatory = $true)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$ModelRepo = (Resolve-Path -LiteralPath $ModelRepo).Path
$Variant = Join-Path $ModelRepo 'languages\english_18m_refl_2026-10'

function Resolve-ModelFile([string]$Name) {
    $source = Get-Item -LiteralPath (Join-Path $Variant $Name)
    if ($source.Length -gt 200) { return $source.FullName }

    $pointer = Get-Content -LiteralPath $source.FullName -Raw
    if ($pointer -notmatch '(?m)^oid sha256:([0-9a-f]{64})\s*$') {
        throw "Invalid Pocket TTS file: $source"
    }

    $oid = $Matches[1]
    $gitDir = git -C $ModelRepo rev-parse --absolute-git-dir
    if ($LASTEXITCODE -ne 0) { throw "Could not find the Git LFS cache for $source" }
    $lfsFile = Join-Path $gitDir "lfs\objects\$($oid.Substring(0, 2))\$($oid.Substring(2, 2))\$oid"
    if (-not (Test-Path -LiteralPath $lfsFile -PathType Leaf)) {
        throw "Missing Pocket TTS Git LFS object for $source. Fetch the selected model files in $ModelRepo first."
    }

    return $lfsFile
}

$weights = Resolve-ModelFile 'model.safetensors'
$tokenizer = Resolve-ModelFile 'tokenizer.model'
if (-not (Test-Path -LiteralPath $References -PathType Container) -or
    -not (Test-Path -LiteralPath $Manifest -PathType Leaf)) {
    throw 'Supply the squad reference recordings and voice manifest before installing Pocket TTS.'
}

$uv = (Get-Command uv -ErrorAction Stop).Source
$runtime = Join-Path $Destination 'runtime'
$python = Join-Path $runtime 'Scripts\python.exe'
New-Item -ItemType Directory -Force -Path $Destination | Out-Null
$ready = Join-Path $Destination 'ready'
if (Test-Path -LiteralPath $ready) { Remove-Item -LiteralPath $ready }

if (-not (Test-Path -LiteralPath $python)) {
    & $uv venv --python 3.12 $runtime
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the Pocket TTS runtime.' }
}

$torchIndex = if (Get-Command nvidia-smi -ErrorAction SilentlyContinue) { 'cu128' } else { 'cpu' }
& $uv pip install --python $python --index-url "https://download.pytorch.org/whl/$torchIndex" 'torch==2.8.0' 'torchaudio==2.8.0'
if ($LASTEXITCODE -ne 0) { throw 'Could not install PyTorch for Pocket TTS.' }
& $uv pip install --python $python 'pocket-tts==4.0.1'
if ($LASTEXITCODE -ne 0) { throw 'Could not install Pocket TTS.' }

$server = Join-Path $Destination 'server.py'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'server.py') -Destination $server -Force
Copy-Item -LiteralPath $weights -Destination (Join-Path $Destination 'model.safetensors') -Force
Copy-Item -LiteralPath $tokenizer -Destination (Join-Path $Destination 'tokenizer.model') -Force

& $python $server --prepare $References $Manifest
if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $ready)) { throw 'Pocket TTS voice preparation failed.' }
Write-Host "Pocket TTS deployed to $Destination" -ForegroundColor Green
