# The caller migration cases of test-native-coverage-elevated.ps1: run-coverage.ps1 and native-coverage-elevated.ps1 through the shared child protocol, with a subprocess run of the real run-coverage.ps1.
# Dot-sourced from test-native-coverage-elevated.ps1 inside its fixture try block; it uses that script's Assert-* helpers, New-TestRequest, Invoke-TestScript, Wait-TestProcess, Get-PwshPath and $testDir. It continues with $echoTarget from the target execution cases.
# Task 2: Caller migration and status propagation
. "$PSScriptRoot/run-coverage.ps1"
. "$PSScriptRoot/native-coverage-elevated.ps1" -FunctionsOnly
& {
    $coverageDirectory = Join-Path $testDir 'MFTLib.Tests'
    [IO.Directory]::CreateDirectory($coverageDirectory) | Out-Null
    $coveragePath = Join-Path $coverageDirectory 'coverage.xml'
    Set-Content -LiteralPath $coveragePath -Value '<coverage />'
    $observation = [pscustomobject]@{ Request = $null; ChildExit = 7; NoElevation = $null }
    function Invoke-CoverageChild {
        param([hashtable]$Request, [switch]$NoElevation, [int]$TimeoutSeconds, [int]$HeartbeatSeconds)
        $observation.Request = $Request
        $observation.NoElevation = [bool]$NoElevation
        return $observation.ChildExit
    }
    Assert-Equal (Invoke-ManagedAdminCoverage $testDir 'Release') 7 'failed child despite Cobertura'
    $request = $observation.Request
    Assert-Equal $request.Environment.VSTEST_TESTHOST_SHUTDOWN_TIMEOUT '120000' 'managed child timeout'
    Assert-Equal $observation.NoElevation $false 'managed default requests elevation'
    Assert-Equal $request.WorkingDirectory $testDir 'managed working directory'
    Assert-Equal ($request.Arguments -contains 'TestCategory=RequiresAdmin') $true 'admin filter'
    Assert-Equal ($request.Arguments -contains '-p:CoverletOutputFormat=cobertura') $true 'Cobertura output'
    Assert-Equal ($request.Arguments -contains "-p:MergeWith=$(Join-Path $coverageDirectory 'coverage.json')") $true 'JSON merge'
    $observation.ChildExit = 0
    Assert-Equal (Invoke-ManagedAdminCoverage $testDir 'Release') 0 'managed success'
    Remove-Item -LiteralPath $coveragePath
    Assert-Equal (Invoke-ManagedAdminCoverage $testDir 'Release') 1 'missing Cobertura after successful child'
    $observation.ChildExit = 3
    Assert-Equal (Invoke-NativeCoverage -RepositoryRoot $testDir -TargetScript $echoTarget -NoElevation -ForceNonAdmin) 3 'native status propagation'
    Assert-Equal $observation.Request.Target $echoTarget 'native target selection'
    Assert-Equal $observation.Request.Arguments.Count 0 'native argument vector'
    Assert-Equal $observation.NoElevation $true 'fixture launch stays non-elevated'
}

