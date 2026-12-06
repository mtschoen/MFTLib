<#
.SYNOPSIS
Restores, builds and runs the instrumented query-test companion suite and validates its TRX counters and native copies.
.PARAMETER Platform
Target platform lane: Windows or Linux.
.PARAMETER RepositoryRoot
Repository checkout root; defaults to GITHUB_WORKSPACE when set, otherwise the parent of scripts/.
#>
[CmdletBinding()]
param(
    [ValidateSet('Windows', 'Linux')]
    [string] $Platform,
    [string] $RepositoryRoot
)

$ErrorActionPreference = 'Stop'

function Invoke-QueryInstrumentationCommand {
    param(
        [Parameter(Mandatory)][string] $FilePath,
        [Parameter(Mandatory)][string[]] $Arguments
    )

    $PSNativeCommandUseErrorActionPreference = $false
    & $FilePath @Arguments | Out-Host
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "$FilePath $($Arguments -join ' ') exited with code $exitCode."
    }
}

function Assert-NonEmptyFile {
    param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][string] $Label)

    $item = Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue
    if (-not $item -or $item -isnot [IO.FileInfo] -or $item.Length -eq 0) {
        throw "$Label was not found or is empty: '$Path'."
    }
}

function Assert-QueryInstrumentationNativeOutputs {
    param(
        [Parameter(Mandatory)][string] $RepositoryRoot,
        [Parameter(Mandatory)][ValidateSet('Windows', 'Linux')][string] $Platform,
        [string] $SmokeArtifactsDirectory = $env:MFTLibSmokeArtifactsDirectory,
        [switch] $VerifyCopies
    )

    $queryTestsRoot = if ([string]::IsNullOrWhiteSpace($SmokeArtifactsDirectory)) {
        Join-Path $RepositoryRoot 'artifacts/query-tests'
    } else {
        Join-Path ([IO.Path]::GetFullPath($SmokeArtifactsDirectory, $RepositoryRoot)) 'query-tests'
    }

    if ($Platform -ceq 'Windows') {
        $sourceDll = Join-Path $RepositoryRoot 'x64/Release/MFTLibNative.dll'
        $sourcePdb = Join-Path $RepositoryRoot 'x64/Release/MFTLibNative.pdb'
        Assert-NonEmptyFile -Path $sourceDll -Label 'Windows native library'
        Assert-NonEmptyFile -Path $sourcePdb -Label 'Windows native symbols'
        if ($VerifyCopies) {
            $expectedDllHash = (Get-FileHash -LiteralPath $sourceDll -Algorithm SHA256).Hash
            $expectedPdbHash = (Get-FileHash -LiteralPath $sourcePdb -Algorithm SHA256).Hash
            foreach ($project in @(
                'MFTLib',
                'MFTLibTestExtensions',
                'SampleProgram.Direct',
                'SampleProgram.Watch',
                'Benchmark',
                'VolumeAccuracy',
                'MFTLib.Tests'
            )) {
                $outputDirectory = Join-Path $queryTestsRoot "$project/bin/x64/Release/net10.0"
                $copiedDll = Join-Path $outputDirectory 'MFTLibNative.dll'
                $copiedPdb = Join-Path $outputDirectory 'MFTLibNative.pdb'
                Assert-NonEmptyFile -Path $copiedDll -Label "Copied native library for $project"
                Assert-NonEmptyFile -Path $copiedPdb -Label "Copied native symbols for $project"
                $actualDllHash = (Get-FileHash -LiteralPath $copiedDll -Algorithm SHA256).Hash
                $actualPdbHash = (Get-FileHash -LiteralPath $copiedPdb -Algorithm SHA256).Hash
                if ($actualDllHash -cne $expectedDllHash) {
                    throw "SHA-256 mismatch for '$copiedDll': expected $expectedDllHash, got $actualDllHash."
                }
                if ($actualPdbHash -cne $expectedPdbHash) {
                    throw "SHA-256 mismatch for '$copiedPdb': expected $expectedPdbHash, got $actualPdbHash."
                }
            }
        }
    }
    else {
        $sourceLibrary = Join-Path $RepositoryRoot 'build/linux-coverage/libMFTLibNative.so'
        Assert-NonEmptyFile -Path $sourceLibrary -Label 'Linux coverage native library'
        if ($VerifyCopies) {
            $expectedLibraryHash = (Get-FileHash -LiteralPath $sourceLibrary -Algorithm SHA256).Hash
            foreach ($project in @('MFTLib', 'MFTLib.Tests')) {
                $copiedLibrary = Join-Path $queryTestsRoot "$project/bin/Debug/net10.0/libMFTLibNative.so"
                Assert-NonEmptyFile -Path $copiedLibrary -Label "Copied Linux native library for $project"
                $actualLibraryHash = (Get-FileHash -LiteralPath $copiedLibrary -Algorithm SHA256).Hash
                if ($actualLibraryHash -cne $expectedLibraryHash) {
                    throw "SHA-256 mismatch for '$copiedLibrary': expected $expectedLibraryHash, got $actualLibraryHash."
                }
            }
        }
    }
}

