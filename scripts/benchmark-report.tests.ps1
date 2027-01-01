$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/benchmark-report-refresh.ps1"
. "$PSScriptRoot/test-assertions.ps1"

# Report every failing check in one run.
Enable-AssertionCollection

# A clock that only moves when the injected Sleep seam is called, so no test waits or reads real time.
function New-FakeClock {
    $clock = @{ Now = [DateTime]::new(2026, 11, 27, 4, 0, 0, [DateTimeKind]::Utc) }
    [pscustomobject]@{
        State = $clock
        GetNow = { $clock.Now }.GetNewClosure()
        Sleep = { param($Seconds) $clock.Now = $clock.Now.AddSeconds($Seconds) }.GetNewClosure()
    }
}
# Replays the samples in order, then repeats the last one. Each sample is (cpu, disk busy).
function New-FakeReader([object[]] $Samples) {
    $state = @{ Index = 0 }
    {
        $position = [Math]::Min($state.Index, $Samples.Count - 1)
        $state.Index++
        [pscustomobject]@{ CpuPercent = [double] $Samples[$position][0]; DiskBusyPercent = [double] $Samples[$position][1] }
    }.GetNewClosure()
}
function Invoke-Gate([object[]] $Samples, [int] $TimeoutMinutes = 30, [int] $QuietSeconds = 60, [int] $SampleIntervalSeconds = 5,
    [double] $CpuPercentLimit = 15, [double] $DiskBusyPercentLimit = 10) {
    $clock = New-FakeClock
    Wait-BenchmarkQuietBox -ReadSample (New-FakeReader $Samples) -GetNow $clock.GetNow -Sleep $clock.Sleep `
        -TimeoutMinutes $TimeoutMinutes -QuietSeconds $QuietSeconds -SampleIntervalSeconds $SampleIntervalSeconds `
        -CpuPercentLimit $CpuPercentLimit -DiskBusyPercentLimit $DiskBusyPercentLimit
}

# Quiet gate.
$result = Invoke-Gate @(, @(2, 1))
Assert-Equal $result.Quiet $true 'gate passes on a quiet box'
Assert-Equal $result.WindowComplete $true 'quiet verdict requires a complete window'
Assert-Equal $result.WindowSampleCount 12 'default 60 s window at 5 s interval requires 12 samples'
Assert-Equal $result.SampleCount 12 'quiet window passes on reading 12'
Assert-Equal $result.WaitedSeconds 55 'twelve readings at 5 s span 55 elapsed seconds'
Assert-Equal $result.WindowMeanCpuPercent 2 'quiet CPU window mean is recorded'
Assert-Equal $result.WindowMeanDiskBusyPercent 1 'quiet disk window mean is recorded'

$alternatingSpikes = @(1..13 | ForEach-Object { if ($_ % 2 -eq 1) { , @(26, 16) } else { , @(2, 2) } })
$spikeResult = Invoke-Gate $alternatingSpikes -TimeoutMinutes 1
Assert-Equal $spikeResult.Quiet $true 'issue 1071: alternating spikes with qualifying window mean pass'
Assert-Equal $spikeResult.SampleCount 12 'issue 1071: gate accepts on reading 12 without restarting'
Assert-Equal $spikeResult.WaitedSeconds 55 'issue 1071: alternating spikes do not extend the wait'
Assert-Equal $spikeResult.BusySampleCount 6 'issue 1071: six individually over-limit samples are counted'
Assert-Equal $spikeResult.WindowMeanCpuPercent 14 'issue 1071: trailing CPU mean is 14'
Assert-Equal $spikeResult.WindowMeanDiskBusyPercent 9 'issue 1071: trailing disk mean is 9'
Assert-Equal $spikeResult.PeakCpuPercent 26 'issue 1071: raw CPU peak is retained'
Assert-Equal $spikeResult.PeakDiskBusyPercent 16 'issue 1071: raw disk peak is retained'
Assert-Equal $spikeResult.LastCpuPercent 2 'issue 1071: last CPU reading is reading 12'
Assert-Equal $spikeResult.LastDiskBusyPercent 2 'issue 1071: last disk reading is reading 12'
Assert-Equal (Format-BenchmarkGateSummary -Result $spikeResult -Volume 'D:') `
    'quiet over 60 s window (12 samples) on volume D: after 55 s: window mean CPU 14.0 percent (limit 15.0), window mean disk busy 9.0 percent (limit 10.0); 6 of 12 samples over a limit; peak CPU 26.0 percent, peak disk busy 16.0 percent; last sample CPU 2.0 percent, disk busy 2.0 percent' `
    'issue 1071: quiet summary reports window means, limits, elapsed wait and raw sample observations'
Assert-Equal (Format-BenchmarkGateSummary -Result $spikeResult) `
    'quiet over 60 s window (12 samples) after 55 s: window mean CPU 14.0 percent (limit 15.0), window mean disk busy 9.0 percent (limit 10.0); 6 of 12 samples over a limit; peak CPU 26.0 percent, peak disk busy 16.0 percent; last sample CPU 2.0 percent, disk busy 2.0 percent' `
    'quiet summary omits volume clause when no volume is supplied'

