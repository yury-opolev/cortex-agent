<#
.SYNOPSIS
    Run the whisper-stt CTranslate2 promotion gate on this machine (Docker Desktop + NVIDIA GPU).

.DESCRIPTION
    1. Builds the synthetic corpus if -CorpusDir has no manifest.json
       (lib\whisper-stt\scripts\build_synthetic_corpus.py; cortex-uni-voices must be running).
    2. Makes sure the baseline and candidate images exist: a ghcr.io reference is pulled, a local
       tag is built from lib\whisper-stt when missing or with -Rebuild. The baseline defaults to the
       Transformers image production runs today (the WHISPER_STT_IMAGE pin in docker-compose.yml).
    3. Stops cortex-stt to free VRAM for the run and starts it again afterwards (finally block).
       Do not use voice while this runs.
    4. Validates the corpus, then runs `python -m evaluation run` once per backend inside its
       image (--gpus all, corpus mounted read-only at /corpus, results at /out).
    5. Runs `compare --memory-unmeasured-ok` inside the candidate image: Docker Desktop/WSL
       cannot read per-process GPU memory, so memory is recorded as unmeasured and only the
       latency improvement can carry promotion (the waiver is written into the report).
    Writes base.json, cand.json, report.json and evaluation-meta.json (image ids, corpus, waiver)
    to -OutDir. Exit code is compare's: 0 passed, 1 gate failed, 2 unusable input.

    To produce evidence Promote-SttBackend.ps1 accepts, evaluate the RELEASED candidate:
    -CandidateImage ghcr.io/yury-opolev/whisper-stt:<version>-ct2

.EXAMPLE
    .\scripts\Invoke-SttBackendEvaluation.ps1 -CandidateImage ghcr.io/yury-opolev/whisper-stt:0.1.9-ct2
.EXAMPLE
    .\scripts\Invoke-SttBackendEvaluation.ps1 -DryRun
