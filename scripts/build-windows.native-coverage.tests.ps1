# The native coverage caller cases of build-windows.tests.ps1: native-coverage.ps1 through the shared child protocol, its Cobertura report assertion and its runsettings.
# Dot-sourced from build-windows.tests.ps1; it uses that script's Assert-Equal, Assert-True, Assert-Throws and $sourceRoot.
. "$PSScriptRoot/coverage-child.ps1"
$callerRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib coverage caller ' + [guid]::NewGuid().ToString('N'))
$savedEvents = Get-Variable WindowsCallerEvents -Scope Global -ErrorAction SilentlyContinue | Select-Object Name, Value
$savedBuildExit = Get-Variable WindowsCallerBuildExit -Scope Global -ErrorAction SilentlyContinue | Select-Object Name, Value
$callerExitCode = $global:LASTEXITCODE
try {
    New-Item -ItemType Directory -Path (Join-Path $callerRoot 'scripts') -Force | Out-Null
    @'
param([string] $Configuration, [switch] $NoRestore)
$global:WindowsCallerEvents.Add([pscustomobject]@{
    Tool = 'build'; Arguments = @($Configuration, [bool]$NoRestore)
})
if ($global:WindowsCallerBuildExit -eq 0) {
    $outputDirectory = Join-Path (Split-Path $PSScriptRoot) 'MFTLib.Tests/bin/x64/Debug/net10.0'
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    foreach ($name in @('MFTLibNative.dll', 'MFTLibNative.pdb')) {
        Set-Content -LiteralPath (Join-Path $outputDirectory $name) -Value 'fixture'
    }
}
exit $global:WindowsCallerBuildExit
'@ | Set-Content -LiteralPath (Join-Path $callerRoot 'scripts/build-windows.ps1')

    $fixtureScripts = Join-Path $callerRoot 'scripts'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'native-coverage.ps1') -Destination $fixtureScripts
    Set-Content -LiteralPath (Join-Path $fixtureScripts 'windows-tools.ps1') -Value @'