$result = Invoke-Gate @(, @(90, 1)) -TimeoutMinutes 2
Assert-Equal $result.Quiet $false 'gate times out on a CPU-busy box'
Assert-Equal $result.WindowComplete $true 'two-minute timeout has a complete 60 s window'
Assert-Equal $result.SampleCount 25 'timeout samples every interval up to the limit'
Assert-Equal $result.BusySampleCount 25 'every sample busy'
Assert-Equal $result.WindowMeanCpuPercent 90 'busy CPU window mean is recorded'
Assert-Equal $result.WindowMeanDiskBusyPercent 1 'busy disk window mean is recorded'
Assert-Equal $result.PeakCpuPercent 90 'busy peak is recorded'

$busyOneMinute = Invoke-Gate @(, @(90, 1)) -TimeoutMinutes 1
Assert-Equal (Format-BenchmarkGateSummary -Result $busyOneMinute -Volume 'D:') `
    'busy after 60 s on volume D: (60 s window, 12 samples): window mean CPU 90.0 percent (limit 15.0), window mean disk busy 1.0 percent (limit 10.0); 13 of 13 samples over a limit; peak CPU 90.0 percent, peak disk busy 1.0 percent; last sample CPU 90.0 percent, disk busy 1.0 percent' `
    'busy summary reports trailing window means, limits and raw sample observations'

$result = Invoke-Gate @(, @(2, 55)) -TimeoutMinutes 1
Assert-Equal $result.Quiet $false 'disk activity alone keeps the gate closed'
Assert-Equal $result.WindowMeanCpuPercent 2 'CPU mean stays low when only disk is busy'
Assert-Equal $result.WindowMeanDiskBusyPercent 55 'disk window mean exceeds limit'
Assert-Equal $result.LastDiskBusyPercent 55 'last disk reading is recorded'

$result = Invoke-Gate @(, @(15, 10)) -TimeoutMinutes 1
Assert-Equal $result.Quiet $true 'window means exactly at both limits pass'
Assert-Equal $result.SampleCount 12 'window at exact limits passes on reading 12'
Assert-Equal $result.BusySampleCount 0 'samples at exact limits are not counted over limit'
Assert-Equal $result.WindowMeanCpuPercent 15 'CPU mean at exact limit'
Assert-Equal $result.WindowMeanDiskBusyPercent 10 'disk mean at exact limit'

$result = Invoke-Gate @(, @(5.1, 5.1)) -CpuPercentLimit 5.1 -DiskBusyPercentLimit 5.1 -TimeoutMinutes 1
Assert-Equal $result.Quiet $true 'constant readings at fractional limits pass'
Assert-Equal $result.SampleCount 12 'fractional equality passes on the first complete window'

$mixedSamples = @(21, 0.4, 0.4, 0.4, 0.4, 0.4, 29.4, 29.4, 29.4, 29.4, 29.4, 10, 22 | ForEach-Object { , @($_, 2) })
$result = Invoke-Gate $mixedSamples -TimeoutMinutes 1
Assert-Equal $result.Quiet $true 'mixed fractional CPU readings at the window limit pass'
Assert-Equal $result.SampleCount 12 'the qualifying mixed window passes before the over-limit window'

foreach ($order in @(@(8.2, 21.8), @(21.8, 8.2))) {
    $readings = @($order[0]) * 6 + @($order[1]) * 6 + @(30)
    $samples = @($readings | ForEach-Object { , @($_, 2) })
    $result = Invoke-Gate $samples -TimeoutMinutes 1
    Assert-Equal $result.Quiet $true "at-limit window starting with $($order[0]) passes"
    Assert-Equal $result.SampleCount 12 'sample order does not delay acceptance of the first window'
}

$result = Invoke-Gate @(, @(15.04, 10)) -TimeoutMinutes 1
Assert-Equal $result.Quiet $false 'CPU mean above limit before display rounding fails'
$result = Invoke-Gate @(, @(15, 10.04)) -TimeoutMinutes 1
Assert-Equal $result.Quiet $false 'disk mean above limit before display rounding fails'

$slidingResult = Invoke-Gate @(@(100, 2), @(10, 2)) -TimeoutMinutes 1
Assert-Equal $slidingResult.Quiet $true 'sliding window evicts initial spike and passes on reading 13'
Assert-Equal $slidingResult.SampleCount 13 'first 12 average 17.5 CPU, reading 13 slides to mean 10'
Assert-Equal $slidingResult.WaitedSeconds 60 'reading 13 occurs at 60 elapsed seconds'
Assert-Equal $slidingResult.WindowMeanCpuPercent 10 'evicted spike leaves trailing CPU mean at 10'
Assert-Equal $slidingResult.WindowMeanDiskBusyPercent 2 'trailing disk mean is 2'
Assert-Equal $slidingResult.PeakCpuPercent 100 'overall peak retains evicted spike'
Assert-Equal $slidingResult.BusySampleCount 1 'evicted spike still counts in raw busy samples'

