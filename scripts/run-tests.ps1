<#
.SYNOPSIS
Builds Release x64 and runs a pull request test selection, with optional advisory managed coverage.
.DESCRIPTION
The Windows half of the pull request, main-push and merge-train test commands: scripts/run-tests-core.sh runs it with
-Selection Core, and the Windows job with -Selection OsSpecific. Every selection skips the RequiresAdmin tests (no
elevation) and the DumpFile tests, which write MFT dump files and run in the nightly coverage run
(scripts/run-coverage.ps1).
By default, Coverlet measures the managed code only (no native coverage). If collection fails after the tests pass, the
step discards the measurement and tools/post_advisory_coverage.py reports coverage unavailable. With -NoCoverage,
Coverlet collection is disabled and the actual dotnet test exit code is returned directly. The TRX file lands in
TestResults/windows/tests.trx and, when collecting coverage, the Cobertura report lands in
TestResults/windows/coverage.cobertura.xml.
.PARAMETER Selection
Core runs the tests that behave alike on every operating system, OsSpecific the tests marked
[TestCategory("OsSpecific")], and All (the default) both.
.PARAMETER NativeOutputSupplied
Passed to scripts/build-windows.ps1: CI restored the Release native output from its cache.
.PARAMETER NoCoverage
Disables Coverlet instrumentation and returns the actual dotnet test exit code without the coverage TRX fallback.
#>
[CmdletBinding()]
param(
    [ValidateSet('All', 'Core', 'OsSpecific')]
    [string] $Selection = 'All',
    [switch] $NativeOutputSupplied,
    [switch] $NoCoverage
)

$ErrorActionPreference = 'Stop'

$repositoryRoot = if ($env:GITHUB_WORKSPACE) { [string]$env:GITHUB_WORKSPACE } else { (Resolve-Path -LiteralPath "$PSScriptRoot/..").Path }
$testProject = Join-Path $repositoryRoot 'MFTLib.Tests/MFTLib.Tests.csproj'
$resultsDirectory = Join-Path $repositoryRoot 'TestResults/windows'
$coberturaFile = Join-Path $resultsDirectory 'coverage.cobertura.xml'
$trxFile = Join-Path $resultsDirectory 'tests.trx'
$env:MFTLIB_EXPECT_QUERY_TESTS = '0'

foreach ($resultFile in @($coberturaFile, $trxFile)) {
    if (Test-Path -LiteralPath $resultFile) { Remove-Item -LiteralPath $resultFile }
}

& "$PSScriptRoot/build-windows.ps1" -NativeOutputSupplied:$NativeOutputSupplied
if ($LASTEXITCODE -ne 0) { exit 1 }

$selectionFilter = @{
    All        = ''
    Core       = 'TestCategory!=OsSpecific&'
    OsSpecific = 'TestCategory=OsSpecific&'
}[$Selection]
$testArguments = @(
    '--no-build', '-c', 'Release', '-p:Platform=x64',
    '--filter', "${selectionFilter}TestCategory!=RequiresAdmin&TestCategory!=DumpFile"
)
if ($NoCoverage) {
    $testArguments += '-p:CollectCoverage=false'
} else {
    # vstest kills a testhost 100 ms after the run ends, which can cut coverlet's exit-time hit-file flush short and drop
    # modules from the report (docs/development-coverage.md); extend the grace period.
    $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT = "120000"
    $testArguments += @(
        '-p:CollectCoverage=true',
        '-p:CoverletOutputFormat=cobertura',
        "-p:CoverletOutput=$coberturaFile"
    )
}
$testArguments += @(
    '--results-directory', $resultsDirectory,
    '--logger', 'trx;LogFileName=tests.trx',
    '--verbosity', 'quiet',
    '--logger', 'console;verbosity=normal'
)

$PSNativeCommandUseErrorActionPreference = $false
dotnet test "$testProject" @testArguments
$testExitCode = $LASTEXITCODE
if ($NoCoverage) { exit $testExitCode }
if ($testExitCode -ne 0) {
    # VSTest writes the current TRX before Coverlet generates the report. Trust only a completed run
    # with passing tests and no failures; a missing or unreadable TRX is not evidence of success.
    try {
        [xml]$report = Get-Content -LiteralPath $trxFile -Raw
        $summary = $report.TestRun.ResultSummary
        $counters = $summary.Counters
        $passed = 0
        $testsPassed = $summary.outcome -ceq 'Completed' -and $counters.failed -ceq '0' -and
            [int]::TryParse($counters.passed, [ref]$passed) -and $passed -gt 0 -and
            $counters.executed -ceq $counters.passed
    } catch {
        $testsPassed = $false
    }
    if (-not $testsPassed) {
        Write-Host 'Tests failed or did not complete.' -ForegroundColor Red
        exit 1
    }
    if (Test-Path -LiteralPath $coberturaFile) { Remove-Item -LiteralPath $coberturaFile }
    Write-Warning 'Coverage unavailable: dotnet test returned an error after VSTest completed successfully.'
}
exit 0
