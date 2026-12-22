<#
.SYNOPSIS
    Cortex self-update pipeline — pull -> build -> test-gate -> verify -> deploy -> runtime-verify
    -> auto-rollback-on-fail -> report. Designed to run DETACHED (from a one-shot Scheduled Task,
    i.e. OUTSIDE the Bridge's Job Object) so it survives the Bridge/coda shutdown it triggers.

.DESCRIPTION
    DRY-RUN BY DEFAULT: without -Apply this runs the safe half only (pull/build/test/verify the
    signed MSIX against artifacts/update-manifest.json) and STOPS before any deploy. Pass -Apply to
    actually recreate the containers, install the MSIX (force-shutting the old Bridge), relaunch,
    verify /health returns the target version, and roll back to the last-known-good on failure.

    See docs/superpowers/specs/2026-07-06-self-update-design.md.

    USAGE — the script owns the whole pipeline, so a deploy is ONE command:

      # deploy the current working tree (what coda/an agent just built)
      .\scripts\Self-Update.ps1 -Schedule -SkipPull

      # update this machine to the latest origin/main
      .\scripts\Self-Update.ps1 -Schedule

    Do NOT run Build-All.ps1 first and then pass -TargetVersion: this script builds, and Build-All
    bumps version.json every time, so that sequence builds twice and discards the first version.
    -TargetVersion is a pin over already-built artifacts and requires -SkipBuild.

.PARAMETER Apply
    Arm the deploy + rollback. Without it the script is a no-op past verification (dry run).

.PARAMETER Ref
    Git ref to update to. Default: the current branch's upstream (usually origin/main).

.PARAMETER SkipBuild
    Skip git pull + Build-All and verify/deploy the EXISTING artifacts/update-manifest.json. For
    exercising the verify/deploy logic without a multi-minute rebuild.

.PARAMETER SkipTests
    Skip the test-gate. NOT recommended — a red build is exactly what rollback exists to avoid.

.PARAMETER IncludeEvals
    Also run the live-LLM evaluation suites (*Evals) in the test gate. Off by default: those suites
    call real providers and need credentials (EVAL_LLM_API_KEY, SCENARIO_EVAL_BRIDGE_PASSWORD), so
    on a machine without them they fail for environmental reasons and would block every deploy.
    The gate runs every *.Tests project regardless.

.PARAMETER NoPrune
    Disable build-time image cleanup, preserving unrelated local images.

.PARAMETER SkipReranker
    Preserve the existing reranker image during a speech-only update.

.PARAMETER TargetVersion
    Pin the exact version to deploy. This is a guard over ALREADY-BUILT artifacts, so it requires
    -SkipBuild: a build always mints a NEW version (Build-All bumps version.json), which by
    definition cannot equal a version pinned beforehand. To build and deploy in one step, just omit
    this — the script deploys exactly the version it built.

.PARAMETER RollbackDrill
    Safely exercise the auto-rollback path. Implies -Apply. Deploys the (verified, known-good) target
    normally, then FORCES the health gate to fail so the rollback code runs for real — restoring the
    last-known-good MSIX/image and re-verifying /health. Run with -SkipBuild -TargetVersion equal to the
    CURRENTLY INSTALLED version so target == last-known-good: the install is bounced but never leaves its
    current version, and nothing broken is ever shipped. A drill that rolls back healthy exits 0.
#>
[CmdletBinding()]
param(
    [switch]$Apply,
    [switch]$Schedule,
    [string]$Ref = '',
    [switch]$SkipBuild,
    [switch]$SkipTests,
    [switch]$IncludeEvals,
    [switch]$SkipPull,
    [switch]$NoPrune,
    [switch]$SkipReranker,
    [switch]$RollbackDrill,
    [int]$DelaySeconds = 45,
    [string]$TaskName = 'CortexSelfUpdate',
    [string]$TargetVersion = '',
    [string]$MsixPath = '',
    [string]$CertThumbprint = $env:CORTEX_SIGNING_THUMBPRINT,
    [string]$HealthUrl = 'http://localhost:5080/health',
    [string]$Aumid = 'Cortex.Contained.Launcher_hnfrhv5dkzjbe!CortexLauncher',
    [int]$HealthTimeoutSeconds = 120,
    # A normal MSIX install takes ~45s. Past MsixStallSeconds the installed Bridge is relaunched so the owner is not
    # left without it while Windows package servicing is busy; past MsixTimeoutSeconds the deploy gives up (the
    # detached task itself is killed at 30 minutes).
    [int]$MsixStallSeconds = 180,
    [int]$MsixTimeoutSeconds = 1200
)

$ErrorActionPreference = 'Stop'
# Every wait below is bounded by one budget: the detached deploy task is killed at 30 minutes, and a kill skips
# `finally` (lock left behind, no status written), so the script must finish on its own well before that.
$scriptStarted = Get-Date
$taskLimitSeconds = 1800
$finishMarginSeconds = 180
# A rollback drill is a deploy that deliberately fails its own health gate — it needs the full -Apply path.
# It must run inline (the detached scheduled task would not carry the drill flag), so forbid -Schedule.
if ($RollbackDrill -and $Schedule) { throw "-RollbackDrill is inline-only; do not combine it with -Schedule." }
if ($RollbackDrill) { $Apply = $true }

# -TargetVersion pins an EXISTING build. A build always mints a new version (Build-All bumps
# version.json unconditionally), so pinning while building is self-contradictory: the manifest check
# below would reject the freshly-built version, but only AFTER paying for a multi-minute build, and
# the discarded bump burns a version number. Fail here instead, and point at the one-step flow.
if ($TargetVersion -and -not $SkipBuild) {
    throw ("-TargetVersion pins an already-built version, so it requires -SkipBuild. " +
           "To build and deploy in one step, drop -TargetVersion: the script deploys exactly what it builds.")
}
$repoRoot = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $repoRoot 'artifacts'
$manifestPath = Join-Path $artifacts 'update-manifest.json'
$statusPath = Join-Path $artifacts 'update-status.json'
$lockPath = Join-Path $artifacts '.self-update.lock'
$lkgMsix = Join-Path $artifacts 'last-known-good.msix'
$rollbackImageTag = 'cortex-agent:rollback'
$rerankerRollbackImageTag = 'cortex-reranker:rollback'
$log = [System.Collections.Generic.List[string]]::new()

# Compose maps CORTEX_TIMEZONE to the agent's History__TimeZone; recreating the agent must keep the host zone.
. (Join-Path $PSScriptRoot 'Set-CortexTimeZone.ps1')
Set-CortexTimeZoneEnv

function Say([string]$msg, [string]$color = 'Cyan') {
    $line = "[self-update] $msg"
    Write-Host $line -ForegroundColor $color
    $log.Add(("{0}  {1}" -f (Get-Date).ToUniversalTime().ToString('s'), $msg))
}

function Get-InstalledVersion {
    (Get-AppxPackage -Name '*Cortex*' -ErrorAction SilentlyContinue | Select-Object -First 1).Version
}

function Resolve-LkgMsix([string]$version) {
    # Locate the last-known-good MSIX for $version in artifacts. Get-InstalledVersion returns a 4-part
    # Appx version (e.g. 0.2.313.0) but Build-All emits a 3-part artifact name (CortexLauncher-0.2.313.msix),
    # so try the version as-is AND with a trailing '.0' stripped. Returns the first existing path, else $null.
    foreach ($v in @($version, ($version -replace '\.0$', ''))) {
        if (-not $v) { continue }
        $candidate = Join-Path $artifacts "CortexLauncher-$v.msix"
        if (Test-Path $candidate) { return $candidate }
    }
    return $null
}

function Test-HealthAt([string]$expectVersion) {
    # Poll /health until it reports healthy on the expected version, within the budget.
    $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try {
            $h = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 5 -ErrorAction Stop
            if ($h.healthy -eq $true -and ($expectVersion -eq '' -or $h.version -like "$expectVersion*")) {
                return $true
            }
        } catch { }
        Start-Sleep -Seconds 3
    }
    return $false
}