$ceilingResult = Invoke-Gate @(, @(2, 1)) -QuietSeconds 62 -SampleIntervalSeconds 5
Assert-Equal $ceilingResult.WindowSampleCount 13 'non-multiple window rounds sample count up via Ceiling'
Assert-Equal $ceilingResult.SampleCount 13 'gate waits for the rounded-up full window'

$incompleteResult = Invoke-Gate @(, @(2, 1)) -TimeoutMinutes 1 -QuietSeconds 120 -SampleIntervalSeconds 5
Assert-Equal $incompleteResult.Quiet $false 'timeout before a full window returns nonquiet'
Assert-Equal $incompleteResult.WindowComplete $false 'partial window is marked incomplete'
Assert-Equal $incompleteResult.SampleCount 13 'one-minute timeout collects 13 readings at 5 s'
Assert-Equal $incompleteResult.WindowSampleCount 24 '120 s window at 5 s requires 24 readings'
Assert-Equal ($null -eq $incompleteResult.WindowMeanCpuPercent) $true 'incomplete window exposes null CPU mean instead of zero or partial mean'
Assert-Equal ($null -eq $incompleteResult.WindowMeanDiskBusyPercent) $true 'incomplete window exposes null disk mean instead of zero or partial mean'
Assert-Equal (Format-BenchmarkGateSummary -Result $incompleteResult -Volume 'D:') `
    'busy after 60 s on volume D: (120 s window incomplete, 13 of 24 samples): 0 of 13 samples over a limit; peak CPU 2.0 percent (limit 15.0), peak disk busy 1.0 percent (limit 10.0); last sample CPU 2.0 percent, disk busy 1.0 percent' `
    'incomplete window summary reports incomplete count rather than zeroes or a qualifying mean'

# Capture.
function New-CaptureFixture([string] $ReferenceBody) {
    $root = Join-Path ([IO.Path]::GetTempPath()) ('benchmark-report-test-' + [guid]::NewGuid().ToString('N'))
    $baselines = Join-Path $root 'baselines'
    New-Item -ItemType Directory -Force -Path $baselines | Out-Null
    [IO.File]::WriteAllText((Join-Path $baselines '2026-11-18-98df2955.txt'), $ReferenceBody)
    [pscustomobject]@{ Root = $root; Baselines = $baselines; Scratch = (Join-Path $root 'scratch') }
}
$allScenarios = @('exact-search', 'substring-search', 'directory-walk-sequential', 'directory-walk-parallel',
    'mft-enumeration-scan', 'mft-enumeration-rows', 'mft-enumeration-exact-name', 'mft-enumeration-substring-name')
$fullReference = ($allScenarios | ForEach-Object { "--- $_ ---`n  Median: 1 ms" }) -join "`n"
function New-FakeBenchmark([string[]] $FailCompare = @(), [string] $FailCommand = '') {
    $calls = [System.Collections.Generic.List[string]]::new()
    $runner = {
        param($Arguments)
        $calls.Add($Arguments -join ' ')
        if ($FailCommand -and $Arguments[0] -eq $FailCommand) { return [pscustomobject]@{ ExitCode = 1; Output = '' } }
        $outIndex = [array]::IndexOf($Arguments, '--out')
        if ($outIndex -ge 0) {
            Set-Content -LiteralPath $Arguments[$outIndex + 1] -Value "section-$($Arguments[0])`n" -NoNewline
        }
        $code = if ($Arguments[0] -eq 'compare' -and $FailCompare -contains $Arguments[3]) { 1 } else { 0 }
        [pscustomobject]@{ ExitCode = $code; Output = "$($Arguments -join ' ')" }
    }.GetNewClosure()
    [pscustomobject]@{ Calls = $calls; Run = $runner }
}
$clock = New-FakeClock
$fixture = New-CaptureFixture $fullReference
$benchmark = New-FakeBenchmark -FailCompare @('substring-search')
$capture = Invoke-BenchmarkReportCapture -BenchmarkPath 'unused' -BaselineDirectory $fixture.Baselines -ScratchDirectory $fixture.Scratch `
    -ShortSha 'abcd1234' -RunBenchmark $benchmark.Run -GetNow $clock.GetNow
$files = @(Get-ChildItem -LiteralPath $fixture.Baselines -File | ForEach-Object { $_.Name })
Assert-Equal ($files -join ',') '2026-11-27-abcd1234.txt' 'exactly one report remains, named by clock date and sha'
Assert-Equal ([IO.File]::ReadAllText($capture.ReportPath)) "section-index`nsection-directory-walk`nsection-mft-enumeration`n" 'sections are combined in recipe order'
$commands = @($benchmark.Calls | Where-Object { -not $_.StartsWith('compare ') })
Assert-Equal $commands.Count 3 'three capture commands'
Assert-Contains $commands[0] 'index --synthetic 1000000 --iterations 5 --out' 'index arguments'
Assert-Contains $commands[1] 'directory-walk --directories 32768 --files-per-directory 1 --iterations 5 --out' 'walk arguments'
Assert-Contains $commands[2] 'mft-enumeration --synthetic 1000000 --iterations 5 --out' 'mft arguments'
Assert-Equal (@($benchmark.Calls | Where-Object { $_.StartsWith('compare ') }).Count) 8 'every recipe scenario is compared'
Assert-Equal (@($capture.Comparison | Where-Object { $_.Scenario -eq 'substring-search' })[0].Status) 'failed' 'a failed compare is reported'
Assert-Equal (@($capture.Comparison | Where-Object { $_.Scenario -eq 'exact-search' })[0].Status) 'pass' 'a passing compare is reported'
Assert-Equal (Format-BenchmarkComparisonSummary -Capture $capture) '7 passed; exceeded the limit: substring-search' 'comparison summary'
Remove-Item -LiteralPath $fixture.Root -Recurse -Force

