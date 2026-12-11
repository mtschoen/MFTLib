$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path -Parent $PSScriptRoot
$temporaryDirectory = Join-Path $sourceRoot ('.aislop/preflight/tests-' + [guid]::NewGuid().ToString('N'))
$repository = Join-Path $temporaryDirectory 'repository with spaces'
$checkout = Join-Path $temporaryDirectory 'scanner with spaces'
$gate = Join-Path $repository 'scripts/ci-aislop.ps1'
$pin = Join-Path $repository '.aislop/fork-commit'
$cli = Join-Path $checkout 'dist/cli.js'
$gitExecutable = @(Get-Command git -CommandType Application)[0].Source
$nodeExecutable = @(Get-Command node -CommandType Application)[0].Source
$savedPath = $env:PATH
$savedCheckout = $env:AISLOP_HOME
$savedExitCode = $global:LASTEXITCODE
$originalLocation = (Get-Location).Path
$failures = [Collections.Generic.List[string]]::new()
$checks = 0

function Assert-True([bool] $Condition, [string] $Label) {
    $script:checks++
    if (-not $Condition) { $script:failures.Add($Label) }
}

function Invoke-FixtureGit {
    & $script:gitExecutable -C $script:checkout -c user.name=Fixture -c user.email=fixture@example.invalid `
        -c commit.gpgsign=false -c core.hooksPath=disabled-hooks @args
    if ($LASTEXITCODE -ne 0) { throw "Fixture git failed: $args" }
}

function Invoke-Gate {
    param([string] $ReportPath = '', [switch] $EntryPoint, [switch] $SkipSlowLintEngines, [switch] $SkipInspectCode)
    $messages = [Collections.Generic.List[string]]::new()
    $exitCode = 0
    $errorMessage = ''
    try {
        if ($EntryPoint) {
            $parameters = @('-NoProfile', '-File', $script:gate)
            if ($ReportPath) { $parameters += @('-ReportPath', $ReportPath) }
            if ($SkipSlowLintEngines) { $parameters += '-SkipSlowLintEngines' }
            if ($SkipInspectCode) { $parameters += '-SkipInspectCode' }
            & (Join-Path $PSHOME 'pwsh.exe') @parameters |
                ForEach-Object { $messages.Add([string] $_) }
            $exitCode = $LASTEXITCODE
        } else {
            & {
                Invoke-AislopGate -RepositoryRoot $script:repository -ReportPath $ReportPath -SkipSlowLintEngines:$SkipSlowLintEngines -SkipInspectCode:$SkipInspectCode
            } 6>&1 | ForEach-Object {
                if ($_ -is [Management.Automation.InformationRecord]) {
                    $messages.Add($_.ToString())
                } else {
                    $exitCode = [int] $_
                }
            }
        }
    } catch {
        $errorMessage = $_.Exception.Message
        $exitCode = 1
    }
    [pscustomobject]@{
        Output = $messages -join [Environment]::NewLine
        Error = $errorMessage
        ExitCode = $exitCode
    }
}

$savedFixture = $env:MFTLIB_AISLOP_FIXTURE
$savedNativePreference = $PSNativeCommandUseErrorActionPreference
$PSNativeCommandUseErrorActionPreference = $false
$savedScan = $null
$fixtureState = Join-Path $temporaryDirectory 'scanner-state.json'

function Set-FixtureState {
    param([string] $Report, [int] $ExitCode = 0, [int] $VersionExit = 0)
    @{
        report = $Report
        exitCode = $ExitCode
        versionExit = $VersionExit
        repository = $script:repository
    } | ConvertTo-Json | Set-Content -LiteralPath $script:fixtureState -Encoding utf8
}

try {
    New-Item -ItemType Directory -Force -Path (Split-Path $gate), (Split-Path $pin), (Split-Path $cli) | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot/ci-aislop.ps1" -Destination $gate
    Set-Content -LiteralPath $cli -Encoding utf8 -Value @'
const fs = require('node:fs');
const path = require('node:path');
const state = JSON.parse(fs.readFileSync(process.env.MFTLIB_AISLOP_FIXTURE, 'utf8'));
if (process.argv[2] === '--version') {
    console.log('fixture-scanner-1.0');
    process.exitCode = state.versionExit;
} else if (['ci . --json', 'ci . --json --skip-engine lint.csharp.jb,lint.cpp.jb', 'ci . --json --skip-engine lint.csharp.jb,lint.cpp.jb,lint.csharp.roslynator'].includes(process.argv.slice(2).join(' '))) {
    if (path.resolve(process.cwd()) !== path.resolve(state.repository)) {
        throw new Error('Scanner must run in the target repository');
    }
    process.stdout.write(state.report);
    process.exitCode = state.exitCode;
} else {
    throw new Error('Unexpected scanner arguments');
}
'@
    Invoke-FixtureGit init --quiet
    Set-Content -LiteralPath (Join-Path $checkout 'source.txt') -Value 'fixture source'
    Set-Content -LiteralPath (Join-Path $checkout '.gitignore') -Value '/dist/'
    Invoke-FixtureGit add source.txt .gitignore
    Invoke-FixtureGit commit --quiet -m 'Fixture scanner'
    $expectedCommit = Invoke-FixtureGit rev-parse HEAD
    Set-Content -LiteralPath $pin -Value $expectedCommit

    $env:AISLOP_HOME = $checkout
    $env:MFTLIB_AISLOP_FIXTURE = $fixtureState
    $env:PATH = @((Split-Path $gitExecutable), (Split-Path $nodeExecutable)) -join [IO.Path]::PathSeparator
    Assert-True ($null -eq (Get-Command aislop -ErrorAction SilentlyContinue)) 'aislop must be unavailable'
    . $gate
    $savedScan = (Get-Item Function:Invoke-AislopScan).ScriptBlock
    Set-Item Function:Invoke-AislopScan {
        param([string] $Cli, [string] $RepositoryRoot, [string] $ReportPath, [string[]] $SkipEngine = @())
        $script:recordedSkipEngine = $SkipEngine
        Assert-True ($Cli -eq $script:cli) 'Gate selects the validated built CLI'
        Assert-True ($RepositoryRoot -eq $script:repository) 'Gate selects its own repository'
        $state = Get-Content -LiteralPath $script:fixtureState -Raw | ConvertFrom-Json
        [IO.File]::WriteAllText($ReportPath, [string] $state.report)
        return [int] $state.exitCode
    }
    $goodReport = '{"score":100,"summary":{"files":12},"diagnostics":[]}'
    Set-FixtureState $goodReport
    $result = Invoke-Gate -EntryPoint
    Assert-True ($result.ExitCode -eq 0 -and -not $result.Error) 'Executable gate succeeds without a global aislop launcher'
    Assert-True ($result.Output.Contains('fixture-scanner-1.0')) 'Version comes from selected checkout'
    Assert-True ($result.Output.Contains($expectedCommit)) 'Provenance includes required commit'
    $report = Join-Path $repository '.aislop/preflight/report.json'
    Assert-True ([IO.File]::ReadAllText($report).TrimEnd([char[]] "`r`n") -ceq $goodReport) 'Default report preserves scanner JSON'
    Assert-True ($script:recordedSkipEngine.Count -eq 0 -and -not $result.Output.Contains('skipped by request') -and -not $result.Output.Contains('skipped by tier')) 'Default gate skips no engine'

    # Pull-request tier skips JetBrains InspectCode only while keeping Roslynator active (issue 1439).
    $inspectCodeEngines = @('lint.csharp.jb', 'lint.cpp.jb')
    $result = Invoke-Gate -SkipInspectCode
    Assert-True ($result.ExitCode -eq 0 -and -not $result.Error) 'Gate with the InspectCode tier switch succeeds'
    Assert-True (($script:recordedSkipEngine -join ',') -ceq ($inspectCodeEngines -join ',')) 'Tier switch skips only the JetBrains InspectCode passes'
    Assert-True (-not ($script:recordedSkipEngine -contains 'lint.csharp.roslynator')) 'Tier switch keeps Roslynator active'
    Assert-True ($result.Output.Contains('aislop engines skipped by tier: lint.csharp.jb, lint.cpp.jb') -and -not $result.Output.Contains('skipped by request')) 'Tier switch is announced by tier only'
    $result = Invoke-Gate -EntryPoint -SkipInspectCode
    Assert-True ($result.ExitCode -eq 0 -and $result.Output.Contains('aislop engines skipped by tier: lint.csharp.jb, lint.cpp.jb')) 'Executable gate accepts the InspectCode tier switch'

    # Docs-only and pin-only pull requests set both switches; -SkipSlowLintEngines takes precedence with one de-duplicated list.
    $skipEngines = @('lint.csharp.jb', 'lint.cpp.jb', 'lint.csharp.roslynator')
    $result = Invoke-Gate -SkipSlowLintEngines
    Assert-True ($result.ExitCode -eq 0 -and -not $result.Error) 'Gate with the skip switch succeeds'
    Assert-True (($script:recordedSkipEngine -join ',') -ceq ($skipEngines -join ',')) 'Skip switch names exactly the JetBrains and Roslynator passes'
    Assert-True ($result.Output.Contains('aislop engines skipped by request: lint.csharp.jb, lint.cpp.jb, lint.csharp.roslynator')) 'Skip switch is announced'
    $result = Invoke-Gate -SkipSlowLintEngines -SkipInspectCode
    Assert-True ($result.ExitCode -eq 0 -and -not $result.Error) 'Gate with both switches succeeds'
    Assert-True (($script:recordedSkipEngine -join ',') -ceq ($skipEngines -join ',')) 'Docs-only skip takes precedence over tier switch with no duplicates'
    Assert-True ($result.Output.Contains('aislop engines skipped by request: lint.csharp.jb, lint.cpp.jb, lint.csharp.roslynator') -and -not $result.Output.Contains('skipped by tier')) 'Combined switches announce skipped by request only'
    $result = Invoke-Gate -EntryPoint -SkipSlowLintEngines
    Assert-True ($result.ExitCode -eq 0 -and $result.Output.Contains('skipped by request')) 'Executable gate accepts the skip switch'
    $result = Invoke-Gate
    Assert-True ($script:recordedSkipEngine.Count -eq 0) 'A later gate without switches skips nothing'

    Assert-True ((Get-AislopScanArguments -Cli 'C:\a b\cli.js') -ceq '"C:\a b\cli.js" ci . --json') 'Scan arguments carry no skip option by default'
    $tierArgs = Get-AislopScanArguments -Cli 'cli.js' -SkipEngine $inspectCodeEngines
    Assert-True ($tierArgs -ceq '"cli.js" ci . --json --skip-engine lint.csharp.jb,lint.cpp.jb' -and -not $tierArgs.Contains('lint.csharp.roslynator')) 'Tier scan arguments skip InspectCode only and keep Roslynator'
    Assert-True ((Get-AislopScanArguments -Cli 'cli.js' -SkipEngine $skipEngines) -ceq '"cli.js" ci . --json --skip-engine lint.csharp.jb,lint.cpp.jb,lint.csharp.roslynator') 'Scan arguments carry one comma-separated skip option'

    $explicitReport = Join-Path $temporaryDirectory 'runner temp/aislop-report.json'
    $result = Invoke-Gate -ReportPath $explicitReport
    Assert-True ($result.ExitCode -eq 0 -and -not $result.Error) 'Explicit report path and selected checkout succeed'
    Assert-True ((Get-Content -LiteralPath $explicitReport -Raw) -ceq $goodReport) 'Explicit report is preserved'
    $result = Invoke-Gate -ReportPath 'relative reports/report.json'
    Assert-True ($result.ExitCode -eq 0 -and -not $result.Error) 'Relative report succeeds'
    Assert-True (Test-Path -LiteralPath (Join-Path $repository 'relative reports/report.json')) 'Relative report is repository-relative'

    foreach ($invalidPin in @(('a' * 39), ('A' * 40), ('g' * 40), "$expectedCommit`nextra")) {
        Set-Content -LiteralPath $pin -Value $invalidPin
        $result = Invoke-Gate
        Assert-True ($result.ExitCode -ne 0 -and $result.Error.Contains('lowercase 40-character')) 'Malformed pin fails before launch'
    }
    Set-Content -LiteralPath $pin -Value $expectedCommit

    $sourceMarker = Join-Path $checkout 'source.txt'
    Set-Content -LiteralPath $sourceMarker -Value 'dirty source'
    $result = Invoke-Gate
    Assert-True ($result.ExitCode -ne 0 -and $result.Error.Contains('modified tracked files')) 'Tracked dirt is rejected'
    Set-Content -LiteralPath $sourceMarker -Value 'fixture source'

    $savedCli = Join-Path $temporaryDirectory 'saved-cli.js'
    Move-Item -LiteralPath $cli -Destination $savedCli
    $result = Invoke-Gate
    Assert-True ($result.ExitCode -ne 0 -and $result.Error.Contains('not built')) 'Missing generated CLI is rejected'
    Move-Item -LiteralPath $savedCli -Destination $cli

    Set-FixtureState $goodReport -VersionExit 9
    $result = Invoke-Gate
    Assert-True ($result.ExitCode -ne 0 -and $result.Error.Contains('could not report its version')) 'Version command failure is rejected'

    $reportCases = @(
        @{ Name = 'empty'; Text = ''; Error = 'empty'; Status = 1 },
        @{ Name = 'malformed'; Text = '{bad'; Error = 'invalid JSON'; Status = 1 },
        @{ Name = 'null'; Text = 'null'; Error = 'null JSON'; Status = 1 },
        @{ Name = 'missing count'; Text = '{}'; Error = 'only scanned 0 files'; Status = 1 },
        @{ Name = 'nine'; Text = '{"score":100,"summary":{"files":9}}'; Error = 'only scanned 9 files'; Status = 1 },
        @{ Name = 'ten'; Text = '{"score":100,"summary":{"files":10}}'; Error = ''; Status = 0 }
    )
    foreach ($case in $reportCases) {
        Set-FixtureState $case.Text
        $result = Invoke-Gate -ReportPath $explicitReport
        Assert-True ($result.ExitCode -eq $case.Status -and $result.Error.Contains($case.Error)) $case.Name
        $raw = [IO.File]::ReadAllText($explicitReport)
        Assert-True ($raw -ceq $case.Text) "$($case.Name) raw stdout retained"
        Assert-True ((Get-Location).Path -eq $originalLocation) "$($case.Name) restores caller location"
    }

    $scoringReport = @{
        score = 90
        summary = @{ files = 12 }
        diagnostics = @(
            @{ engine = 'lint'; severity = 'warning'; rule = 'scored-rule'; filePath = 'File.cs'; line = 7; message = 'scored-message'; scoreImpact = @{ multiplier = 1 } },
            @{ engine = 'lint'; severity = 'warning'; rule = 'zero-rule'; filePath = 'Other.cs'; line = 8; message = 'hidden-zero'; scoreImpact = @{ multiplier = 0 } },
            @{ engine = 'lint'; severity = 'warning'; rule = 'absent-rule'; filePath = 'Other.cs'; line = 9; message = 'hidden-absent' }
        )
    } | ConvertTo-Json -Depth 6 -Compress
    Set-FixtureState $scoringReport -ExitCode 23
    $result = Invoke-Gate -EntryPoint -ReportPath $explicitReport
    Assert-True ($result.ExitCode -eq 23) 'Executable gate preserves scanner failure status'
    foreach ($text in @('::group::', '[lint/warning] scored-rule', 'File.cs:7', 'scored-message', '2 report-only findings not shown', '::endgroup::')) {
        Assert-True ($result.Output.Contains($text)) "Failure output contains $text"
    }
    foreach ($text in @('zero-rule', 'hidden-zero', 'absent-rule', 'hidden-absent')) {
        Assert-True (-not $result.Output.Contains($text)) "Failure output filters $text"
    }
    Assert-True ([IO.File]::ReadAllText($explicitReport).TrimEnd([char[]] "`r`n") -ceq $scoringReport) 'Failed scan preserves full report including filtered findings'

    foreach ($diagnostics in @('[]', '[{"message":"hidden-only","scoreImpact":{"multiplier":0}}]')) {
        Set-FixtureState "{`"score`":90,`"summary`":{`"files`":12},`"diagnostics`":$diagnostics}" -ExitCode 7
        $result = Invoke-Gate
        Assert-True ($result.ExitCode -eq 7) 'No scoring findings does not erase scanner failure'
        Assert-True ($result.Output.Contains('no score-affecting findings were reported')) 'No scoring findings has an explicit explanation'
        Assert-True (-not $result.Output.Contains('hidden-only')) 'Report-only message stays out of console output'
    }
    Set-FixtureState $goodReport

    Set-Content -LiteralPath (Join-Path $repository '.aislop/config.yml') -Value "scoring:`n  failBelow: 100"
    $missingToolsReport = @{
        score = 100
        summary = @{ files = 12 }
        diagnostics = @()
        engines = [ordered]@{
            format = @{ missingTools = @('clang-format') }
            lint = @{ missingTools = @('cppcheck', 'clang-format') }
            'ai-slop' = @{
                failed = $true
                failures = @(@{ tool = 'git ls-files'; target = '.'; reason = 'exit 128' })
            }
        }
    } | ConvertTo-Json -Depth 6 -Compress
    Set-FixtureState $missingToolsReport -ExitCode 1
    $result = Invoke-Gate
    $expectedReason = 'aislop gate: exited nonzero at score 100 (failBelow 100); missing tools: clang-format, cppcheck; ' +
        'engine failures: ai-slop git ls-files .: exit 128; failed engines: ai-slop'
    Assert-True ($result.ExitCode -eq 1) 'Missing tools at a perfect score keep the scanner failure status'
    Assert-True ($result.Output.Contains('aislop missing tools: clang-format, cppcheck')) 'Missing tools are listed once each across engines'
    Assert-True ($result.Output.Contains('aislop engine failures: ai-slop git ls-files .: exit 128')) 'Engine failures are listed'
    Assert-True ($result.Output.Contains($expectedReason)) 'Nonzero exit at a passing score prints the explanatory line'

    Set-FixtureState ($missingToolsReport -replace '"score":100', '"score":90') -ExitCode 1
    $result = Invoke-Gate
    Assert-True ($result.ExitCode -eq 1 -and -not $result.Output.Contains('aislop gate: exited nonzero')) 'A score below failBelow prints no explanatory line'
    Assert-True ($result.Output.Contains('aislop missing tools: clang-format, cppcheck')) 'A score below failBelow still lists missing tools'

    Set-FixtureState $goodReport -ExitCode 1
    $result = Invoke-Gate
    Assert-True ($result.Output.Contains('(failBelow 100); no missing tool or engine failure in the report, inspect it')) 'An unexplained nonzero exit says to inspect the report'
    Set-FixtureState $goodReport

    Invoke-FixtureGit commit --quiet --allow-empty -m 'Different scanner commit'
    $actualCommit = Invoke-FixtureGit rev-parse HEAD
    $result = Invoke-Gate
    Assert-True ($result.ExitCode -ne 0 -and $result.Error.Contains($expectedCommit) -and $result.Error.Contains($actualCommit)) `
        "Different commit must be refused naming both commits: $($result.Error)"
    Assert-True ($result.Error.Contains('Refusing a different scanner')) 'Mismatch must fail at checkout identity validation'
}
finally {
    if ($null -ne $savedScan) { Set-Item Function:Invoke-AislopScan $savedScan }
    $env:MFTLIB_AISLOP_FIXTURE = $savedFixture
    $PSNativeCommandUseErrorActionPreference = $savedNativePreference
    $env:PATH = $savedPath
    $env:AISLOP_HOME = $savedCheckout
    $global:LASTEXITCODE = $savedExitCode
    Set-Location $originalLocation
    if (Test-Path -LiteralPath $temporaryDirectory) {
        Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
    }
}

$savedClock = (Get-Item Function:Get-AislopUtcNow).ScriptBlock
try {
    function Get-AislopUtcNow { $script:clockState.Now }
    function Start-Sleep {
        param([int] $Seconds)
        Assert-True ($Seconds -eq 5) 'Poll interval remains five seconds'
        $script:clockState.Now = $script:clockState.Now.AddSeconds($Seconds)
    }
    foreach ($case in @(
        @{ Finish = 0; Beats = 0; Status = 0 },
        @{ Finish = 55; Beats = 0; Status = 0 },
        @{ Finish = 65; Beats = 1; Status = 23 },
        @{ Finish = 125; Beats = 2; Status = 7 },
        @{ Finish = 0; Beats = 0; Status = $null }
    )) {
        $start = [datetime] '2026-01-01T00:00:00Z'
        $clockState = @{
            Now = $start
            Finish = $start.AddSeconds($case.Finish)
            HandleRead = $false
            Waited = $false
            Status = $case.Status
        }
        $process = [pscustomobject]@{ State = $clockState }
        $process | Add-Member ScriptProperty Handle {
            $this.State.HandleRead = $true
            return [IntPtr] 1
        }
        $process | Add-Member ScriptProperty HasExited {
            if (-not $this.State.HandleRead) { throw 'Handle was not retained' }
            return $this.State.Now -ge $this.State.Finish
        }
        $process | Add-Member ScriptMethod WaitForExit {
            if ($this.State.Now -lt $this.State.Finish) { throw 'Wait attempted before fake exit' }
            $this.State.Waited = $true
        }
        $process | Add-Member ScriptProperty ExitCode {
            if (-not $this.State.Waited) { throw 'Exit read before final wait' }
            return $this.State.Status
        }
        $observations = [Collections.Generic.List[object]]::new()
        $failure = ''
        try {
            Wait-AislopProcess $process 6>&1 | ForEach-Object { $observations.Add($_) }
        } catch { $failure = $_.Exception.Message }
        if ($null -eq $case.Status) {
            Assert-True ($failure.Contains('without an exit code')) 'Unknown process exit fails closed'
        } else {
            Assert-True (-not $failure) "Wait succeeds for fake finish $($case.Finish)"
            $statuses = @($observations | Where-Object { $_ -is [int] })
            Assert-True ($statuses.Count -eq 1 -and $statuses[0] -eq $case.Status) 'Process exit status preserved'
            $beats = @($observations | Where-Object { $_.ToString().Contains('aislop scan in progress') })
            Assert-True ($beats.Count -eq $case.Beats) 'Heartbeat cadence follows fake elapsed time'
        }
        Assert-True $clockState.Waited 'Final wait drains redirected output before returning'
    }
} finally {
    Set-Item Function:Get-AislopUtcNow $savedClock
    Remove-Item Function:Start-Sleep
}

$workflow = Get-Content -LiteralPath (Join-Path $sourceRoot '.gitea/workflows/aislop.yml') -Raw
$gateStep = [regex]::Match($workflow, '(?ms)^      - name: aislop quality gate\r?\n.*?(?=^      - name:|\z)').Value
Assert-True ($gateStep.Contains('& "$env:GITHUB_WORKSPACE/scripts/ci-aislop.ps1" -ReportPath $report')) 'Workflow delegates to tested gate'
Assert-True ($gateStep.Contains('$env:AISLOP_HOME = (Resolve-Path -LiteralPath $env:AISLOP_FORK_DIRECTORY).Path')) 'Workflow selects prepared fork checkout'
Assert-True ($workflow -notmatch 'USERPROFILE|\$HOME|\.cache[/\\]') 'Workflow uses no home or shared cache directory'
Assert-True ($workflow.Contains('AISLOP_FORK_DIRECTORY=$env:GITHUB_WORKSPACE\.aislop-fork')) 'Fork directory is the gitignored workspace path'
Assert-True ((Get-Content -LiteralPath (Join-Path $sourceRoot '.gitignore')) -contains '.aislop-fork/') 'Fork directory is gitignored so aislop does not scan it'
Assert-True ($gateStep.Contains('$report = Join-Path $env:RUNNER_TEMP ''aislop-report.json''')) 'Workflow retains runner report destination'
Assert-True ($gateStep.Contains('exit $LASTEXITCODE')) 'Workflow propagates shared gate failure'
Assert-True ($gateStep -notmatch 'Start-Process|ConvertFrom-Json|summary\.files|scoreImpact|ci \. --json') 'Workflow owns no duplicate execution or report recipe'
$classifyStep = [regex]::Match($workflow, '(?ms)^      - name: Determine changed files.*?(?=^      - name:|\z)').Value
Assert-True ($classifyStep.Contains('bash scripts/ci-changed-files.sh') -and $classifyStep.Contains('id: changed-files')) 'Workflow reuses the shared changed-file classifier'
Assert-True ($gateStep.Contains("SKIP_SLOW_LINT_ENGINES: `${{ github.event_name == 'pull_request' && steps.changed-files.outputs.skip_build == 'true' }}")) 'Only a docs-only or pin-only pull request sets the skip'
Assert-True ($gateStep.Contains("SKIP_INSPECT_CODE: `${{ github.event_name == 'pull_request' }}")) 'Only pull_request events set the InspectCode tier skip'
$skipInspectLine = [regex]::Match($gateStep, '(?m)^\s*SKIP_INSPECT_CODE:.*$').Value
Assert-True ($skipInspectLine -notmatch 'push|workflow_dispatch') 'InspectCode tier skip never matches push or manual dispatch events'
Assert-True ($gateStep.Contains('-SkipSlowLintEngines:$skipSlowLintEngines')) 'Gate step passes the skip switch through'
Assert-True ($gateStep.Contains('-SkipInspectCode:$skipInspectCode')) 'Gate step passes the InspectCode tier switch through'
Assert-True ($workflow.IndexOf('id: changed-files') -lt $workflow.IndexOf('name: aislop quality gate')) 'Classification runs before the gate'
Assert-True ($gateStep -notmatch '--skip-engine') 'Workflow leaves the scanner option to the tested gate'
$testWorkflow = Get-Content -LiteralPath (Join-Path $sourceRoot '.gitea/workflows/test.yml') -Raw
Assert-True ($testWorkflow.Contains('run: pwsh -NoProfile -File scripts/ci-aislop.tests.ps1')) 'Windows CI retains gate regression tests'

foreach ($failure in $failures) { Write-Host "FAIL: $failure" }
Write-Host "ci-aislop.tests.ps1: $checks checks, $($failures.Count) failures"
if ($failures.Count -gt 0) { exit 1 }
