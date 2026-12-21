# The completion monitor, real child process and live-stream cases of test-native-coverage-elevated.ps1.
# Dot-sourced from test-native-coverage-elevated.ps1 inside its fixture try block; it uses that script's Assert-* helpers, New-TestRequest, Invoke-TestScript, Wait-TestProcess, Get-PwshPath and $testDir. It continues with $echoTarget from the target execution cases.
# Task 1: Step 1b - Controlled monitor tests
foreach ($expectedExit in @(0, 3)) {
    & {
        $request = New-TestRequest $echoTarget @() "monitor_$expectedExit"
        Remove-Item -LiteralPath $request.DonePath -ErrorAction SilentlyContinue
        [IO.File]::WriteAllText($request.LogPath, "begin`npartial")
        $process = [pscustomobject]@{ HasExited = $false; ExitCode = $expectedExit }
        $clock = [pscustomobject]@{ Elapsed = [TimeSpan]::Zero }
        $state = [pscustomobject]@{ Phase = 'waiting'; WarningSeen = $false; HeartbeatSeen = $false }
        function Start-CoverageClock { $clock }
        function Start-Sleep {
            param([int]$Seconds)
            Assert-Equal $Seconds 2 'production poll interval'
            if ($state.Phase -eq 'waiting') {
                $clock.Elapsed = [TimeSpan]::FromSeconds(4)
                $state.Phase = 'threshold'
            } elseif ($state.Phase -eq 'threshold') {
                if (-not $state.WarningSeen -or -not $state.HeartbeatSeen) {
                    throw 'Alive child must produce warning and heartbeat before completion'
                }
                [IO.File]::WriteAllText($request.DonePath, [string]$expectedExit)
                $process.HasExited = $true
                $state.Phase = 'completed'
            } else { throw 'Monitor continued after completion' }
        }
        $exitCode = $null
        $messages = & {
            $exitCode = Wait-CoverageChild $process $request.LogPath $request.DonePath 2 2
            Set-Variable -Name result -Value $exitCode -Scope 1
        } 6>&1 | ForEach-Object {
            $text = $_.ToString()
            if ($text.Contains('child still alive, continuing to wait')) { $state.WarningSeen = $true }
            if ($text.Contains('elapsed, child still running')) { $state.HeartbeatSeen = $true }
            $text
        }
        Assert-Equal $result $expectedExit 'monitor status'
        Assert-Contains ($messages -join "`n") 'partial'
        Reset-LogTailer
    }
}

# Marker before exit phase
& {
    $request = New-TestRequest $echoTarget @() 'marker_before_exit'
    Remove-Item -LiteralPath $request.DonePath -ErrorAction SilentlyContinue
    [IO.File]::WriteAllText($request.LogPath, "initial line`n")
    $process = [pscustomobject]@{ HasExited = $false; ExitCode = 0 }
    $clock = [pscustomobject]@{ Elapsed = [TimeSpan]::Zero }
    $state = [pscustomobject]@{ Phase = 'waiting' }
    function Start-CoverageClock { $clock }
    function Start-Sleep {
        param([int]$Seconds)
        if ($state.Phase -eq 'waiting') {
            [IO.File]::WriteAllText($request.DonePath, '0')
            $state.Phase = 'marker_written'
        } elseif ($state.Phase -eq 'marker_written') {
            [IO.File]::AppendAllText($request.LogPath, "final drained line")
            $process.HasExited = $true
            $state.Phase = 'completed'
        } else { throw 'Monitor continued after completion' }
    }
    $exitCode = $null
    $messages = & {
        $exitCode = Wait-CoverageChild $process $request.LogPath $request.DonePath 100 100
        Set-Variable -Name result -Value $exitCode -Scope 1
    } 6>&1
    Assert-Equal $result 0 'marker before exit status'
    Assert-Contains ($messages -join "`n") 'final drained line'
    Reset-LogTailer
}

# Dead child without marker
& {
    $request = New-TestRequest $echoTarget @() 'dead_no_marker'
    Remove-Item -LiteralPath $request.DonePath -ErrorAction SilentlyContinue
    [IO.File]::WriteAllText($request.LogPath, 'unterminated')
    $process = [pscustomobject]@{ HasExited = $true; ExitCode = 42 }
    function Start-CoverageClock { [pscustomobject]@{ Elapsed = [TimeSpan]::Zero } }
    function Start-Sleep { param([int]$Seconds) }
    $messages = & {
        $code = Wait-CoverageChild $process $request.LogPath $request.DonePath
        Set-Variable -Name result -Value $code -Scope 1
    } 6>&1
    Assert-Equal $result 1 'dead child without marker'
    Assert-Contains ($messages -join "`n") 'without writing a completion marker'
    Assert-Contains ($messages -join "`n") 'unterminated'
    Reset-LogTailer
}