$fixture = New-CaptureFixture "--- exact-search ---`n  Median: 1 ms"
$benchmark = New-FakeBenchmark
$capture = Invoke-BenchmarkReportCapture -BenchmarkPath 'unused' -BaselineDirectory $fixture.Baselines -ScratchDirectory $fixture.Scratch `
    -ShortSha 'abcd1234' -RunBenchmark $benchmark.Run -GetNow $clock.GetNow
Assert-Equal (@($benchmark.Calls | Where-Object { $_.StartsWith('compare ') }).Count) 1 'a scenario the reference lacks is not compared'
Assert-Contains (Format-BenchmarkComparisonSummary -Capture $capture) 'no reference: substring-search' 'missing reference is named'
Remove-Item -LiteralPath $fixture.Root -Recurse -Force

$fixture = New-CaptureFixture $fullReference
[IO.File]::WriteAllText((Join-Path $fixture.Baselines '2026-11-27-abcd1234.txt'), 'x')
Remove-Item -LiteralPath (Join-Path $fixture.Baselines '2026-11-18-98df2955.txt')
$null = Invoke-BenchmarkReportCapture -BenchmarkPath 'unused' -BaselineDirectory $fixture.Baselines -ScratchDirectory $fixture.Scratch `
    -ShortSha 'abcd1234' -RunBenchmark (New-FakeBenchmark).Run -GetNow $clock.GetNow
Assert-Equal (@(Get-ChildItem -LiteralPath $fixture.Baselines -File).Count) 1 'a report with the same name is replaced in place'
Remove-Item -LiteralPath $fixture.Root -Recurse -Force

$fixture = New-CaptureFixture $fullReference
$threw = $false
try {
    $null = Invoke-BenchmarkReportCapture -BenchmarkPath 'unused' -BaselineDirectory $fixture.Baselines -ScratchDirectory $fixture.Scratch `
        -ShortSha 'abcd1234' -RunBenchmark (New-FakeBenchmark -FailCommand 'directory-walk').Run -GetNow $clock.GetNow
} catch { $threw = $true }
Assert-Equal $threw $true 'a failed benchmark command throws'
Assert-Equal ((Get-ChildItem -LiteralPath $fixture.Baselines -File | ForEach-Object { $_.Name }) -join ',') '2026-11-18-98df2955.txt' 'a failed capture leaves the committed report untouched'
Remove-Item -LiteralPath $fixture.Root -Recurse -Force

# Default process launch from a nested script scope. The workflow dot-sources the capture library inside refresh.ps1, below the
# global scope, and passes no -RunBenchmark, so the closure built inside Invoke-BenchmarkReportCapture must still resolve
# Invoke-BenchmarkProcess. A fresh process runs it so no copy of the library at this file's top level masks a binding failure;
# a trivial batch file stands in for Benchmark.exe.
$fixture = New-CaptureFixture $fullReference
$nestedScript = Join-Path $fixture.Root 'nested-capture.ps1'
Set-Content -LiteralPath $nestedScript -Encoding utf8 -Value @'
param([string] $LibraryPath, [string] $BenchmarkPath, [string] $BaselineDirectory, [string] $ScratchDirectory)
$ErrorActionPreference = 'Stop'
function Invoke-NestedCapture {
    . $LibraryPath
    Invoke-BenchmarkReportCapture -BenchmarkPath $BenchmarkPath -BaselineDirectory $BaselineDirectory `
        -ScratchDirectory $ScratchDirectory -ShortSha 'abcd1234' -GetNow { [DateTime]::new(2026, 11, 27) }
}
$capture = Invoke-NestedCapture
Write-Output "passed=$(@($capture.Comparison | Where-Object { $_.Status -eq 'pass' }).Count) report=$($capture.ReportName)"
'@
$fakeBenchmarkPath = Join-Path $fixture.Root 'fake-benchmark.cmd'
[IO.File]::WriteAllText($fakeBenchmarkPath, (@(
    '@echo off', 'if "%~1"=="compare" exit /b 0', 'set "last="', ':loop', 'if "%~1"=="" goto done',
    'set "last=%~1"', 'shift', 'goto loop', ':done', '>"%last%" echo section', 'exit /b 0') -join "`r`n") + "`r`n")