function Assert-QueryInstrumentationTrx {
    param([Parameter(Mandatory)][string] $TrxPath)

    if (-not (Test-Path -LiteralPath $TrxPath -PathType Leaf)) {
        throw "Query instrumentation TRX not found: '$TrxPath'."
    }

    try {
        [xml] $document = Get-Content -LiteralPath $TrxPath -Raw -ErrorAction Stop
    }
    catch {
        throw "Malformed query instrumentation TRX '$TrxPath': $($_.Exception.Message)"
    }

    if ($null -eq $document.DocumentElement -or $document.DocumentElement.LocalName -cne 'TestRun') {
        throw "Malformed query instrumentation TRX '$TrxPath': root element must be TestRun."
    }

    $countersNodes = @($document.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="ResultSummary"]/*[local-name()="Counters"]'))
    if ($countersNodes.Count -ne 1) {
        throw "Malformed query instrumentation TRX '$TrxPath': expected one Counters element, found $($countersNodes.Count)."
    }

    $counters = $countersNodes[0]
    $parsed = @{}
    foreach ($attributeName in @('total', 'passed', 'failed', 'notExecuted')) {
        $rawValue = [string] $counters.GetAttribute($attributeName)
        if ($rawValue -notmatch '^\d+$') {
            throw "Malformed query instrumentation TRX '$TrxPath': invalid '$attributeName' counter '$rawValue'."
        }
        $parsed[$attributeName] = [int]::Parse($rawValue, [Globalization.CultureInfo]::InvariantCulture)
    }

    $notExecutedOutcomes = @(
        $document.SelectNodes('/*[local-name()="TestRun"]/*[local-name()="Results"]/*[local-name()="UnitTestResult"]') |
            Where-Object { $_.GetAttribute('outcome') -ieq 'NotExecuted' }
    ).Count

    if ($parsed['failed'] -ne 0) {
        throw "Query instrumentation TRX reported $($parsed['failed']) failed test(s)."
    }
    if ($parsed['notExecuted'] -ne 0 -or $notExecutedOutcomes -ne 0) {
        throw "Query instrumentation TRX reported skipped test(s) (notExecuted=$($parsed['notExecuted']), NotExecuted outcomes=$notExecutedOutcomes)."
    }
    if ($parsed['total'] -ne $parsed['passed']) {
        throw "Query instrumentation TRX total ($($parsed['total'])) does not equal passed ($($parsed['passed']))."
    }
    if ($parsed['passed'] -lt 23) {
        throw "Query instrumentation TRX passed count ($($parsed['passed'])) is below the required 23."
    }

    return [pscustomobject]@{
        Total = $parsed['total']
        Passed = $parsed['passed']
        Failed = $parsed['failed']
        NotExecuted = $parsed['notExecuted']
    }
}

function Invoke-QueryInstrumentationTests {
    param(
        [Parameter(Mandatory)][string] $RepositoryRoot,
        [Parameter(Mandatory)][ValidateSet('Windows', 'Linux')][string] $Platform
    )

    $resolvedRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path.TrimEnd('\', '/')
    Push-Location -LiteralPath $resolvedRoot
    try {
        $testProject = 'MFTLib.Tests/MFTLib.Tests.csproj'
        if ($Platform -ceq 'Windows') {
            $properties = @('-p:QueryTestInstrumentation=true', '-p:Platform=x64', '-p:Configuration=Release')
            $reportDirectory = 'MFTLib.Tests/coverage-report'
        }
        else {
            $properties = @('-p:QueryTestInstrumentation=true', '-p:Configuration=Debug', '-p:MFTLibNativeLinuxFlavor=Coverage')
            $reportDirectory = 'coverage-report'
        }

        $trxPath = Join-Path $resolvedRoot (Join-Path $reportDirectory 'query-instrumentation.trx')
        if (Test-Path -LiteralPath $trxPath) {
            Remove-Item -LiteralPath $trxPath -Force
        }

        Assert-QueryInstrumentationNativeOutputs -RepositoryRoot $resolvedRoot -Platform $Platform
        Invoke-QueryInstrumentationCommand 'dotnet' (@('restore', $testProject, '--locked-mode') + $properties)
        Invoke-QueryInstrumentationCommand 'dotnet' (
            @('test', $testProject, '--no-restore') + $properties + @(
                '-p:CollectCoverage=false',
                '--filter', 'TestCategory=QueryInstrumentation',
                '--environment', 'MFTLIB_EXPECT_QUERY_TESTS=1',
                '--results-directory', $reportDirectory,
                '--logger', 'trx;LogFileName=query-instrumentation.trx'
            )
        )

        Assert-QueryInstrumentationNativeOutputs -RepositoryRoot $resolvedRoot -Platform $Platform -VerifyCopies
        $counts = Assert-QueryInstrumentationTrx -TrxPath $trxPath
        Write-Host "Query instrumentation tests passed ($Platform): $($counts.Passed)/$($counts.Total) passed, 0 failed, 0 skipped." -ForegroundColor Green
        return $counts
    }
    finally {
        Pop-Location
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
if ([string]::IsNullOrWhiteSpace($Platform)) {
    throw 'Specify -Platform Windows or -Platform Linux.'
}
$selectedRoot = if ($RepositoryRoot) {
    $RepositoryRoot
} elseif ($env:GITHUB_WORKSPACE) {
    [string] $env:GITHUB_WORKSPACE
} else {
    Split-Path -Parent $PSScriptRoot
}
$null = Invoke-QueryInstrumentationTests -RepositoryRoot $selectedRoot -Platform $Platform
exit 0
