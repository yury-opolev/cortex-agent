param(
    [string]$Base,
    [switch]$IncludeSpeechSidecars
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$report = Join-Path $root "artifacts\quality\csharp.json"
$arguments = @("check", "--root", $root, "--report", $report)
if ($Base) { $arguments += @("--base", $Base) }
& dotnet run --project (Join-Path $root "tools\Cortex.CodeQuality") -- @arguments
if ($LASTEXITCODE -ne 0) { throw "C# source quality failed." }
$pythonArguments = @("check", "--report", (Join-Path $root "artifacts\quality\python.json"))
if ($Base) { $pythonArguments += @("--base", $Base) }
& python (Join-Path $root "scripts\source_quality.py") @pythonArguments
if ($LASTEXITCODE -ne 0) { throw "Python source quality failed." }

if ($IncludeSpeechSidecars) {
    foreach ($name in @("whisper-stt", "uni-voices")) {
        $sidecar = Join-Path $root "lib\$name"
        $checker = Join-Path $sidecar "scripts\source_quality.py"
        if (-not (Test-Path $checker)) { throw "Initialize the pinned $name submodule before checking it." }
        & python $checker check --report (Join-Path $root "artifacts\quality\$name.json")
        if ($LASTEXITCODE -ne 0) { throw "$name source quality failed." }
    }
}