$nestedOutput = & (Get-Process -Id $PID).Path -NoProfile -File $nestedScript -LibraryPath (Join-Path $PSScriptRoot 'benchmark-report-capture.ps1') `
    -BenchmarkPath $fakeBenchmarkPath -BaselineDirectory $fixture.Baselines -ScratchDirectory $fixture.Scratch 2>&1 | Out-String
Assert-Equal $LASTEXITCODE 0 'the default process launch succeeds from a nested script scope'
Assert-Contains $nestedOutput 'passed=8 report=2026-11-27-abcd1234.txt' 'the default process launch runs every recipe comparison'
Remove-Item -LiteralPath $fixture.Root -Recurse -Force

# Skip decision.
$bot = 'test-report-bot'
function Get-Decision($Head, $Authors) { (Get-BenchmarkRefreshDecision -ReportShortSha '98df2955' -HeadSha $Head -AuthorNames $Authors -BotName $bot).Run }
Assert-Equal (Get-Decision '98df295546f05aa456c2c677d5607fa8e701b324' @()) $false 'skip when the report already measures head'
Assert-Equal (Get-Decision 'ffff000000000000000000000000000000000000' @($bot, $bot)) $false 'skip when only bot commits follow'
Assert-Equal (Get-Decision 'ffff000000000000000000000000000000000000' @($bot, 'Matt Schoen')) $true 'run when a person committed after the report'
Assert-Equal (Get-Decision 'ffff000000000000000000000000000000000000' $null) $true 'run when the measured revision is unknown'
Assert-Equal (Get-Decision 'ffff000000000000000000000000000000000000' @()) $false 'skip when no commit follows the measured revision'
Assert-Equal (Get-Decision 'ffff000000000000000000000000000000000000' @('Test-Report-Bot')) $true 'author comparison is exact'
$refreshAst = [scriptblock]::Create([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'benchmark-report-refresh.ps1'))).Ast
$defaultBot = $refreshAst.ParamBlock.Parameters.Where({ $_.Name.VariablePath.UserPath -eq 'BotName' }).DefaultValue.Value
Assert-Equal $defaultBot 'test-report-bot' 'the refresh command defaults to the publish-report bot'

# Issue helper.
function New-FakeApi($OpenIssues = @(), $Labels = @(), [string] $LabelError) {
    $calls = [System.Collections.Generic.List[string]]::new()
    $bodies = [System.Collections.Generic.List[object]]::new()
    $api = {
        param($Method, $Path, $Body)
        $calls.Add("$Method $Path")
        $bodies.Add($Body)
        if ($Method -eq 'GET') {
            if ($Path.StartsWith('/labels?')) {
                if ($LabelError) { throw $LabelError }
                $entries = $Labels
            } elseif ($Path.StartsWith('/issues?')) {
                $entries = $OpenIssues
            } else {
                throw "Unexpected GET $Path"
            }
            if ($Path -match 'page=(\d+)') {
                $start = ([int] $Matches[1] - 1) * 50
                if ($start -lt $entries.Count) {
                    Write-Output -NoEnumerate @($entries[$start..([Math]::Min($start + 49, $entries.Count - 1))])
                    return
                }
            }
            Write-Output -NoEnumerate @()
            return
        }
        if ($Method -eq 'POST' -and $Path -eq '/issues') { return [pscustomobject]@{ number = 77 } }
        $null
    }.GetNewClosure()
    [pscustomobject]@{ Invoke = $api; Calls = $calls; Bodies = $bodies }
}
$firstPageRequest = 'GET /issues?state=open&type=issues&limit=50&page=1'
$secondPageRequest = 'GET /issues?state=open&type=issues&limit=50&page=2'
$title = 'Benchmark needed when the box is quiet'
$hold = [pscustomobject]@{ id = 57; name = 'queue:wait' }
$caseOnlyLabel = [pscustomobject]@{ id = 1; name = 'Queue:wait' }
$labelPages = @($caseOnlyLabel) + @(2..50 | ForEach-Object { [pscustomobject]@{ id = $_; name = "other:$_" } }) + @($hold)
$api = New-FakeApi -Labels $labelPages
$outcome = Publish-BenchmarkNeededIssue -InvokeApi $api.Invoke -Observation 'peak CPU 80 percent' -Date '2026-11-27' -RunUrl 'https://forge.example/run/1'
Assert-Equal $outcome.Action 'created' 'no open issue creates one'
Assert-Equal ($api.Calls -join '|') "$firstPageRequest|GET /labels?limit=50&page=1|GET /labels?limit=50&page=2|POST /issues" 'look up the hold before the only create'
$created = $api.Bodies[$api.Bodies.Count - 1]
Assert-Equal (ConvertTo-Json -InputObject $created.labels -Compress) '[57]' 'create sends one numeric hold ID as a JSON array'
Assert-Equal $created.title $title 'fixed title'
foreach ($heading in @('## Mechanism', '## Evidence', '## Detection', '## Done when', 'peak CPU 80 percent')) {
    Assert-Contains $created.body $heading "issue body $heading"
}
$labelFailures = @(
    @{ Name = 'missing exact label'; Labels = @($caseOnlyLabel); Expected = 'queue:wait' }
    @{ Name = 'missing ID'; Labels = @([pscustomobject]@{ name = 'queue:wait' }); Expected = 'queue:wait' }
    @{ Name = 'zero ID'; Labels = @([pscustomobject]@{ id = 0; name = 'queue:wait' }); Expected = 'queue:wait' }
    @{ Name = 'string ID'; Labels = @([pscustomobject]@{ id = '57'; name = 'queue:wait' }); Expected = 'queue:wait' }
    @{ Name = 'label read error'; ReadError = 'GET /labels: HTTP 403'; Expected = 'GET /labels: HTTP 403' }
)
foreach ($case in $labelFailures) {
    $api = New-FakeApi -Labels @($case.Labels) -LabelError $case.ReadError
    $message = ''
    try {
        Publish-BenchmarkNeededIssue -InvokeApi $api.Invoke -Observation 'busy' -Date '2026-11-27' | Out-Null
    } catch { $message = $_.Exception.Message }
    Assert-Contains $message $case.Expected "$($case.Name) surfaces an error"
    Assert-Equal ($api.Calls -join '|') "$firstPageRequest|GET /labels?limit=50&page=1" "$($case.Name) makes no issue write"
}
$existing = @([pscustomobject]@{ number = 5; title = 'Benchmark needed when the box is quiet soon' }, [pscustomobject]@{ number = 6; title = $title })
$api = New-FakeApi $existing
$outcome = Publish-BenchmarkNeededIssue -InvokeApi $api.Invoke -Observation 'peak CPU 80 percent' -Date '2026-11-28'
Assert-Equal $outcome.Action 'commented' 'an open issue gets a comment'
Assert-Equal ($outcome.Number -is [array]) $false 'issue 1064: mixed-page publish number is scalar'
Assert-Equal $outcome.Number 6 'the exact-title issue is the one commented'
Assert-Equal ($api.Calls -join '|') "$firstPageRequest|POST /issues/6/comments" 'issue 1064: mixed-page publish requests'
Assert-Equal (@($api.Calls | Where-Object { $_ -eq 'POST /issues' }).Count) 0 'no second issue is opened'
Assert-Contains $api.Bodies[$api.Bodies.Count - 1].body '2026-11-28' 'comment carries the date'
$api = New-FakeApi $existing
$outcome = Close-BenchmarkNeededIssue -InvokeApi $api.Invoke -ReportName '2026-11-28-abcd1234.txt'
Assert-Equal $outcome.Action 'closed' 'issue 1064: mixed-page close action'
Assert-Equal ($outcome.Number -is [array]) $false 'issue 1064: mixed-page close number is scalar'
Assert-Equal $outcome.Number 6 'issue 1064: mixed-page close number'
Assert-Equal ($api.Calls -join '|') "$firstPageRequest|POST /issues/6/comments|PATCH /issues/6" 'issue 1064: mixed-page close requests'
$near = @([pscustomobject]@{ number = 5; title = 'benchmark needed when the box is quiet' })
Assert-Equal (Publish-BenchmarkNeededIssue -InvokeApi (New-FakeApi $near -Labels @($hold)).Invoke -Observation 'x' -Date '2026-11-27').Action 'created' 'a near-miss title is not the marker'
$crowded = @(1..50 | ForEach-Object { [pscustomobject]@{ number = $_; title = "other $_" } }) + @([pscustomobject]@{ number = 90; title = $title })
$api = New-FakeApi $crowded
$outcome = Publish-BenchmarkNeededIssue -InvokeApi $api.Invoke -Observation 'x' -Date '2026-11-27'
Assert-Equal $outcome.Action 'commented' 'issue 1064: later-page publish comments on the open marker'
Assert-Equal ($outcome.Number -is [array]) $false 'issue 1064: later-page publish number is scalar'
Assert-Equal $outcome.Number 90 'the issue is found on a later page'
Assert-Equal ($api.Calls -join '|') "$firstPageRequest|$secondPageRequest|POST /issues/90/comments" 'issue 1064: later-page publish fetches page 2 and comments only on 90'
$api = New-FakeApi $crowded
$outcome = Close-BenchmarkNeededIssue -InvokeApi $api.Invoke -ReportName '2026-11-27-abcd1234.txt'
Assert-Equal $outcome.Action 'closed' 'issue 1064: later-page close closes the open marker'
Assert-Equal ($outcome.Number -is [array]) $false 'issue 1064: later-page close number is scalar'
Assert-Equal $outcome.Number 90 'issue 1064: later-page close number'
Assert-Equal ($api.Calls -join '|') "$firstPageRequest|$secondPageRequest|POST /issues/90/comments|PATCH /issues/90" 'issue 1064: later-page close fetches page 2, comments and closes 90'
$api = New-FakeApi @([pscustomobject]@{ number = 6; title = $title })
$outcome = Close-BenchmarkNeededIssue -InvokeApi $api.Invoke -ReportName '2026-11-27-abcd1234.txt'
Assert-Equal $outcome.Action 'closed' 'a capture closes the open issue'
Assert-Equal $api.Calls[$api.Calls.Count - 1] 'PATCH /issues/6' 'close call'
Assert-Equal $api.Bodies[$api.Bodies.Count - 1].state 'closed' 'close state'
Assert-Contains $api.Bodies[$api.Bodies.Count - 2].body '2026-11-27-abcd1234.txt' 'close comment names the report'
Assert-Equal (@($api.Bodies | Where-Object { $_ -and $_.body -match '(?i)\b(close[sd]?|fix(e[sd])?|resolve[sd]?)\s+#' }).Count) 0 'no close keyword before an issue reference'
$api = New-FakeApi
Assert-Equal (Close-BenchmarkNeededIssue -InvokeApi $api.Invoke -ReportName 'x.txt').Action 'none' 'closing with no open issue does nothing'
Assert-Equal (@($api.Calls | Where-Object { -not $_.StartsWith('GET ') }).Count) 0 'no write when no issue is open'

# Orchestration.
function Invoke-FakeRefresh([bool] $Quiet, [string] $PublishOutcome = 'published') {
    $events = [System.Collections.Generic.List[string]]::new()
    $gate = if ($Quiet) { $spikeResult } else { $busyOneMinute }
    $capture = [pscustomobject]@{ ReportName = '2026-11-27-abcd1234.txt'; ReferenceName = '2026-11-18-98df2955.txt'
        Comparison = @([pscustomobject]@{ Scenario = 'exact-search'; Status = 'pass'; Output = '' }) }
    $waitForQuiet = { $gate }.GetNewClosure()
    $captureStep = { $events.Add('capture'); $capture }.GetNewClosure()
    $publishStep = { param($Message) $events.Add("publish:$Message"); $PublishOutcome }.GetNewClosure()
    $fileIssueStep = { param($Observation) $events.Add("issue:$Observation") }.GetNewClosure()
    $closeIssueStep = { param($ReportName) $events.Add("close:$ReportName") }.GetNewClosure()
    $result = Invoke-BenchmarkRefresh -Volume 'C:' -SourceShortSha 'abcd1234' -InvokeApi (New-FakeApi).Invoke -WaitForQuiet $waitForQuiet `
        -Capture $captureStep -Publish $publishStep -FileIssue $fileIssueStep -CloseIssue $closeIssueStep
    [pscustomobject]@{ Result = $result; Events = @($events) }
}
$expectedBusySummaryOnC = 'busy after 60 s on volume C: (60 s window, 12 samples): window mean CPU 90.0 percent (limit 15.0), window mean disk busy 1.0 percent (limit 10.0); 13 of 13 samples over a limit; peak CPU 90.0 percent, peak disk busy 1.0 percent; last sample CPU 90.0 percent, disk busy 1.0 percent'
$expectedQuietSummaryOnC = 'quiet over 60 s window (12 samples) on volume C: after 55 s: window mean CPU 14.0 percent (limit 15.0), window mean disk busy 9.0 percent (limit 10.0); 6 of 12 samples over a limit; peak CPU 26.0 percent, peak disk busy 16.0 percent; last sample CPU 2.0 percent, disk busy 2.0 percent'
$run = Invoke-FakeRefresh $false
Assert-Equal $run.Result.Outcome 'busy' 'a busy box ends as busy without throwing'
Assert-Equal $run.Result.Summary $expectedBusySummaryOnC 'refresh returns the full busy gate summary'
Assert-Equal $run.Events.Count 1 'a busy box only files the issue'
Assert-Equal $run.Events[0] "issue:$expectedBusySummaryOnC" 'the issue receives the full busy gate summary'
$run = Invoke-FakeRefresh $true
Assert-Equal $run.Result.Outcome 'published' 'a quiet box publishes'
Assert-Equal $run.Result.Summary $expectedQuietSummaryOnC 'refresh returns the full quiet gate summary'
Assert-Equal $run.Events[0] 'capture' 'capture runs first'
Assert-Contains $run.Events[1] "Quiet gate: $expectedQuietSummaryOnC" 'the commit message records the full quiet gate summary'
Assert-Contains $run.Events[1] 'Compare against 2026-11-18-98df2955.txt: 1 passed' 'the commit message records the comparison'
Assert-Equal $run.Events[2] 'close:2026-11-27-abcd1234.txt' 'publication closes the issue'
$run = Invoke-FakeRefresh $true 'main-advanced'
Assert-Equal $run.Events.Count 2 'a lost race publishes nothing and keeps the issue'

