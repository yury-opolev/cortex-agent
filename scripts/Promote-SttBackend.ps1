<#
.SYNOPSIS
    Promote the CTranslate2 whisper-stt backend to the compose default, ONLY when its gate passed.

.DESCRIPTION
    Reads report.json and evaluation-meta.json written by Invoke-SttBackendEvaluation.ps1 and
    refuses unless:
      - the report is promotion evidence (gate passed, candidate backend ctranslate2);
      - the evaluated candidate is a released GHCR whisper-stt image;
      - the pulled image is byte-for-byte the evaluated one (same image id);
      - the image really runs the ctranslate2 backend (WHISPER_BACKEND baked into the image).
    Then it rewrites the stt service in docker-compose.yml: the WHISPER_STT_IMAGE default digest
    becomes the evaluated image's digest and the local-build backend default becomes ctranslate2.
    Nothing else in the file changes. Commit the change and deploy with Self-Update; the Bridge
    recreates cortex-stt on the new digest at startup (the image is already pulled here).

    Rollback: restore the previous digest/backend lines (git revert the promotion commit) and
    redeploy. Immediate rollback without a deploy: set a user environment variable
    WHISPER_STT_IMAGE=<previous digest reference> (printed below), restart the Bridge, then
    `docker compose -f "$env:LOCALAPPDATA\Cortex\docker-compose.yml" --profile voice up -d stt`.

.EXAMPLE
    .\scripts\Promote-SttBackend.ps1 -EvaluationDir "$env:LOCALAPPDATA\Cortex\stt-eval\20261221-140000"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$EvaluationDir,
    [string]$ComposePath = (Join-Path (Split-Path -Parent $PSScriptRoot) 'docker-compose.yml'),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
$releasedRepository = 'ghcr.io/yury-opolev/whisper-stt'
$digestPattern = '^ghcr\.io/yury-opolev/whisper-stt@sha256:[0-9a-f]{64}$'
$imageLine = '(?m)^(    image: "\$\{WHISPER_STT_IMAGE:-)(ghcr\.io/yury-opolev/whisper-stt@sha256:[0-9a-f]{64})(\}")(?=\r?$)'
$backendLine = '(?m)^(        WHISPER_BACKEND: "\$\{WHISPER_STT_BACKEND:-)(\w+)(\}")(?=\r?$)'

function Read-Json([string]$Path) {
    if (-not (Test-Path $Path)) { throw "missing $Path" }
    return Get-Content -Raw -Path $Path | ConvertFrom-Json
}

function Invoke-DockerText([string[]]$Arguments) {
    $output = & docker @Arguments
    if ($LASTEXITCODE -ne 0) { throw "docker $($Arguments -join ' ') failed ($LASTEXITCODE)" }
    return (@($output) -join "`n").Trim()
}

$report = Read-Json (Join-Path $EvaluationDir 'report.json')
$meta = Read-Json (Join-Path $EvaluationDir 'evaluation-meta.json')
if ($report.promotionEvidence -ne $true -or $report.gate.passed -ne $true -or $report.candidate.backend -ne 'ctranslate2') {
    throw "refusing: the report is not ctranslate2 promotion evidence (reasons: $($report.gate.reasons -join ', '))"
}

$tolerated = @($report.gate.tolerated)
if ($tolerated.Count -gt 0) {
    Write-Host '*** TOLERATED REGRESSIONS (gate passed under --tolerance) ***' -ForegroundColor Yellow
    foreach ($item in $tolerated) { Write-Host "    $item" -ForegroundColor Yellow }
    Write-Host '*** Accepted only because every language p50 is >=30% faster; review before promoting. ***' -ForegroundColor Yellow
}

$image = [string]$meta.candidateImage
if (-not $image.StartsWith("${releasedRepository}:") -and -not $image.StartsWith("${releasedRepository}@")) {
    throw "refusing: only a released $releasedRepository image can be pinned (evaluated: $image)"
}

Invoke-DockerText @('pull', $image) | Out-Null
$digests = (Invoke-DockerText @('image', 'inspect', '--format', '{{join .RepoDigests "\n"}}', $image)) -split "`n"
$digest = $digests | Where-Object { $_ -match $digestPattern } | Select-Object -First 1
if (-not $digest) { throw "refusing: no $releasedRepository digest for $image" }

$imageId = Invoke-DockerText @('image', 'inspect', '--format', '{{.Id}}', $image)
if ($imageId -ne [string]$meta.candidateImageId) {
    throw "refusing: $image is $imageId but the evaluated image was $($meta.candidateImageId)"
}

$backend = Invoke-DockerText @('run', '--rm', '--entrypoint', 'printenv', $digest, 'WHISPER_BACKEND')
if ($backend -ne 'ctranslate2') { throw "refusing: $digest runs backend '$backend', not ctranslate2" }

# Explicit UTF-8: Windows PowerShell 5.1 reads without -Encoding as ANSI and would corrupt non-ASCII comments.
$utf8 = [System.Text.UTF8Encoding]::new($false)
$compose = [System.IO.File]::ReadAllText($ComposePath, $utf8)
$imageMatches = [regex]::Matches($compose, $imageLine)
$backendMatches = [regex]::Matches($compose, $backendLine)
if ($imageMatches.Count -ne 1 -or $backendMatches.Count -ne 1) {
    throw "refusing: expected exactly one stt image line and one WHISPER_STT_BACKEND line in $ComposePath"
}

$previous = $imageMatches[0].Groups[2].Value
$updated = [regex]::Replace($compose, $imageLine, { param($m) $m.Groups[1].Value + $digest + $m.Groups[3].Value })
$updated = [regex]::Replace($updated, $backendLine, { param($m) $m.Groups[1].Value + 'ctranslate2' + $m.Groups[3].Value })

Write-Host "stt image : $previous -> $digest"
Write-Host "rollback  : WHISPER_STT_IMAGE=$previous (see the script help)"
if ($DryRun) {
    Write-Host 'dry run: docker-compose.yml not modified'
    exit 0
}

[System.IO.File]::WriteAllText($ComposePath, $updated, $utf8)
Write-Host "updated $ComposePath; commit it and deploy with .\scripts\Self-Update.ps1 -Schedule -SkipPull"
