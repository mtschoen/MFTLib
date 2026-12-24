# Native C++ code coverage for MFTLibNative using Microsoft.CodeCoverage.Console
# Builds Debug|x64 (linked with /PROFILE), instruments the DLL, runs tests, and reports.
#
# Usage:
#   .\scripts\native-coverage.ps1
#   .\scripts\native-coverage.ps1 -HtmlReport   # also generate HTML report

[CmdletBinding(PositionalBinding = $false)]
param(
    [switch]$HtmlReport,
    [string]$TestFilter,
    [Parameter(ValueFromRemainingArguments)]
    [string[]]$RunnerArguments = @()
)

function Assert-NativeCoverageReport([string]$ReportPath) {
    try {
        [xml]$coverage = Get-Content -LiteralPath $ReportPath -Raw
        if ($null -eq $coverage.DocumentElement) { throw 'XML has no root element' }
    } catch {
        throw "Invalid native coverage XML at ${ReportPath}: $($_.Exception.Message)"
    }
    $nativePackages = @($coverage.SelectNodes("/coverage/packages/package[@name='MFTLibNative']"))
    if ($nativePackages.Count -ne 1) {
        throw "Expected one MFTLibNative package in $ReportPath; found $($nativePackages.Count)"
    }
    $package = $nativePackages[0]
    foreach ($attribute in @('line-rate', 'branch-rate')) {
        $rate = 0.0
        $validRate = [double]::TryParse(
            $package.GetAttribute($attribute),
            [Globalization.NumberStyles]::Float,
            [Globalization.CultureInfo]::InvariantCulture,
            [ref]$rate)
        if (-not $validRate -or [double]::IsNaN($rate) -or [double]::IsInfinity($rate) -or $rate -lt 0 -or $rate -gt 1) {
            throw "Invalid native coverage $attribute in $ReportPath"
        }
    }
    # Count class lines, as tools/native_line_coverage.py does: `line-rate` differs between collector versions.
    $lines = @($package.SelectNodes('./classes/class/lines/line'))
    $coveredLineCount = @($lines | Where-Object { [int]$_.hits -gt 0 }).Count
    if ($coveredLineCount -lt 1) {
        throw "MFTLibNative package in $ReportPath has no covered lines"
    }
    [pscustomobject]@{ Package = $package; CoveredLineCount = $coveredLineCount; LineCount = $lines.Count }
}

if ($MyInvocation.InvocationName -eq '.') { return }

$ErrorActionPreference = "Stop"
$PSNativeCommandUseErrorActionPreference = $false

# The shared coverage child runner passes switch names and values as array elements.
if ($RunnerArguments -contains '-HtmlReport') { $HtmlReport = $true }
for ($index = 0; $index -lt $RunnerArguments.Count; $index++) {
    if ($RunnerArguments[$index] -eq '-TestFilter' -and -not $TestFilter) {
        if ($index + 1 -eq $RunnerArguments.Count) { throw 'Missing value for -TestFilter' }
        $TestFilter = $RunnerArguments[$index + 1]
    }
}

. "$PSScriptRoot/windows-tools.ps1"
$coverageTool = Get-WindowsCodeCoverage
$solutionRoot = Split-Path -Parent $PSScriptRoot
$nativeDll = Join-Path $solutionRoot "MFTLib.Tests\bin\x64\Debug\net10.0\MFTLibNative.dll"
$testProject = Join-Path $solutionRoot "MFTLib.Tests\MFTLib.Tests.csproj"
$coberturaOutput = Join-Path $solutionRoot "native-coverage.cobertura.xml"
$resultsDirectory = Join-Path $solutionRoot "MFTLib.Tests\coverage-report\native-test-results"
$filterArguments = if ($TestFilter) { @('--filter', $TestFilter) } else { @() }
$settings = Join-Path $solutionRoot "native-coverage.runsettings"
$htmlOutput = Join-Path $solutionRoot 'native-coverage-html'
$evidencePaths = @($coberturaOutput, $resultsDirectory)
if ($HtmlReport) { $evidencePaths += $htmlOutput }
foreach ($path in $evidencePaths) {
    if (Test-Path -LiteralPath $path) {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}

Write-Host "=== Building Debug|x64 ===" -ForegroundColor Cyan
& "$PSScriptRoot/build-windows.ps1" -Configuration Debug
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }

Write-Host "`n=== Instrumenting MFTLibNative.dll ===" -ForegroundColor Cyan
& $coverageTool instrument $nativeDll
if ($LASTEXITCODE -ne 0) { Write-Error "Instrumentation failed"; exit 1 }

Write-Host "`n=== Running tests with coverage collection ===" -ForegroundColor Cyan
& $coverageTool collect `
    --settings $settings `
    --output $coberturaOutput `
    --output-format cobertura `
    -- dotnet test $testProject -p:Platform=x64 --no-build -c Debug --blame-hang-timeout 15m --results-directory $resultsDirectory @filterArguments
$collectionExitCode = $LASTEXITCODE
if ($collectionExitCode -ne 0) {
    Write-Warning "Coverage collection failed with exit code $collectionExitCode"
    exit $collectionExitCode
}
if (-not (Test-Path -LiteralPath $coberturaOutput -PathType Leaf)) {
    throw "Coverage output not found at $coberturaOutput"
}
$report = Assert-NativeCoverageReport $coberturaOutput
$package = $report.Package

Write-Host "`n=== Native Coverage Results ===" -ForegroundColor Cyan
$lineRate = [math]::Round($report.CoveredLineCount * 100 / $report.LineCount, 2)
$branchRate = [math]::Round([double]$package.'branch-rate' * 100, 1)
Write-Host "  MFTLibNative: ${lineRate}% line, ${branchRate}% branch" -ForegroundColor Green
foreach ($class in $package.classes.class) {
    $className = if ($class.name) { $class.name } else { '(global)' }
    $lines = @($class.SelectNodes('./lines/line'))
    $uncoveredLines = @($lines | Where-Object { [int]$_.hits -eq 0 } | ForEach-Object { [int]$_.number } | Sort-Object -Unique)
    if ($uncoveredLines.Count -gt 0) {
        $classLineRate = [math]::Round(($lines.Count - $uncoveredLines.Count) * 100 / $lines.Count, 1)
        Write-Host "    $className`: ${classLineRate}% ($($uncoveredLines.Count) uncovered lines)"
    }
}
Write-Host "`nCobertura report: $coberturaOutput"

if ($HtmlReport) {
    if (-not (Get-Command reportgenerator -ErrorAction SilentlyContinue)) {
        Write-Warning 'reportgenerator was not found on PATH. Install the global tool: dotnet tool install --global dotnet-reportgenerator-globaltool; ensure its tools directory is on PATH.'
        exit 1
    }
    Write-Host "`n=== Generating HTML report ===" -ForegroundColor Cyan
    & reportgenerator "-reports:$coberturaOutput" "-targetdir:$htmlOutput" "-reporttypes:Html"
    $reportExitCode = $LASTEXITCODE
    if ($reportExitCode -ne 0) {
        Write-Warning "HTML report generation failed with exit code $reportExitCode"
        exit $reportExitCode
    }
    $htmlIndex = Join-Path $htmlOutput 'index.html'
    if (-not (Test-Path -LiteralPath $htmlIndex -PathType Leaf)) {
        throw "HTML report was not generated at $htmlIndex"
    }
    Write-Host "HTML report: $htmlIndex"
}
exit 0