function Get-WindowsCodeCoverage { return 'Invoke-FakeNativeCoverageTool' }
'@

    $validXml = '<coverage><packages><package name="MFTLibNative" line-rate="1" branch-rate="1"><classes><class name="c"><lines><line number="1" hits="1" /></lines></class></classes></package></packages></coverage>'
    $cases = @(
        @{ Name = 'native-success'; Xml = $validXml },
        @{ Name = 'native-html'; Xml = $validXml; Html = $true },
        @{ Name = 'native-filter'; Xml = $validXml; Filter = 'TestCategory=Smoke&FullyQualifiedName~DumpParseNativeTests' },
        @{ Name = 'native-named-filter'; Xml = $validXml; Filter = 'TestCategory=Smoke'; Named = $true },
        @{ Name = 'issue-1067-empty-report'; Xml = '<coverage line-rate="0" branch-rate="0"><sources /><packages /></coverage>'; Exit = 1; Error = 'Expected one MFTLibNative package' },
        @{ Name = 'issue-1070-no-covered-lines'; Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0" branch-rate="0"><classes /></package></packages></coverage>'; Exit = 1; Error = 'no covered lines' },
        @{ Name = 'issue-541-build-failure'; BuildExit = 23; Exit = 1; Error = 'Build failed' },
        @{ Name = 'issue-592-stale-evidence'; Stale = $true; Exit = 1; Error = 'Coverage output not found' }
    )
    foreach ($case in $cases) {
        $global:WindowsCallerEvents = [Collections.Generic.List[object]]::new()
        $global:WindowsCallerBuildExit = [int]$case.BuildExit
        & {
            $reportPath = Join-Path $callerRoot 'native-coverage.cobertura.xml'
            $htmlPath = Join-Path $callerRoot 'native-coverage-html'
            foreach ($path in @($reportPath, $htmlPath)) {
                if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
            }
            if ($case.Stale) { Set-Content -LiteralPath $reportPath -Value $validXml }
            function Invoke-FakeNativeCoverageTool {
                $arguments = @($args)
                $global:WindowsCallerEvents.Add([pscustomobject]@{ Tool = 'coverage'; Arguments = $arguments })
                if ($arguments[0] -ceq 'instrument') {
                    Assert-Equal (Test-Path -LiteralPath $arguments[1] -PathType Leaf) $true 'build produced copied DLL before instrument'
                } elseif ($arguments[0] -ceq 'collect') {
                    Assert-Equal (Test-Path -LiteralPath $reportPath) $false "$($case.Name) removed previous evidence"
                    if ($null -ne $case.Xml) { Set-Content -LiteralPath $reportPath -Value $case.Xml }
                } else { throw "Unexpected coverage command: $arguments" }
                $global:LASTEXITCODE = 0
            }
            function dotnet { throw "Unexpected dotnet argument vector: $($args -join '|')" }
            function reportgenerator {
                $arguments = @($args)
                Assert-Equal ($arguments -join '|') (@("-reports:$reportPath", "-targetdir:$htmlPath", '-reporttypes:Html') -join '|') 'global reporter arguments'
                $global:WindowsCallerEvents.Add([pscustomobject]@{ Tool = 'reportgenerator'; Arguments = $arguments })
                New-Item -ItemType Directory -Path $htmlPath -Force | Out-Null
                Set-Content -LiteralPath (Join-Path $htmlPath 'index.html') -Value 'fresh HTML'
                $global:LASTEXITCODE = 0
            }
            $request = @{
                Target = (Join-Path $fixtureScripts 'native-coverage.ps1')
                Arguments = @(if ($case.Html) { '-HtmlReport' }; if ($case.Filter) { '-testfilter'; $case.Filter })
                WorkingDirectory = $callerRoot
                LogPath = (Join-Path $callerRoot 'native-fixture.log')
                DonePath = (Join-Path $callerRoot 'native-fixture.done')
                Environment = @{}
            }
            if ($case.Named) {
                & $request.Target -testfilter $case.Filter *> $request.LogPath
                $actualExit = $LASTEXITCODE
            } else {
                $actualExit = Invoke-CoverageTarget $request
            }
            $text = Get-Content -LiteralPath $request.LogPath -Raw
            Assert-Equal $actualExit ([int]$case.Exit) "$($case.Name) status"
            if ($case.Error) { Assert-Equal $text.Contains($case.Error) $true "$($case.Name) diagnostic" }
            Assert-Equal $text.Contains('=== Native Coverage Results ===') (-not $case.Exit) "$($case.Name) results gate"
            $expectedTools = @('build')
            if (-not $case.BuildExit) { $expectedTools += 'coverage', 'coverage' }
            if ($case.Html) { $expectedTools += 'reportgenerator' }
            Assert-Equal (($global:WindowsCallerEvents | ForEach-Object Tool) -join '|') ($expectedTools -join '|') "$($case.Name) tool sequence"
            if (-not $case.BuildExit -and -not $case.Stale) {
                $collectEvent = @($global:WindowsCallerEvents | Where-Object { $_.Tool -eq 'coverage' -and $_.Arguments[0] -ceq 'collect' })[0]
                if (-not $case.Filter) {
                    $expectedCollect = @(
                        'collect', '--settings', (Join-Path $callerRoot 'native-coverage.runsettings'),
                        '--output', $reportPath, '--output-format', 'cobertura', 'dotnet', 'test',
                        (Join-Path $callerRoot 'MFTLib.Tests/MFTLib.Tests.csproj'), '-p:', 'Platform=x64',
                        '--no-build', '-c', 'Debug', '--blame-hang-timeout', '15m', '--results-directory',
                        (Join-Path $callerRoot 'MFTLib.Tests/coverage-report/native-test-results')
                    )
                    $actualCollect = @($collectEvent.Arguments | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
                    Assert-Equal ($actualCollect -join '|') ($expectedCollect -join '|') "$($case.Name) collection arguments"
                }
                $collectTail = ($collectEvent.Arguments | Select-Object -Last 2) -join '|'
                $expectedTail = if ($case.Filter) { "--filter|$($case.Filter)" } else { "--results-directory|$(Join-Path $callerRoot 'MFTLib.Tests\coverage-report\native-test-results')" }
                Assert-Equal $collectTail $expectedTail "$($case.Name) collected test filter"
            }
        }
    }
}
finally {
    $global:LASTEXITCODE = $callerExitCode
    if ($savedEvents) { Set-Variable WindowsCallerEvents $savedEvents.Value -Scope Global }
    else { Remove-Variable WindowsCallerEvents -Scope Global -ErrorAction SilentlyContinue }
    if ($savedBuildExit) { Set-Variable WindowsCallerBuildExit $savedBuildExit.Value -Scope Global }
    else { Remove-Variable WindowsCallerBuildExit -Scope Global -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $callerRoot -Recurse -Force
}

# The offline assertion over a native Cobertura report: the empty report of issue 1067 must fail it.
$reportAssertionRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib native report ' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $reportAssertionRoot | Out-Null
try {
    & {
        . (Join-Path $PSScriptRoot 'native-coverage.ps1')
        $reportCases = @(
            @{ Name = 'empty report'; Error = 'Expected one MFTLibNative package'
               Xml = '<?xml version="1.0" encoding="utf-8"?><coverage line-rate="0" branch-rate="0" version="1" timestamp="0"><sources /><packages /></coverage>' },
            @{ Name = 'other package only'; Error = 'Expected one MFTLibNative package'
               Xml = '<coverage><packages><package name="Other" line-rate="1" branch-rate="1"><classes><class name="c"><lines><line number="1" hits="2" /></lines></class></classes></package></packages></coverage>' },
            @{ Name = 'package without covered lines'; Error = 'no covered lines'
               Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0" branch-rate="0"><classes><class name="c"><lines><line number="1" hits="0" /></lines></class></classes></package></packages></coverage>' },
            @{ Name = 'package with a covered line'; Covered = 1
               Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0.5" branch-rate="0"><classes><class name="c"><lines><line number="1" hits="0" /><line number="2" hits="3" /></lines></class></classes></package></packages></coverage>' },
            @{ Name = 'method lines beside class lines'; Covered = 1; Lines = 2
               Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0.75" branch-rate="0"><classes><class name="c"><methods><method name="m"><lines><line number="1" hits="1" /><line number="2" hits="1" /></lines></method></methods><lines><line number="1" hits="0" /><line number="2" hits="3" /></lines></class></classes></package></packages></coverage>' }
        )
        foreach ($reportCase in $reportCases) {
            $reportFile = Join-Path $reportAssertionRoot 'report.cobertura.xml'
            Set-Content -LiteralPath $reportFile -Value $reportCase.Xml
            if ($reportCase.Error) {
                Assert-Throws { Assert-NativeCoverageReport $reportFile } $reportCase.Error
            } else {
                $summary = Assert-NativeCoverageReport $reportFile
                Assert-Equal $summary.CoveredLineCount $reportCase.Covered "$($reportCase.Name) covered lines"
                if ($reportCase.Lines) { Assert-Equal $summary.LineCount $reportCase.Lines "$($reportCase.Name) lines" }
            }
        }
    }
} finally {
    Remove-Item -LiteralPath $reportAssertionRoot -Recurse -Force
}

[xml]$nativeRunsettings = Get-Content -LiteralPath (Join-Path $sourceRoot 'native-coverage.runsettings') -Raw
$dynamicInstrumentation = $nativeRunsettings.SelectSingleNode('/RunSettings/DataCollectionRunSettings/DataCollectors/DataCollector/Configuration/CodeCoverage/EnableDynamicNativeInstrumentation')
Assert-True ($null -ne $dynamicInstrumentation) 'native-coverage.runsettings declares EnableDynamicNativeInstrumentation'
Assert-Equal $dynamicInstrumentation.InnerText.Trim().ToLowerInvariant() 'false' 'native-coverage.runsettings disables dynamic native instrumentation'
$includedModulePaths = @(
    $nativeRunsettings.SelectNodes('/RunSettings/DataCollectionRunSettings/DataCollectors/DataCollector/Configuration/CodeCoverage/ModulePaths/Include/ModulePath') |
        ForEach-Object { $_.InnerText.Trim() }
)
Assert-True ($includedModulePaths -contains '.*MFTLibNative\.dll$') 'native-coverage.runsettings includes MFTLibNative.dll'