# Stop at the quiet wait to inspect only the requests made before it.
$api = New-FakeApi $crowded
$neverStep = { throw 'unexpected step' }
$preflight = @{
    Volume = 'C:'; SourceShortSha = 'abcd1234'
    WaitForQuiet = { $api.Calls.Add('wait'); throw 'reached quiet wait' }.GetNewClosure()
    Capture = $neverStep; Publish = $neverStep; FileIssue = $neverStep; CloseIssue = $neverStep
}
try {
    Invoke-BenchmarkRefresh @preflight -InvokeApi $api.Invoke | Out-Null
} catch { if ($_.Exception.Message -ne 'reached quiet wait') { throw } }
Assert-Equal ($api.Calls -join ',') 'GET /issues?state=open&type=issues&limit=50&page=1,wait' 'one read before the wait even with a full page'
Assert-Equal ($null -eq $api.Bodies[0]) $true 'the access probe sends no body'

foreach ($failure in '403 Forbidden', '503 Service Unavailable') {
    $api.Calls.Clear()
    $message = $null
    try {
        Invoke-BenchmarkRefresh @preflight -InvokeApi { throw $failure } | Out-Null
    } catch { $message = $_.Exception.Message }
    Assert-Equal $api.Calls.Count 0 "the quiet wait never starts after $failure"
    Assert-Equal $message "Issue read before the quiet wait failed (GET requires read:issue access): $failure" 'report the failed read and its cause'
}