function Test-RerankerAt([string]$expectImageId) {
    # The Bridge reconciles cortex-reranker on startup: a changed image or key makes compose recreate it.
    # Wait until it runs $expectImageId and its healthcheck passes. 'stopped'/'absent' mean the Bridge
    # has reranking disabled (nothing to gate); 'unhealthy' means it never got there within the budget.
    $deadline = (Get-Date).AddSeconds($HealthTimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        $state = $null
        try { $state = (& docker inspect cortex-reranker --format '{{.State.Status}}|{{.Image}}|{{if .State.Health}}{{.State.Health.Status}}{{end}}' 2>$null) } catch { }
        $global:LASTEXITCODE = 0
        if (-not $state) { return 'absent' }
        $status, $image, $health = "$state".Trim() -split '\|'
        if ($status -eq 'exited') { return 'stopped' }
        if ($image -eq $expectImageId -and $health -eq 'healthy') { return 'healthy' }
        Start-Sleep -Seconds 3
    }
    return 'unhealthy'
}

function Register-DeployTask([string]$version) {
    # Register a ONE-SHOT Scheduled Task that runs THIS script with -Apply after a short delay.
    # The Task Scheduler service owns the task's process — it is NOT in coda's / the Bridge's Job
    # Object — so it survives the shutdown the deploy triggers. This is what lets coda "schedule the
    # deploy and let itself be killed". The task re-verifies the manifest and rolls back on failure.
    # A ONE-SHOT task stays REGISTERED after it fires — the trigger is spent, but the
    # registration lives on in 'Ready' with no NextRunTime (there is no -DeleteExpiredTaskAfter
    # here, and adding one would need an EndBoundary, which would fight -StartWhenAvailable).
    # So a *successful* deploy leaves its own task behind. Refusing on mere existence therefore
    # broke every deploy after the first: v0.2.334 was blocked by the registration left by the
    # v0.2.333 deploy three weeks earlier, and only at the very end, after a full build and the
    # whole test gate had already run.
    #
    # Only a GENUINELY LIVE deploy is a reason to refuse. A spent registration is cleared and
    # the deploy proceeds (Register-ScheduledTask below already passes -Force).
    $existing = Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
    if ($existing) {
        $info      = Get-ScheduledTaskInfo -TaskName $TaskName -ErrorAction SilentlyContinue
        $isRunning = $existing.State -eq 'Running'
        $isPending = $null -ne $info -and $null -ne $info.NextRunTime -and $info.NextRunTime -gt (Get-Date)
        if ($isRunning -or $isPending) {
            $when = if ($isRunning) { 'running now' } else { "pending at $($info.NextRunTime)" }
            throw "A deploy task '$TaskName' is already $when — refusing to stack. Wait for it, or remove it first."
        }
        Say "clearing a spent '$TaskName' registration from a previous deploy" 'Yellow'
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
    }
    $pwshExe = (Get-Process -Id $PID).Path
    # Pin the exact target into the detached task so it re-verifies the SAME version/file when it
    # fires — if a build bumped the version in the delay window, the deploy refuses instead of
    # shipping the wrong thing.
    $argLine = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -Apply -SkipBuild -SkipTests -SkipPull -TargetVersion $version"
    if ($MsixPath) { $argLine += " -MsixPath `"$MsixPath`"" }
    if ($CertThumbprint) { $argLine += " -CertThumbprint $CertThumbprint" }
    $action    = New-ScheduledTaskAction -Execute $pwshExe -Argument $argLine
    $trigger   = New-ScheduledTaskTrigger -Once -At ((Get-Date).AddSeconds($DelaySeconds))
    $principal = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive -RunLevel Limited
    $settings  = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 30)
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
    Say "detached deploy scheduled: task '$TaskName' fires in ${DelaySeconds}s -> deploys $version" 'Green'
}

function Get-FailedTestNames([object[]]$testOutput) {
    # `dotnet test` prints "  Failed Namespace.Class.Method [12 ms]" per failure; the trailing duration in brackets
    # tells it apart from other output that starts with "Failed" ("Failed to …"). Theory cases carry their
    # arguments in parentheses, which a --filter cannot match, so the method name alone is kept (it re-runs every
    # case). A name that still does not match a real test is caught by Test-RerunCovered.
    @($testOutput | ForEach-Object {
        if ("$_" -match '^\s*Failed\s+(?<name>[^\s\[(]+)(\([^\]]*\))?\s+\[') { $Matches['name'] }
    } | Select-Object -Unique)
}

function Test-RunAborted([object[]]$testOutput) {
    # A crashed or aborted test host leaves tests unrun: re-running only the reported failures would miss them.
    @($testOutput | Where-Object { "$_" -match 'Test Run Aborted|test run was aborted|Test host process crashed' }).Count -gt 0
}

function Test-RerunCovered([object[]]$retryOutput, [int]$expected) {
    # A re-run counts only when it really executed the failed tests: a filter that matches nothing exits 0 too.
    $summary = @($retryOutput | Where-Object { "$_" -match 'Passed!\s+-\s+Failed:\s+0,\s+Passed:\s+\d+' } | Select-Object -Last 1)
    if ($summary.Count -eq 0) { return $false }
    [void]("$($summary[0])" -match 'Passed:\s+(\d+)')
    [int]$Matches[1] -ge $expected
}

function Get-RemainingBudgetSeconds([int]$reserveSeconds) {
    [int]($taskLimitSeconds - ((Get-Date) - $scriptStarted).TotalSeconds - $finishMarginSeconds - $reserveSeconds)
}

function Install-MsixWatched([string]$path, [string]$label, [bool]$relaunchWhileStalled, [int]$timeoutSeconds) {
    # Add-AppxPackage blocks for as long as Windows package servicing holds the request (2026-12-01: an unrelated
    # package's cleanup stalled a deploy for ~8 minutes with the Bridge already stopped). Run it as a job so this
    # script can report progress, bring the installed Bridge back while it waits, and give up within the task limit.
    # Returns $true when installed, $false on timeout; an install error is rethrown.
    $job = Start-Job -ScriptBlock {
        param($p)
        $ErrorActionPreference = 'Stop'
        Add-AppxPackage -Path $p -ForceUpdateFromAnyVersion -ForceApplicationShutdown
    } -ArgumentList $path
    $started = Get-Date
    $relaunched = $false
    $nextNote = 60
    try {
        while (-not (Wait-Job $job -Timeout 5)) {
            $elapsed = [int]((Get-Date) - $started).TotalSeconds
            if ($relaunchWhileStalled -and -not $relaunched -and $elapsed -ge $MsixStallSeconds) {
                Say "MSIX install of $label still running after ${elapsed}s — Windows package servicing may be busy; relaunching the installed Bridge while waiting" 'Yellow'
                Start-Process "shell:AppsFolder\$Aumid"
                $relaunched = $true
            }
            if ($elapsed -ge $nextNote) {
                Say "still installing $label (${elapsed}s)..." 'Gray'
                $nextNote += 60
            }
            if ($elapsed -ge $timeoutSeconds) {
                Stop-Job $job
                return $false
            }
        }
        Receive-Job $job | Out-Null
        return $true
    }
    finally {
        Remove-Job $job -Force -ErrorAction SilentlyContinue
    }
}

function Write-Status([bool]$ok, [string]$from, [string]$to, [bool]$rolledBack, [string]$reason) {
    $status = [ordered]@{
        ok          = $ok
        fromVersion = $from
        toVersion   = $to
        rolledBack  = $rolledBack
        reason      = $reason
        timestamp   = (Get-Date).ToUniversalTime().ToString('o')
        log         = $log.ToArray()
    }
    $status | ConvertTo-Json -Depth 5 | Set-Content -Path $statusPath -Encoding UTF8
    Say "status written: ok=$ok rolledBack=$rolledBack -> $statusPath" ($(if ($ok) { 'Green' } else { 'Yellow' }))
}

# --- Concurrency guard -------------------------------------------------------
if (Test-Path $lockPath) {
    $age = (Get-Date) - (Get-Item $lockPath).LastWriteTime
    if ($age.TotalMinutes -lt 60) {
        throw "A self-update appears to be in progress (lock < 60m old: $lockPath). Refusing to stack."
    }
    Say "stale lock ($([int]$age.TotalMinutes)m) — reclaiming" 'Yellow'
}
New-Item -ItemType Directory -Force -Path $artifacts | Out-Null
Set-Content -Path $lockPath -Value ((Get-Date).ToUniversalTime().ToString('o')) -Encoding UTF8

try {
    $fromVersion = Get-InstalledVersion
    Say "current installed version: $fromVersion"

    # --- 1. Resolve sources --------------------------------------------------
    # SkipPull builds/deploys the CURRENT working tree (coda deploying what it just built);
    # otherwise fast-forward to the target ref (updating to latest from origin).
    if (-not $SkipPull -and -not $SkipBuild) {
        if (-not $Ref) {
            $Ref = (& git -C $repoRoot rev-parse --abbrev-ref '@{u}' 2>$null)
            if (-not $Ref) { $Ref = 'origin/main' }
        }
        Say "pulling sources: $Ref"
        & git -C $repoRoot fetch --all --prune 2>&1 | Out-Null
        & git -C $repoRoot merge --ff-only $Ref 2>&1 | ForEach-Object { Say "git: $_" 'Gray' }
        if ($LASTEXITCODE -ne 0) { throw "git merge --ff-only $Ref failed (local commits? resolve manually)." }
        & git -C $repoRoot submodule update --init --recursive 2>&1 | Out-Null
    } elseif ($SkipBuild) {
        Say "SkipBuild — using existing artifacts/manifest" 'Yellow'
    } else {
        Say "SkipPull — building the current working tree" 'Yellow'
    }

    # --- 2. Build ------------------------------------------------------------
    if (-not $SkipBuild) {
        Say "building (Build-All)..."
        $buildArgs = @{}
        if ($NoPrune) { $buildArgs['NoPrune'] = $true }
        if ($SkipReranker) { $buildArgs['SkipReranker'] = $true }
        if ($CertThumbprint) { $buildArgs['CertThumbprint'] = $CertThumbprint }
        & (Join-Path $PSScriptRoot 'Build-All.ps1') @buildArgs
        if ($LASTEXITCODE -ne 0) { throw "Build-All failed." }
    }

    # --- 3. Test-gate --------------------------------------------------------
    # Runs before scheduling/deploying (unless -SkipTests). The detached deploy task passes
    # -SkipTests because the gate already ran here, in the scheduling/build step.
    #
    # Scoped to the *.Tests projects rather than the whole solution. tests/ also holds the live-LLM
    # evaluation suites (*Evals), which call real providers and need credentials — on a machine
    # without them they fail environmentally and would block EVERY deploy, and running the solution
    # would also try to `dotnet test` Cortex.Contained.Evals.Setup, which is a UI app, not a test
    # project. Selecting *.Tests drifts the safe way: a new unit-test project is picked up
    # automatically, while anything else under tests/ has to opt in.
    if (-not $SkipTests) {
        $allTestProjects = @(Get-ChildItem (Join-Path $repoRoot 'tests') -Filter '*.csproj' -Recurse)
        $gateProjects = @($allTestProjects | Where-Object { $_.BaseName -like '*.Tests' })
        if ($IncludeEvals) {
            $gateProjects += @($allTestProjects | Where-Object { $_.BaseName -like '*Evals' })
        }
        $gateProjects = @($gateProjects | Sort-Object FullName)

        # A gate that silently selects nothing is worse than no gate — it would wave through a red build.
        if ($gateProjects.Count -eq 0) { throw "TEST GATE FAILED — no test projects matched under tests/." }

        $scope = if ($IncludeEvals) { 'including eval suites' } else { 'eval suites excluded (-IncludeEvals to add)' }
        Say "running tests (gate): $($gateProjects.Count) project(s), $scope"

        # Build once, then test each project with --no-build: the projects share most of their
        # dependency graph, so per-project builds would repeat the same work N times.
        & dotnet build (Join-Path $repoRoot 'cortex-contained.sln') --nologo -v quiet 2>&1 |
            ForEach-Object { if ($_ -match ': error') { Say "build: $_" 'Gray' } }
        if ($LASTEXITCODE -ne 0) { throw "TEST GATE FAILED — solution build failed." }

        $failedProjects = @()
        $flakyTests = @()
        foreach ($proj in $gateProjects) {
            # Capture the exit code IMMEDIATELY after the native call, before any other command can
            # overwrite $LASTEXITCODE, then format the output separately.
            $testOutput = & dotnet test $proj.FullName --no-build --nologo 2>&1
            $testExit = $LASTEXITCODE
            $testOutput | ForEach-Object { if ($_ -match 'Passed!|Failed!|error') { Say "test: $_" 'Gray' } }
            if ($testExit -eq 0) { continue }

            $failedNames = Get-FailedTestNames $testOutput
            $failedNames | ForEach-Object { Say "test: FAILED $_" 'Yellow' }
            if ($failedNames.Count -eq 0 -or (Test-RunAborted $testOutput)) {
                # Not (only) test failures: a crash, abort or timeout leaves tests unrun, so nothing is re-run.
                Say "test: $($proj.BaseName) exited $testExit$(if (Test-RunAborted $testOutput) { ' (test run aborted)' })" 'Yellow'
                $failedProjects += $proj.BaseName
                continue
            }

            # One re-run of exactly the failed tests separates a load-sensitive flake from a real failure.
            Say "test: re-running $($failedNames.Count) failed test(s) of $($proj.BaseName) once..." 'Yellow'
            $filter = ($failedNames | ForEach-Object { "FullyQualifiedName=$_" }) -join '|'
            $retryOutput = & dotnet test $proj.FullName --no-build --nologo --filter $filter 2>&1
            $retryExit = $LASTEXITCODE
            $retryOutput | ForEach-Object { if ($_ -match 'Passed!|Failed!') { Say "test (re-run): $_" 'Gray' } }
            if ($retryExit -eq 0 -and (Test-RerunCovered $retryOutput $failedNames.Count)) {
                Say "test: FLAKY — passed on re-run: $($failedNames -join ', ')" 'Yellow'
                $flakyTests += $failedNames
            } else {
                Get-FailedTestNames $retryOutput | ForEach-Object { Say "test: FAILED again $_" 'Red' }
                $failedProjects += $proj.BaseName
            }
        }
        if ($failedProjects.Count -gt 0) {
            throw "TEST GATE FAILED ($($failedProjects -join ', ')) — aborting before any deploy."
        }
        if ($flakyTests.Count -gt 0) {
            Say "test gate passed with $($flakyTests.Count) flaky test(s) — investigate: $($flakyTests -join ', ')" 'Yellow'
        }
    } else {
        Say "SkipTests — test gate bypassed" 'Yellow'
    }

    # --- 4. Verify the manifest (the build->deploy contract) -----------------
    if (-not (Test-Path $manifestPath)) { throw "No build manifest at $manifestPath." }
    $m = Get-Content $manifestPath -Raw | ConvertFrom-Json

    # coda pins the EXACT version it intends via -TargetVersion. Check the pin against the manifest
    # BEFORE resolving a local — PowerShell variables are case-insensitive, so assigning
    # $resolvedVersion would silently clobber the $TargetVersion pin (use a distinct name).
    if ($TargetVersion -and ($m.version -ne $TargetVersion)) {
        throw "Manifest version $($m.version) != requested -TargetVersion $TargetVersion — refusing (artifacts drifted?)."
    }
    $resolvedVersion = if ($TargetVersion) { $TargetVersion } else { $m.version }

    # A drill must target the CURRENTLY INSTALLED version so target == last-known-good: it deploys, forces a
    # rollback, and lands back where it started. Guard against a bare `-RollbackDrill` (no -SkipBuild
    # -TargetVersion) that would build+deploy a genuinely new version, force it to fail, and silently
    # discard a real release. Normalize the 4-part installed version (0.2.313.0) to the 3-part release form.
    if ($RollbackDrill -and ($resolvedVersion -ne ($fromVersion -replace '\.0$', ''))) {
        throw "RollbackDrill requires target == currently installed version (target=$resolvedVersion, installed=$fromVersion). Re-run with: -SkipBuild -TargetVersion $($fromVersion -replace '\.0$', '')."
    }

    $msixFile = if ($MsixPath) {
        if ([System.IO.Path]::IsPathRooted($MsixPath)) { $MsixPath } else { Join-Path $repoRoot ($MsixPath -replace '/', '\') }
    } else {
        Join-Path $repoRoot ($m.msix.path -replace '/', '\')
    }
    Say "target version $resolvedVersion (commit $($m.gitCommit)); msix $msixFile"

    if (-not (Test-Path $msixFile)) { throw "Target MSIX not found: $msixFile" }
    $actualSha = (Get-FileHash -Algorithm SHA256 -Path $msixFile).Hash.ToLowerInvariant()
    if ($actualSha -ne $m.msix.sha256.ToLowerInvariant()) { throw "MSIX sha256 mismatch — refusing (stale/corrupt or wrong file)." }
    $sig = Get-AuthenticodeSignature -FilePath $msixFile
    if ($sig.Status -ne 'Valid') { throw "MSIX signature not Valid ($($sig.Status)) — refusing." }
    $sigThumb = $sig.SignerCertificate.Thumbprint
    if ($sigThumb -ne $m.msix.certThumbprint) { throw "MSIX signer thumbprint $sigThumb != manifest $($m.msix.certThumbprint) — refusing." }
    Say "manifest verified: sha256 OK, signature Valid, thumbprint OK" 'Green'

    # Image pins exist only when this machine opted in to the reranker sidecar (older manifests have
    # none): the tag must still point at the image id recorded at build time, so the deploy ships exactly
    # what was built and test-gated.
    $rerankerPin = if ($m.imageIds) { "$($m.imageIds.'cortex-reranker')".Trim() } else { '' }
    if ($rerankerPin) {
        $rerankerTag = $m.images.'cortex-reranker'
        $actualId = $null
        try { $actualId = (& docker image inspect $rerankerTag --format '{{.Id}}' 2>$null) } catch { }
        $global:LASTEXITCODE = 0
        if ("$actualId".Trim() -ne $rerankerPin) { throw "Image $rerankerTag is '$actualId' but the manifest pins $rerankerPin — refusing (rebuilt or retagged since the build?)." }
        Say "image pin verified: cortex-reranker $rerankerPin" 'Green'
    }

    # --- 5. Gate: schedule (detached, for coda) / dry-run / deploy inline -----
    if ($Schedule) {
        Register-DeployTask $resolvedVersion
        Write-Status -ok $true -from $fromVersion -to $resolvedVersion -rolledBack $false -reason "scheduled(+${DelaySeconds}s)"
        Say "coda can now report the pending restart and exit — the detached task owns the deploy." 'Green'
        return
    }
    if (-not $Apply) {
        Say "DRY RUN — verified and ready. Pass -Schedule (detached, for coda) or -Apply (inline) to deploy $fromVersion -> $resolvedVersion." 'Green'
        Write-Status -ok $true -from $fromVersion -to $resolvedVersion -rolledBack $false -reason 'dry-run'
        return
    }

    # --- 6. Snapshot last-known-good (for rollback) --------------------------
    $lkgSaved = $false
    $prevMsix = Resolve-LkgMsix $fromVersion
    if ($prevMsix) { Copy-Item $prevMsix $lkgMsix -Force; $lkgSaved = $true; Say "last-known-good MSIX saved ($fromVersion): $(Split-Path -Leaf $prevMsix)" }
    else { Say "no MSIX for current version $fromVersion in artifacts — MSIX rollback unavailable" 'Yellow' }
    # Snapshot the agent image the RUNNING container is currently on — that is the true
    # last-known-good. Do NOT snapshot cortex-agent:latest: Build-All has already retagged :latest
    # to the NEW version before this runs, so tagging :latest here would make "rollback" point at the
    # very image we are about to deploy (a rollback that rolls forward — the 0.2.315 failure mode).
    $lkgImageSaved = $false
    try {
        $runningAgentImage = (& docker inspect cortex-agent --format '{{.Image}}' 2>$null)
        if ($runningAgentImage) {
            & docker tag $runningAgentImage $rollbackImageTag 2>$null
            $lkgImageSaved = $true
            Say "snapshotted running agent image ($runningAgentImage) as $rollbackImageTag"
        }
        else {
            $normFrom = ($fromVersion -replace '\.0$', '')
            & docker image inspect "cortex-agent:$normFrom" *> $null
            if ($LASTEXITCODE -eq 0) { & docker tag "cortex-agent:$normFrom" $rollbackImageTag 2>$null; $lkgImageSaved = $true; Say "snapshotted cortex-agent:$normFrom as $rollbackImageTag (fallback)" }
            else { Say "could not resolve a known-good agent image for rollback (no running container, no cortex-agent:$normFrom)" 'Yellow' }
        }
    } catch { Say "could not snapshot agent image for rollback: $_" 'Yellow' }

    # Opt-in reranker: the new Bridge recreates the sidecar on startup (compose recreates it when
    # cortex-reranker:latest changed). Snapshot the image the RUNNING sidecar uses, for rollback.
    $rerankerWasRunning = $false
    $rerankerRollbackSaved = $false
    if ($rerankerPin) {
        try {
            $runningReranker = (& docker inspect cortex-reranker --format '{{if .State.Running}}{{.Image}}{{end}}' 2>$null)
            $global:LASTEXITCODE = 0
            if ($runningReranker) {
                $rerankerWasRunning = $true
                & docker tag $runningReranker $rerankerRollbackImageTag 2>$null
                $rerankerRollbackSaved = ($LASTEXITCODE -eq 0)
                $global:LASTEXITCODE = 0
                Say "snapshotted running reranker image ($runningReranker) as $rerankerRollbackImageTag"
            }
        } catch { Say "could not snapshot reranker image for rollback: $_" 'Yellow' }
    }

    # cortex-dialog (the default Discord voice engine) is pinned by digest. Pull it before the Bridge restarts so
    # the Bridge's 60 s `compose up dialog` never waits on a download. Best effort: the legacy engine needs none.
    Say "pulling the pinned cortex-dialog image..."
    & docker compose -f (Join-Path $repoRoot 'docker-compose.yml') --profile voice pull dialog 2>&1 | ForEach-Object { Say "docker: $_" 'Gray' }
    # cortex-stt is pinned by digest too; the Bridge's `compose up -d stt` recreates it when the pin changed
    # (e.g. a promoted STT backend). Pre-pull so that recreate never waits on a multi-GB download.
    Say "pulling the pinned cortex-stt image..."
    & docker compose -f (Join-Path $repoRoot 'docker-compose.yml') --profile voice pull stt 2>&1 | ForEach-Object { Say "docker: $_" 'Gray' }
    $global:LASTEXITCODE = 0

    # --- 7. Deploy: containers, then MSIX ------------------------------------
    Say "recreating containers ($($m.images.'cortex-agent'), $($m.images.'voice-id'))..."
    & docker compose -f (Join-Path $repoRoot 'docker-compose.yml') up -d --force-recreate --no-deps cortex-agent voice-id 2>&1 | ForEach-Object { Say "docker: $_" 'Gray' }

    Say "installing MSIX $resolvedVersion (stops the Bridge)..."
    # Leave room for the health gate, a rollback install and its health gate inside the task budget.
    $installTimeout = [Math]::Max(60, [Math]::Min($MsixTimeoutSeconds, (Get-RemainingBudgetSeconds (2 * $HealthTimeoutSeconds + 300))))
    if (-not (Install-MsixWatched $msixFile $resolvedVersion $true $installTimeout)) {
        Say "MSIX install of $resolvedVersion did not finish within ${installTimeout}s — Windows package servicing is stuck (Event Viewer → Applications and Services Logs → Microsoft → Windows → AppXDeploymentServer → Operational). The queued install may still complete later; if it does, the new Bridge starts without a health gate." 'Red'
        # The containers already run the new agent: put the previous one back so the installed Bridge gets its own agent.
        if ($lkgImageSaved) {
            & docker tag $rollbackImageTag cortex-agent:latest 2>$null
            if ($rerankerRollbackSaved) { & docker tag $rerankerRollbackImageTag cortex-reranker:latest 2>$null }
            & docker compose -f (Join-Path $repoRoot 'docker-compose.yml') up -d --force-recreate --no-deps cortex-agent 2>&1 | Out-Null
            $global:LASTEXITCODE = 0
            Say "restored the previous agent image ($rollbackImageTag)" 'Yellow'
        }
        Start-Process "shell:AppsFolder\$Aumid"
        $back = Test-HealthAt $fromVersion
        Say ("Bridge " + $(if ($back) { "is back up on $fromVersion" } else { 'did NOT come back healthy on the previous version — MANUAL INTERVENTION NEEDED' })) $(if ($back) { 'Yellow' } else { 'Red' })
        Write-Status -ok $false -from $fromVersion -to $resolvedVersion -rolledBack $back -reason 'msix-install-timeout'
        throw "MSIX install timed out after ${installTimeout}s."
    }
    Say "relaunching Bridge via $Aumid"
    Start-Process "shell:AppsFolder\$Aumid"

    # --- 8. Runtime verify ---------------------------------------------------
    Say "verifying /health reports $resolvedVersion..."
    # A rollback drill deploys the (known-good) target, then forces this gate to fail so the rollback
    # path below runs for real. Everything else is a genuine /health check.
    $healthy = if ($RollbackDrill) { Say "DRILL: forcing health-gate failure to exercise the rollback path" 'Yellow'; $false } else { Test-HealthAt $resolvedVersion }
    if ($healthy -and $rerankerWasRunning) {
        Say "verifying cortex-reranker runs the pinned image $rerankerPin and is healthy..."
        $rerankerState = Test-RerankerAt $rerankerPin
        Say "reranker: $rerankerState" $(if ($rerankerState -eq 'unhealthy') { 'Red' } else { 'Green' })
        $healthy = $rerankerState -ne 'unhealthy'
    }
    if ($healthy) {
        Say "HEALTHY on $resolvedVersion — update complete" 'Green'
        Write-Status -ok $true -from $fromVersion -to $resolvedVersion -rolledBack $false -reason 'deployed'
        return
    }

    # --- 9. Rollback ---------------------------------------------------------
    Say ($(if ($RollbackDrill) { "DRILL — exercising rollback" } else { "target did NOT come healthy within ${HealthTimeoutSeconds}s" }) + " — ROLLING BACK") 'Red'
    $rolledBack = $false
    if ($lkgSaved) {
        try {
            & docker tag $rollbackImageTag cortex-agent:latest 2>$null
            # The last-known-good Bridge recreates the reranker from the restored tag when it starts.
            if ($rerankerRollbackSaved) { & docker tag $rerankerRollbackImageTag cortex-reranker:latest 2>$null }
            & docker compose -f (Join-Path $repoRoot 'docker-compose.yml') up -d --force-recreate --no-deps cortex-agent 2>&1 | Out-Null
            $rollbackTimeout = [Math]::Max(60, (Get-RemainingBudgetSeconds $HealthTimeoutSeconds))
            if (-not (Install-MsixWatched $lkgMsix "last-known-good $fromVersion" $true $rollbackTimeout)) {
                throw "last-known-good MSIX install timed out after ${rollbackTimeout}s"
            }
            Start-Process "shell:AppsFolder\$Aumid"
            $rolledBack = Test-HealthAt $fromVersion
            if ($rolledBack -and $rerankerRollbackSaved) {
                $rollbackId = "$(& docker image inspect $rerankerRollbackImageTag --format '{{.Id}}' 2>$null)".Trim()
                $global:LASTEXITCODE = 0
                Say "reranker after rollback: $(Test-RerankerAt $rollbackId)"
            }
            Say ("rollback " + $(if ($rolledBack) { 'HEALTHY on ' + $fromVersion } else { 'did NOT come healthy — MANUAL INTERVENTION NEEDED' })) $(if ($rolledBack) { 'Yellow' } else { 'Red' })
        } catch { Say "rollback error: $_" 'Red' }
    } else {
        Say "no last-known-good MSIX — cannot roll back automatically. MANUAL INTERVENTION NEEDED." 'Red'
    }

    if ($RollbackDrill) {
        # A drill's whole point is the rollback: healthy-after-rollback is SUCCESS, not failure.
        Say ("ROLLBACK DRILL COMPLETE — rollback " + $(if ($rolledBack) { "succeeded (healthy on $fromVersion)" } else { 'FAILED — investigate the rollback path' })) $(if ($rolledBack) { 'Green' } else { 'Red' })
        Write-Status -ok $rolledBack -from $fromVersion -to $resolvedVersion -rolledBack $rolledBack -reason 'rollback-drill'
        if ($rolledBack) { return }
        throw "Rollback drill FAILED: rollback did not come healthy."
    }

    Write-Status -ok $false -from $fromVersion -to $resolvedVersion -rolledBack $rolledBack -reason 'health-gate-failed'
    throw "Self-update failed its health gate (rolledBack=$rolledBack)."
}
finally {
    Remove-Item $lockPath -Force -ErrorAction SilentlyContinue
}
