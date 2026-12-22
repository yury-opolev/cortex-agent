<#
.SYNOPSIS
    Readable report of live Discord voice conversation performance (latency per stage, targets).

.DESCRIPTION
    Runs scripts\voice-turn-report.py --json over the Bridge logs and prints the Pipecat engine's
    numbers as a table with the spec targets. The logs contain timings only, never words.
    Guide: docs\voice-performance.md

.EXAMPLE
    .\scripts\Show-VoiceReport.ps1                 # today
.EXAMPLE
    .\scripts\Show-VoiceReport.ps1 -Days 7         # the last 7 days including today
.EXAMPLE
    .\scripts\Show-VoiceReport.ps1 -From 2026-12-22 -To 2026-12-28
#>
[CmdletBinding()]
param(
    [int]$Days = 1,
    [string]$From = '',
    [string]$To = ''
)

$ErrorActionPreference = 'Stop'
if (-not $To) { $To = (Get-Date).ToString('yyyy-MM-dd') }
if (-not $From) { $From = (Get-Date $To).AddDays(1 - [Math]::Max(1, $Days)).ToString('yyyy-MM-dd') }

$script = Join-Path $PSScriptRoot 'voice-turn-report.py'
$raw = & python $script --from $From --to $To --json
if ($LASTEXITCODE -ne 0) { throw "voice-turn-report.py failed ($LASTEXITCODE)" }
$p = ($raw -join "`n" | ConvertFrom-Json).pipecat

Write-Host "Voice performance $From .. $To" -ForegroundColor Cyan
if (-not $p -or -not $p.turns) {
    Write-Host 'No voice turns in this period (talk to Emma in Discord voice, then run again).' -ForegroundColor Yellow
    return
}

function Format-Seconds($ms) { if ($null -eq $ms) { '-' } else { '{0:N1} s' -f ($ms / 1000) } }
function Get-Mark($value, $limit) { if ($null -eq $value) { '' } elseif ($value -le $limit) { 'OK' } else { 'OVER' } }

$first = $p.endOfSpeechToFirstAudioMs
$rows = @(
    [pscustomobject]@{ Stage = 'End of speech -> Emma starts speaking'; Median = Format-Seconds $first.median; P90 = Format-Seconds $first.p90
        Target = '<= 3.5 s / <= 6 s'; Status = "$(Get-Mark $first.median 3500) / $(Get-Mark $first.p90 6000)" }
    [pscustomobject]@{ Stage = '  ...turn end decided at'; Median = Format-Seconds $p.endOfSpeechToUserTurnMs.median; P90 = Format-Seconds $p.endOfSpeechToUserTurnMs.p90; Target = ''; Status = '' }
    [pscustomobject]@{ Stage = '  ...transcript ready (STT) at'; Median = Format-Seconds $p.sttMs.median; P90 = Format-Seconds $p.sttMs.p90; Target = ''; Status = '' }
    [pscustomobject]@{ Stage = '  ...sent to the agent at'; Median = Format-Seconds $p.dispatchMs.median; P90 = Format-Seconds $p.dispatchMs.p90; Target = ''; Status = '' }
    [pscustomobject]@{ Stage = '  ...first reply text (LLM) at'; Median = Format-Seconds $p.agentFirstTextMs.median; P90 = Format-Seconds $p.agentFirstTextMs.p90; Target = ''; Status = '' }
    [pscustomobject]@{ Stage = 'Turns that used tools -> first audio'; Median = Format-Seconds $p.toolTurnEndOfSpeechToFirstAudioMs.median; P90 = Format-Seconds $p.toolTurnEndOfSpeechToFirstAudioMs.p90; Target = ''; Status = '' }
)
$rows | Format-Table -AutoSize | Out-String -Width 200 | Write-Host

$false50 = $p.falseInterruptionsPer50Turns
Write-Host ("Turns: {0} (with tools: {1}, rejected by speaker check: {2})" -f $p.turns, $p.toolTurnEndOfSpeechToFirstAudioMs.n, $p.rejectedTurns)
Write-Host ("Interrupted by you: {0}%   false interruptions: {1} ({2} per 50 turns, target <= 1: {3})" -f $p.interruptedPct, $p.falseInterruptions, $false50, (Get-Mark $false50 1))
if ($p.preemption) {
    Write-Host ("Early start (preemption): {0} of {1} turns ({2}%)" -f $p.preemption.released, $p.turns, $p.preemption.releasedPct)
}
Write-Host 'Before the voice work: 9.0 s median / 16.7 s p90 end of speech -> first audio.' -ForegroundColor DarkGray
if ($p.turns -lt 30) { Write-Host "Only $($p.turns) turns: numbers are indicative; ~30+ turns give a stable median." -ForegroundColor DarkGray }