# Task 2: Subprocess regression of real run-coverage.ps1 body
$managedFixture = Join-Path $testDir 'managed repository'
$fixtureScripts = Join-Path $managedFixture 'scripts'
[IO.Directory]::CreateDirectory($fixtureScripts) | Out-Null
[IO.Directory]::CreateDirectory((Join-Path $managedFixture 'MFTLib.Tests')) | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'run-coverage.ps1') -Destination $fixtureScripts
Set-Content -LiteralPath (Join-Path $fixtureScripts 'build-windows.ps1') -Value 'exit 0'
$sharedFixturePath = Join-Path $fixtureScripts 'coverage-child.ps1'
@'
function Invoke-CoverageChild {
    param([hashtable]$Request)
    $Request | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $Request.WorkingDirectory 'delegated.json')
    [IO.File]::WriteAllText((Join-Path $Request.WorkingDirectory 'MFTLib.Tests/coverage.xml'), '<coverage />')
    return 7
}
'@ | Set-Content -LiteralPath $sharedFixturePath -Encoding utf8
$bootstrap = Join-Path $testDir 'managed bootstrap.ps1'
@'
param([string]$FixtureRoot, [switch]$NonInteractive)
$ErrorActionPreference = 'Stop'
$env:GITHUB_WORKSPACE = $FixtureRoot
Remove-Item Env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT -ErrorAction SilentlyContinue
function dotnet {
    $raw = @($args)
    if ($raw[0] -ne 'test') { throw 'Unexpected dotnet operation' }
    $reconstructed = [System.Collections.Generic.List[string]]::new()
    for ($i = 0; $i -lt $raw.Count; $i++) {
        if ($raw[$i] -in @('-p:', '-p') -and ($i + 1) -lt $raw.Count) {
            $i++
            $reconstructed.Add("-p:$($raw[$i])")
        } else {
            $reconstructed.Add($raw[$i])
        }
    }
    $arguments = $reconstructed.ToArray()
    $arguments | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $FixtureRoot 'dotnet-arguments.json')
    $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT | Set-Content -LiteralPath (Join-Path $FixtureRoot 'dotnet-shutdown-timeout.txt')
    $outputArgument = @($arguments | Where-Object { $_.StartsWith('-p:CoverletOutput=') })
    if ($outputArgument.Count -ne 1) { throw 'Expected one coverlet output argument' }
    $outputPath = $outputArgument[0].Substring('-p:CoverletOutput='.Length)
    if ($arguments -contains '-p:CoverletOutputFormat=json%2Ccobertura') {
        # An extensionless output name makes coverlet write one file per format.
        [IO.File]::WriteAllText("$outputPath.json", '{}')
        [IO.File]::WriteAllText("$outputPath.cobertura.xml", '<coverage />')
    } else {
        [IO.File]::WriteAllText($outputPath, '<coverage />')
    }
    $resultsDirectory = $arguments[[array]::IndexOf($arguments, '--results-directory') + 1]
    [IO.Directory]::CreateDirectory($resultsDirectory) | Out-Null
    [IO.File]::WriteAllText((Join-Path $resultsDirectory 'non-admin.trx'), '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary><Counters total="2" passed="1" failed="0" notExecuted="1" /></ResultSummary></TestRun>')
    $global:LASTEXITCODE = 0
}
function git { 'fixture-sha' }
function reportgenerator {
    $arguments = @($args)
    $targetArgument = @($arguments | Where-Object { $_.StartsWith('-targetdir:') })
    if ($targetArgument.Count -ne 1) { throw 'Expected one report target' }
    $directory = $targetArgument[0].Substring('-targetdir:'.Length)
    [IO.Directory]::CreateDirectory($directory) | Out-Null
    [IO.File]::WriteAllText((Join-Path $directory 'Summary.txt'), 'fixture summary')
    [IO.File]::WriteAllText((Join-Path $FixtureRoot 'report-called'), 'called')
    $global:LASTEXITCODE = 0
}
& (Join-Path $FixtureRoot 'scripts/run-coverage.ps1') -NonInteractive:$NonInteractive
exit $LASTEXITCODE
'@ | Set-Content -LiteralPath $bootstrap -Encoding utf8
$result = Invoke-TestScript $bootstrap @($managedFixture)
Assert-Equal $result.ExitCode 7 'real managed parent rejects failed child with report'
Assert-Equal (Test-Path -LiteralPath (Join-Path $managedFixture 'report-called')) $false 'failed child cannot reach reportgenerator'
Assert-Equal (Test-Path -LiteralPath (Join-Path $managedFixture 'delegated.json')) $true 'shared protocol was exercised'
$interactiveArguments = Get-Content -LiteralPath (Join-Path $managedFixture 'dotnet-arguments.json') -Raw | ConvertFrom-Json
@'
function Invoke-CoverageChild { throw 'Unexpected elevated child' }
'@ | Set-Content -LiteralPath $sharedFixturePath -Encoding utf8
$result = Invoke-TestScript $bootstrap @($managedFixture, '-NonInteractive')
Assert-Equal $result.ExitCode 0 'noninteractive parent success'
Assert-Equal (Test-Path -LiteralPath (Join-Path $managedFixture 'report-called')) $true 'noninteractive reports'
$arguments = Get-Content -LiteralPath (Join-Path $managedFixture 'dotnet-arguments.json') -Raw | ConvertFrom-Json
Assert-Equal ($arguments -contains 'TestCategory!=RequiresAdmin') $true 'noninteractive skips admin tests'
Assert-Equal ($arguments -contains '-p:CoverletOutputFormat=json%2Ccobertura') $true 'noninteractive JSON and Cobertura'
Assert-Equal (Test-Path -LiteralPath (Join-Path $managedFixture 'MFTLib.Tests/coverage.json')) $true 'noninteractive keeps coverage.json'
Assert-Equal (Test-Path -LiteralPath (Join-Path $managedFixture 'MFTLib.Tests/coverage.xml')) $true 'noninteractive Cobertura keeps its name'
Assert-Equal (Get-Content -LiteralPath (Join-Path $managedFixture 'dotnet-shutdown-timeout.txt') -Raw).Trim() '120000' 'noninteractive test host shutdown timeout'
$sharedArgumentCount = $interactiveArguments.Count - 2
Assert-Equal ($arguments[0..($sharedArgumentCount - 1)] | ConvertTo-Json -Compress) ($interactiveArguments[0..($sharedArgumentCount - 1)] | ConvertTo-Json -Compress) 'shared non-admin arguments'
Assert-Equal ($interactiveArguments -contains '-p:CoverletOutputFormat=json') $true 'interactive JSON output'
Assert-Equal ($interactiveArguments -contains 'console;verbosity=normal') $false 'interactive console logger remains unchanged'