# Bad marker values on dead process
foreach ($badMarker in @('', 'not-an-integer', '2147483648')) {
    & {
        $request = New-TestRequest $echoTarget @() "bad_marker_$badMarker"
        [IO.File]::WriteAllText($request.LogPath, 'log output')
        [IO.File]::WriteAllText($request.DonePath, $badMarker)
        $process = [pscustomobject]@{ HasExited = $true; ExitCode = 0 }
        function Start-CoverageClock { [pscustomobject]@{ Elapsed = [TimeSpan]::Zero } }
        function Start-Sleep { param([int]$Seconds) }
        $code = Wait-CoverageChild $process $request.LogPath $request.DonePath
        Assert-Equal $code 1 "bad marker '$badMarker' returns failure 1"
        Reset-LogTailer
    }
}

# Marker 0 but process exit 7
& {
    $request = New-TestRequest $echoTarget @() 'marker0_exit7'
    [IO.File]::WriteAllText($request.LogPath, 'log output')
    [IO.File]::WriteAllText($request.DonePath, '0')
    $process = [pscustomobject]@{ HasExited = $true; ExitCode = 7 }
    function Start-CoverageClock { [pscustomobject]@{ Elapsed = [TimeSpan]::Zero } }
    function Start-Sleep { param([int]$Seconds) }
    $code = Wait-CoverageChild $process $request.LogPath $request.DonePath
    Assert-Equal $code 7 'process exit 7 overrides marker 0'
    Reset-LogTailer
}

# Step 3d: Real process protocol checks
foreach ($case in @(
    @{ Body = 'Write-Host "success"; exit 0'; Code = 0; Marker = '0' },
    @{ Body = 'Write-Host "failure"; exit 3'; Code = 3; Marker = '3' },
    @{ Body = 'throw "fixture failure"'; Code = 1; Marker = '1' },
    @{ Body = '[Environment]::Exit(42)'; Code = 42; Marker = $null }
)) {
    $target = Join-Path $testDir "exit_target_$($case.Code).ps1"
    Set-Content -LiteralPath $target -Value $case.Body -Encoding utf8
    $request = New-TestRequest $target @() "exit_$($case.Code)"
    Remove-Item -LiteralPath $request.DonePath -ErrorAction SilentlyContinue
    $process = Start-CoverageChild $request -NoElevation
    try {
        Wait-TestProcess $process
        Assert-Equal $process.ExitCode $case.Code 'real child exit'
        if ($null -eq $case.Marker) {
            Assert-Equal (Test-Path -LiteralPath $request.DonePath) $false 'abrupt exit has no marker'
            Assert-Equal (Wait-CoverageChild $process $request.LogPath $request.DonePath) 1 'abrupt exit reaches parent'
        } else {
            Assert-Equal ([IO.File]::ReadAllText($request.DonePath).Trim()) $case.Marker 'real child marker'
            Assert-Equal (Test-Path -LiteralPath "$($request.DonePath).tmp") $false 'atomic rename complete'
        }
    } finally { $process.Dispose(); Reset-LogTailer }
}

# Live-stream acknowledgment test
$streamTarget = Join-Path $testDir 'stream target.ps1'
$acknowledgment = Join-Path $testDir 'stream acknowledged'
@'
param([string]$Acknowledgment)
Write-Host 'stream-ready'
while (-not (Test-Path -LiteralPath $Acknowledgment)) { Start-Sleep -Milliseconds 50 }
Write-Host 'stream-finished'
'@ | Set-Content -LiteralPath $streamTarget -Encoding utf8
$request = New-TestRequest $streamTarget @($acknowledgment) 'stream'
Remove-Item -LiteralPath $request.DonePath, $request.LogPath, $acknowledgment -ErrorAction SilentlyContinue
$process = Start-CoverageChild $request -NoElevation
$watchdog = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($processWatchdogSeconds))
$observedLines = [Collections.Generic.List[string]]::new()
try {
    while (-not $process.HasExited) {
        if ($watchdog.IsCancellationRequested) { throw 'Streaming fixture exceeded shared hang watchdog' }
        foreach ($line in @(Process-NewLogOutput -Path $request.LogPath -PassThru)) {
            $observedLines.Add($line)
            if ($line -eq 'stream-ready') {
                Assert-Equal $process.HasExited $false 'stream delivered before child completion'
                [IO.File]::WriteAllText($acknowledgment, 'observed')
            }
        }
        Start-Sleep -Milliseconds 50
    }
    foreach ($line in @(Process-NewLogOutput -Path $request.LogPath -Drain -PassThru)) {
        $observedLines.Add($line)
    }
    Assert-Equal $process.ExitCode 0 'streaming child status'
    Assert-Contains ($observedLines -join "`n") 'stream-finished'
} finally {
    if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    $process.Dispose()
    $watchdog.Dispose()
    Reset-LogTailer
}
