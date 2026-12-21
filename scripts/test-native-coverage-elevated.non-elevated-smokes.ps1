# The non-elevated smoke cases of test-native-coverage-elevated.ps1: the native CLI, a managed real child and a failing fake executable.
# Dot-sourced from test-native-coverage-elevated.ps1 inside its fixture try block; it uses that script's Assert-* helpers, New-TestRequest, Invoke-TestScript, Wait-TestProcess, Get-PwshPath and $testDir. It continues with the callers loaded by the caller migration cases.
# Task 2: Non-elevated operation smokes
# 1. Native non-elevated CLI smoke
$nativeSmokeFixture = Join-Path $testDir 'native smoke'
$nativeSmokeScripts = Join-Path $nativeSmokeFixture 'scripts'
[IO.Directory]::CreateDirectory($nativeSmokeScripts) | Out-Null
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'native-coverage-elevated.ps1') -Destination $nativeSmokeScripts
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'coverage-child.ps1') -Destination $nativeSmokeScripts
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'coverage-log.ps1') -Destination $nativeSmokeScripts
$nativeEchoTarget = Join-Path $nativeSmokeFixture 'native echo.ps1'
@'
Write-Host "native smoke starting"
Write-Host "native smoke finished"
exit 0
'@ | Set-Content -LiteralPath $nativeEchoTarget -Encoding utf8
$nativeSmokeResult = Invoke-TestScript (Join-Path $nativeSmokeScripts 'native-coverage-elevated.ps1') @(
    '-TargetScript', $nativeEchoTarget, '-NoElevation', '-ForceNonAdmin'
)
Assert-Equal $nativeSmokeResult.ExitCode 0 'native smoke exit code'
Assert-Contains $nativeSmokeResult.Output 'native smoke starting'
Assert-Contains $nativeSmokeResult.Output 'native smoke finished'
Assert-Contains $nativeSmokeResult.Output 'Elevated coverage run finished'
Assert-Equal (Test-Path -LiteralPath (Join-Path $nativeSmokeFixture 'native-coverage-elevated.done')) $false 'native smoke done marker cleaned'
Assert-Equal (Test-Path -LiteralPath (Join-Path $nativeSmokeFixture 'native-coverage-elevated.done.tmp')) $false 'native smoke done tmp cleaned'

# 2. Managed non-elevated real child smoke
$capturedRequest = [pscustomobject]@{ Value = $null }
& {
    function Invoke-CoverageChild {
        param([hashtable]$Request)
        $capturedRequest.Value = $Request
        return 0
    }
    $null = Invoke-ManagedAdminCoverage $testDir 'Release'
}
Assert-Equal ($null -ne $capturedRequest.Value) $true 'captured managed request'
$captured = $capturedRequest.Value
$managedEchoTarget = Join-Path $testDir 'managed echo target.ps1'
@'
$raw = @($args)
$reconstructed = [System.Collections.Generic.List[string]]::new()
for ($i = 0; $i -lt $raw.Count; $i++) {
    if ($raw[$i] -in @('-p:', '-p') -and ($i + 1) -lt $raw.Count) {
        $i++
        $reconstructed.Add("-p:$($raw[$i])")
    } else {
        $reconstructed.Add($raw[$i])
    }
}
@{
    Arguments = $reconstructed.ToArray()
    Directory = (Get-Location).Path
    ShutdownTimeout = $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT
} | ConvertTo-Json -Depth 5 -Compress
'@ | Set-Content -LiteralPath $managedEchoTarget -Encoding utf8
$smokeRequest = @{
    Target = (Get-PwshPath)
    Arguments = @('-NoProfile', '-File', $managedEchoTarget) + $captured.Arguments
    WorkingDirectory = $captured.WorkingDirectory
    LogPath = (Join-Path $testDir 'managed_smoke.log')
    DonePath = (Join-Path $testDir 'managed_smoke.done')
    Environment = $captured.Environment
}
$smokeChild = Start-CoverageChild $smokeRequest -NoElevation
try {
    Wait-TestProcess $smokeChild
    Assert-Equal $smokeChild.ExitCode 0 'managed smoke child exit code'
    $smokeObserved = Get-Content -LiteralPath $smokeRequest.LogPath -Raw | ConvertFrom-Json
    Assert-Equal $smokeObserved.ShutdownTimeout '120000' 'managed smoke child shutdown timeout'
    Assert-Equal ($smokeObserved.Arguments -contains 'TestCategory=RequiresAdmin') $true 'managed smoke args contain admin filter'
    Assert-Equal ($smokeObserved.Arguments -contains '-p:CoverletOutputFormat=cobertura') $true 'managed smoke args contain cobertura'
} finally {
    $smokeChild.Dispose()
    Reset-LogTailer
}

# Second fake executable case: writes requested Cobertura path and exits 7
$failingTarget = Join-Path $testDir 'failing target.ps1'
@'
param([string]$CoberturaPath)
[IO.File]::WriteAllText($CoberturaPath, '<coverage />')
exit 7
'@ | Set-Content -LiteralPath $failingTarget -Encoding utf8
$coberturaOut = Join-Path $testDir 'smoke_cobertura.xml'
$failRequest = @{
    Target = (Get-PwshPath)
    Arguments = @('-NoProfile', '-File', $failingTarget, $coberturaOut)
    WorkingDirectory = $testDir
    LogPath = (Join-Path $testDir 'managed_fail_smoke.log')
    DonePath = (Join-Path $testDir 'managed_fail_smoke.done')
    Environment = @{}
}
$failExit = Invoke-CoverageChild $failRequest -NoElevation
Assert-Equal $failExit 7 'failing target exit 7'
Assert-Equal (Test-Path -LiteralPath $coberturaOut) $true 'cobertura written by failing child'