# Standalone gate invoked with & from a caller script in a fresh process, so no function from this file masks a binding failure.
# Only Split-Path -Qualifier and Get-Counter are stubbed; no live counters are read.
$callerScratch = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $callerScratch | Out-Null
    $callerScript = Join-Path $callerScratch 'caller.ps1'
    Set-Content -LiteralPath $callerScript -Encoding utf8 -Value @'
param([string] $GatePath, [double] $Cpu, [double] $Idle, [string] $Scratch, [string] $ResultPath)
$ErrorActionPreference = 'Stop'
$global:StubCpu = $Cpu
$global:StubIdle = $Idle
function global:Split-Path { param($Path, [switch] $Qualifier) 'D:' }
function global:Get-Counter {
    param($Counter, $ErrorAction)
    [pscustomobject]@{ CounterSamples = @(
        [pscustomobject]@{ Path = 'host\processor information(_total)\% processor utility'; CookedValue = $global:StubCpu },
        [pscustomobject]@{ Path = 'host\logicaldisk(d:)\% idle time'; CookedValue = $global:StubIdle }) }
}
& $GatePath -QuietSeconds 1 -SampleIntervalSeconds 1 -TimeoutMinutes 0 -TemporaryDirectory $Scratch -ResultPath $ResultPath *> $null
exit $LASTEXITCODE
'@
    $shellPath = (Get-Process -Id $PID).Path
    $gatePath = Join-Path $PSScriptRoot 'benchmark-quiet-gate.ps1'
    foreach ($case in @(@{ Name = 'quiet'; Cpu = 2; Exit = 0; Quiet = $true }, @{ Name = 'busy'; Cpu = 90; Exit = 3; Quiet = $false })) {
        $resultPath = Join-Path $callerScratch "$($case.Name).json"
        & $shellPath -NoProfile -File $callerScript -GatePath $gatePath -Cpu $case.Cpu -Idle 98 -Scratch $callerScratch -ResultPath $resultPath *> $null
        Assert-Equal $LASTEXITCODE $case.Exit "caller-scope gate exit code for the $($case.Name) box"
        $json = if (Test-Path -LiteralPath $resultPath) { Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json } else { $null }
        Assert-Equal ($null -ne $json) $true "caller-scope gate writes result JSON for the $($case.Name) box"
        if ($json) {
            Assert-Equal $json.Quiet $case.Quiet "caller-scope gate verdict for the $($case.Name) box"
            Assert-Equal $json.LastCpuPercent $case.Cpu "caller-scope gate reads the stubbed CPU for the $($case.Name) box"
            Assert-Equal $json.LastDiskBusyPercent 2 "caller-scope gate reads the stubbed disk busy for the $($case.Name) box"
        }
    }
} finally {
    Remove-Item -LiteralPath $callerScratch -Recurse -Force -ErrorAction SilentlyContinue
}

# Repository hygiene for the new scripts.
foreach ($name in @('benchmark-quiet-gate.ps1', 'benchmark-report-capture.ps1', 'benchmark-report-issue.ps1',
        'benchmark-report-refresh.ps1', 'benchmark-report.tests.ps1', 'benchmark-report-workflow.tests.sh',
        'publish-test-report-summary.sh', '../.gitea/workflows/benchmark-report.yml')) {
    $text = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $name))
    Assert-Equal $text.Contains([char] 0x2014) $false "$name has no em dash"
}

$summary = Get-AssertionSummary
if ($summary.Failures.Count -gt 0) {
    [Console]::Error.WriteLine("$($summary.Failures.Count) of $($summary.Checks) checks failed")
    exit 1
}
Write-Host "benchmark-report tests passed: $($summary.Checks) checks"
