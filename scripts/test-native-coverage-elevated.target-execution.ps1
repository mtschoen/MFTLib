# The target execution cases of test-native-coverage-elevated.ps1: argument transport, native stdout and stderr, exit statuses and the guarded child.
# Dot-sourced from test-native-coverage-elevated.ps1 inside its fixture try block; it uses that script's Assert-* helpers, New-TestRequest, Invoke-TestScript, Wait-TestProcess, Get-PwshPath and $testDir.
# Task 1: Step 1a - Target execution and argument transport
$echoTarget = Join-Path $testDir 'echo target.ps1'
@'
@{
    Arguments = @($args)
    Directory = (Get-Location).Path
    ShutdownTimeout = $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT
} | ConvertTo-Json -Depth 5 -Compress
'@ | Set-Content -LiteralPath $echoTarget -Encoding utf8
$values = @('space value', "O'Brien", '$env:USERPROFILE', 'a"quoted"value', '"C:\a b\"', '', '$(throw "executed")')
$request = New-TestRequest $echoTarget $values
Assert-Equal (Invoke-CoverageTarget $request) 0 'script success'
$observed = Get-Content -LiteralPath $request.LogPath -Raw | ConvertFrom-Json
Assert-Equal ($observed.Arguments | ConvertTo-Json -Compress) ($values | ConvertTo-Json -Compress) 'script argv'
Assert-Equal $observed.Directory $testDir 'working directory'
Assert-Equal $observed.ShutdownTimeout '120000' 'explicit child environment'
Assert-Equal ([IO.File]::ReadAllText($request.DonePath).Trim()) '0' 'success marker'
Assert-Equal (Test-Path -LiteralPath "$($request.DonePath).tmp") $false 'marker publication finished'

# Native executable transport
$nativeRequest = New-TestRequest (Get-PwshPath) (@('-NoProfile', '-File', $echoTarget) + $values) 'native'
Assert-Equal (Invoke-CoverageTarget $nativeRequest) 0 'executable success'
$nativeObserved = Get-Content -LiteralPath $nativeRequest.LogPath -Raw | ConvertFrom-Json
Assert-Equal ($nativeObserved.Arguments | ConvertTo-Json -Compress) ($values | ConvertTo-Json -Compress) 'executable argv'
Assert-Equal $nativeObserved.Directory $testDir 'executable working directory'
Assert-Equal $nativeObserved.ShutdownTimeout '120000' 'executable child environment'
Assert-Equal ([IO.File]::ReadAllText($nativeRequest.DonePath).Trim()) '0' 'executable success marker'

# Native stdout and stderr
$stderrTarget = Join-Path $testDir 'stderr target.ps1'
@'
[Console]::Out.WriteLine('native stdout fixture')
[Console]::Error.WriteLine('native stderr fixture')
exit 0
'@ | Set-Content -LiteralPath $stderrTarget -Encoding utf8
$stderrRequest = New-TestRequest (Get-PwshPath) @('-NoProfile', '-File', $stderrTarget) 'stderr'
Assert-Equal (Invoke-CoverageTarget $stderrRequest) 0 'stderr executable success'
$stderrLog = Get-Content -LiteralPath $stderrRequest.LogPath -Raw
Assert-Contains $stderrLog 'native stdout fixture'
Assert-Contains $stderrLog 'native stderr fixture'

# Exit 3 and throw
$exit3Target = Join-Path $testDir 'exit3 target.ps1'
'exit 3' | Set-Content -LiteralPath $exit3Target -Encoding utf8
$exit3Request = New-TestRequest $exit3Target @() 'exit3'
Assert-Equal (Invoke-CoverageTarget $exit3Request) 3 'exit 3 target status'
Assert-Equal ([IO.File]::ReadAllText($exit3Request.DonePath).Trim()) '3' 'exit 3 marker'

$throwTarget = Join-Path $testDir 'throw target.ps1'
'throw "fixture failure"' | Set-Content -LiteralPath $throwTarget -Encoding utf8
$throwRequest = New-TestRequest $throwTarget @() 'throw'
Assert-Equal (Invoke-CoverageTarget $throwRequest) 1 'throw target status'
Assert-Equal ([IO.File]::ReadAllText($throwRequest.DonePath).Trim()) '1' 'throw marker'
Assert-Contains (Get-Content -LiteralPath $throwRequest.LogPath -Raw) 'fixture failure'

# Guarded workflow child preserves output and the child exit code.
$guardedExitTarget = Join-Path $guardedFixtureDir 'guarded-exit.ps1'
@'
[Console]::Out.WriteLine('guarded stdout fixture')
[Console]::Error.WriteLine('guarded stderr fixture')
exit 3
'@ | Set-Content -LiteralPath $guardedExitTarget -Encoding utf8
$guardedStdout = Join-Path $guardedFixtureDir 'guarded.stdout.log'
$guardedStderr = Join-Path $guardedFixtureDir 'guarded.stderr.log'
$guardedResult = Invoke-TestScript (Join-Path $PSScriptRoot 'guarded-child.ps1') @(
    '-TargetScript', $guardedExitTarget, '-GuardMinutes', '1',
    '-StandardOutputPath', $guardedStdout, '-StandardErrorPath', $guardedStderr
)
Assert-Equal $guardedResult.ExitCode 3 'guarded child exit status'
Assert-Contains $guardedResult.Output 'guarded stdout fixture'
Assert-Contains $guardedResult.Output 'guarded stderr fixture'

# Guard expiry kills the complete tree, including a descendant that outlives its parent.
$guardedTimeoutTarget = Join-Path $guardedFixtureDir 'guarded-timeout.ps1'
@'
param([string]$ProcessPath)
$descendant = Start-Process -FilePath (Get-Command pwsh).Source `
    -ArgumentList @('-NoProfile', '-Command', 'Start-Sleep -Seconds 30') -NoNewWindow -PassThru
[IO.File]::WriteAllLines($ProcessPath, @([string]$PID, [string]$descendant.Id))
Start-Sleep -Seconds 30
'@ | Set-Content -LiteralPath $guardedTimeoutTarget -Encoding utf8
$processPath = Join-Path $guardedFixtureDir 'guarded-process-ids.txt'
$guardedResult = Invoke-TestScript (Join-Path $PSScriptRoot 'guarded-child.ps1') @(
    '-TargetScript', $guardedTimeoutTarget, '-ScriptArguments', $processPath, '-GuardMinutes', '0.05',
    '-StandardOutputPath', $guardedStdout, '-StandardErrorPath', $guardedStderr, '-Heartbeat'
)
Assert-Equal $guardedResult.ExitCode 1 'guarded child timeout status'
Assert-Contains $guardedResult.Output 'exceeded the 0.05-minute guard'
foreach ($processId in Get-Content -LiteralPath $processPath) {
    Assert-Equal ($null -eq (Get-Process -Id $processId -ErrorAction SilentlyContinue)) $true "guarded tree process $processId exited"
}

# Nonexistent working directory
$badDirRequest = New-TestRequest $echoTarget @() 'baddir'
$badDirRequest.WorkingDirectory = Join-Path $testDir 'nonexistent-directory'
Assert-Equal (Invoke-CoverageTarget $badDirRequest) 1 'nonexistent working directory status'
Assert-Equal ([IO.File]::ReadAllText($badDirRequest.DonePath).Trim()) '1' 'nonexistent directory marker'
