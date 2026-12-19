<#
.SYNOPSIS
Restores, builds and runs the instrumented query-test companion suite and validates its TRX counters and native copies.
.PARAMETER RepositoryRoot
Repository checkout root; defaults to GITHUB_WORKSPACE when set, otherwise the parent of scripts/.
#>
[CmdletBinding()]
param(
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
        [string] $SmokeArtifactsDirectory = $env:MFTLibSmokeArtifactsDirectory,
        [switch] $VerifyCopies
    )

    $queryTestsRoot = if ([string]::IsNullOrWhiteSpace($SmokeArtifactsDirectory)) {
        Join-Path $RepositoryRoot 'artifacts/query-tests'
    } else {
        Join-Path ([IO.Path]::GetFullPath($SmokeArtifactsDirectory, $RepositoryRoot)) 'query-tests'
    }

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

function Assert-QueryInstrumentationTrx {
    param([Parameter(Mandatory)][string] $TrxPath)

    $validator = Join-Path (Split-Path -Parent $PSScriptRoot) 'tools/query_instrumentation_trx.py'
    $output = @(& python $validator $TrxPath 2>&1)
    if ($LASTEXITCODE -ne 0) {
        throw ($output -join [Environment]::NewLine)
    }
    return $output[0] | ConvertFrom-Json
}

function Invoke-QueryInstrumentationTests {
    param(
        [Parameter(Mandatory)][string] $RepositoryRoot
    )

    $resolvedRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path.TrimEnd('\', '/')
    Push-Location -LiteralPath $resolvedRoot
    try {
        $testProject = 'MFTLib.Tests/MFTLib.Tests.csproj'
        $properties = @('-p:QueryTestInstrumentation=true', '-p:Platform=x64', '-p:Configuration=Release')
        $reportDirectory = 'MFTLib.Tests/coverage-report'

        $trxPath = Join-Path $resolvedRoot (Join-Path $reportDirectory 'query-instrumentation.trx')
        if (Test-Path -LiteralPath $trxPath) {
            Remove-Item -LiteralPath $trxPath -Force
        }

        Assert-QueryInstrumentationNativeOutputs -RepositoryRoot $resolvedRoot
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

        Assert-QueryInstrumentationNativeOutputs -RepositoryRoot $resolvedRoot -VerifyCopies
        $counts = Assert-QueryInstrumentationTrx -TrxPath $trxPath
        Write-Host "Query instrumentation tests passed: $($counts.Passed)/$($counts.Total) passed, 0 failed, 0 skipped." -ForegroundColor Green
        return $counts
    }
    finally {
        Pop-Location
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
$selectedRoot = if ($RepositoryRoot) {
    $RepositoryRoot
} elseif ($env:GITHUB_WORKSPACE) {
    [string] $env:GITHUB_WORKSPACE
} else {
    Split-Path -Parent $PSScriptRoot
}
$null = Invoke-QueryInstrumentationTests -RepositoryRoot $selectedRoot
exit 0