#>
[CmdletBinding()]
param(
    [string]$CorpusDir = (Join-Path $env:LOCALAPPDATA 'Cortex\stt-eval-corpus'),
    [string]$OutDir = (Join-Path $env:LOCALAPPDATA ('Cortex\stt-eval\' + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    [string]$BaselineImage = '',
    [string]$CandidateImage = 'whisper-stt:ct2',
    [string]$Language = 'auto',
    [string]$SttContainer = 'cortex-stt',
    [switch]$Rebuild,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$source = Join-Path $repoRoot 'lib\whisper-stt'

if (-not $BaselineImage) {
    # Default baseline: the Transformers image production runs today (the compose pin).
    $compose = Get-Content -Raw (Join-Path $repoRoot 'docker-compose.yml')
    $BaselineImage = [regex]::Match($compose, 'WHISPER_STT_IMAGE:-(ghcr\.io/yury-opolev/whisper-stt@sha256:[0-9a-f]{64})').Groups[1].Value
    if (-not $BaselineImage) { throw 'no pinned whisper-stt image found in docker-compose.yml' }
}

function Invoke-Docker([string[]]$Arguments, [switch]$AllowFailure) {
    Write-Host "docker $($Arguments -join ' ')" -ForegroundColor Gray
    if ($DryRun) { $global:LASTEXITCODE = 0; return }
    & docker @Arguments | ForEach-Object { Write-Host $_ }
    if ($LASTEXITCODE -ne 0 -and -not $AllowFailure) { throw "docker $($Arguments[0]) failed ($LASTEXITCODE)" }
}

function Test-DockerImage([string]$Image) {
    if ($DryRun) { return $true }
    & docker image inspect $Image *> $null
    return $LASTEXITCODE -eq 0
}

function Initialize-EvaluationImage([string]$Image, [string]$Backend) {
    if ($Image.StartsWith('ghcr.io/')) { Invoke-Docker @('pull', $Image); return }
    if ($Rebuild -or -not (Test-DockerImage $Image)) {
        Invoke-Docker @('build', '--build-arg', "WHISPER_BACKEND=$Backend", '-t', $Image, $source)
    }
}

function Get-ImageId([string]$Image) {
    if ($DryRun) { return 'dry-run' }
    return (& docker image inspect --format '{{.Id}}' $Image).Trim()
}

function Invoke-Evaluation([string]$Image, [string]$Backend, [string[]]$Command, [switch]$Gpu, [switch]$AllowFailure) {
    $dockerArgs = @('run', '--rm')
    if ($Gpu) { $dockerArgs += @('--gpus', 'all') }
    $dockerArgs += @('-e', "WHISPER_BACKEND=$Backend", '-v', "${CorpusDir}:/corpus:ro", '-v', "${OutDir}:/out",
        '--entrypoint', 'python', $Image, '-m', 'evaluation') + $Command
    Invoke-Docker $dockerArgs -AllowFailure:$AllowFailure
}

$manifest = Join-Path $CorpusDir 'manifest.json'
if (-not (Test-Path $manifest)) {
    $builder = Join-Path $source 'scripts\build_synthetic_corpus.py'
    Write-Host "python $builder --out $CorpusDir" -ForegroundColor Gray
    if (-not $DryRun) {
        & python $builder --out $CorpusDir
        if ($LASTEXITCODE -ne 0) { throw 'corpus build failed (is cortex-uni-voices running?)' }
    }
}

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
Initialize-EvaluationImage $BaselineImage 'transformers'
Initialize-EvaluationImage $CandidateImage 'ctranslate2'

$sttWasRunning = $false
if (-not $DryRun) { $sttWasRunning = (& docker inspect --format '{{.State.Running}}' $SttContainer 2>$null) -eq 'true' }
$code = 2
try {
    if ($sttWasRunning) { Invoke-Docker @('stop', $SttContainer) }
    Invoke-Evaluation $CandidateImage 'ctranslate2' @('validate', '--manifest', '/corpus/manifest.json')
    Invoke-Evaluation $BaselineImage 'transformers' @('run', '--manifest', '/corpus/manifest.json', '--out', '/out/base.json', '--language', $Language) -Gpu
    Invoke-Evaluation $CandidateImage 'ctranslate2' @('run', '--manifest', '/corpus/manifest.json', '--out', '/out/cand.json', '--language', $Language) -Gpu
    Invoke-Evaluation $CandidateImage 'ctranslate2' @('compare', '--baseline', '/out/base.json', '--candidate', '/out/cand.json', '--report', '/out/report.json', '--memory-unmeasured-ok') -AllowFailure
    $code = $LASTEXITCODE
}
finally {
    if ($sttWasRunning) { Invoke-Docker @('start', $SttContainer) -AllowFailure }
}

$synthetic = $false
if (Test-Path $manifest) { $synthetic = [bool]((Get-Content -Raw $manifest | ConvertFrom-Json).synthetic) }
$meta = [ordered]@{
    createdUtc = (Get-Date).ToUniversalTime().ToString('o')
    baselineImage = $BaselineImage
    baselineImageId = Get-ImageId $BaselineImage
    candidateImage = $CandidateImage
    candidateImageId = Get-ImageId $CandidateImage
    corpusDir = $CorpusDir
    syntheticCorpus = $synthetic
    language = $Language
    memoryWaiver = 'memory_unmeasured_ok'
}
$meta | ConvertTo-Json | Set-Content -Path (Join-Path $OutDir 'evaluation-meta.json') -Encoding utf8

$reportPath = Join-Path $OutDir 'report.json'
if (Test-Path $reportPath) {
    $gate = (Get-Content -Raw $reportPath | ConvertFrom-Json).gate
    $verdict = if ($gate.passed) { 'PASSED' } else { 'FAILED: ' + ($gate.reasons -join ', ') }
    Write-Host "STT gate $verdict (memory: $($gate.memoryEvidence)); report: $reportPath"
}
exit $code
