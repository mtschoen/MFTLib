# Regression tests for shared coverage child runner and callers
# (coverage-child.ps1, coverage-log.ps1, native-coverage-elevated.ps1, run-coverage.ps1)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/coverage-child.ps1"
. "$PSScriptRoot/test-assertions.ps1"

$processWatchdogSeconds = if ($env:MFTLIB_SCRIPT_TEST_TIMEOUT_SECONDS) {
    [int]$env:MFTLIB_SCRIPT_TEST_TIMEOUT_SECONDS
} else { 180 }

function Wait-TestProcess([Diagnostics.Process]$Process) {
    if (-not $Process.WaitForExit([TimeSpan]::FromSeconds($processWatchdogSeconds))) {
        $Process.Kill($true)
        $Process.WaitForExit()
        throw 'Integration fixture did not complete before the shared hang watchdog'
    }
}

function Get-PwshPath {
    @(Get-Command pwsh -CommandType Application -ErrorAction Stop)[0].Source
}

function Invoke-TestScript([string]$Path, [string[]]$Arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = Get-PwshPath
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in (@('-NoProfile', '-File', $Path) + $Arguments)) {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::Start($start)
    try {
        $output = $process.StandardOutput.ReadToEndAsync()
        $errorOutput = $process.StandardError.ReadToEndAsync()
        Wait-TestProcess $process
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Output = $output.GetAwaiter().GetResult()
            ErrorOutput = $errorOutput.GetAwaiter().GetResult()
        }
    } finally {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
}

$testDir = Join-Path ([IO.Path]::GetTempPath()) ("MFTLib coverage ' `$ [fixture] " + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($testDir) | Out-Null
$guardedFixtureDir = Join-Path ([IO.Path]::GetTempPath()) ("MFTLibGuarded" + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($guardedFixtureDir) | Out-Null

function New-TestRequest([string]$Target, [string[]]$Arguments = @(), [string]$NameSuffix = '') {
    $suffix = if ($NameSuffix) { "_$NameSuffix" } else { '' }
    @{
        Target = $Target
        Arguments = $Arguments
        WorkingDirectory = $testDir
        LogPath = (Join-Path $testDir "child$suffix.log")
        DonePath = (Join-Path $testDir "child$suffix.done")
        Environment = @{ VSTEST_TESTHOST_SHUTDOWN_TIMEOUT = '120000' }
    }
}

try {
    . "$PSScriptRoot/test-native-coverage-elevated.target-execution.ps1"

    . "$PSScriptRoot/test-native-coverage-elevated.child-monitor.ps1"

    . "$PSScriptRoot/test-native-coverage-elevated.log-tailer.ps1"

    . "$PSScriptRoot/test-native-coverage-elevated.callers.ps1"

    . "$PSScriptRoot/test-native-coverage-elevated.non-elevated-smokes.ps1"

    . "$PSScriptRoot/test-native-coverage-elevated.elevation-prompt.ps1"

    Write-Host "`nAll shared coverage runner and caller regression tests passed successfully!"
}
finally {
    Reset-LogTailer
    if (Test-Path -LiteralPath $testDir) {
        Remove-Item -LiteralPath $testDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $guardedFixtureDir) {
        Remove-Item -LiteralPath $guardedFixtureDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
