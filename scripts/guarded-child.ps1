#requires -Version 7.0
param(
    [string]$TargetScript,
    [string[]]$ScriptArguments = @(),
    [double]$GuardMinutes,
    [string]$StandardOutputPath,
    [string]$StandardErrorPath,
    [switch]$Heartbeat
)

function Invoke-GuardedChild {
    param(
        [string]$TargetScript,
        [string[]]$ScriptArguments = @(),
        [double]$GuardMinutes,
        [string]$StandardOutputPath,
        [string]$StandardErrorPath,
        [switch]$Heartbeat
    )

    $scriptName = [IO.Path]::GetFileName($TargetScript)
    $process = Start-Process -FilePath (Get-Command pwsh).Source `
        -ArgumentList (@('-NoProfile', '-File', $TargetScript) + $ScriptArguments) `
        -RedirectStandardOutput $StandardOutputPath -RedirectStandardError $StandardErrorPath `
        -NoNewWindow -PassThru
    try {
        $null = $process.Handle
        $stopwatch = [Diagnostics.Stopwatch]::StartNew()
        $finished = $false
        if ($Heartbeat) {
            while (-not $finished) {
                $remaining = [TimeSpan]::FromMinutes($GuardMinutes) - $stopwatch.Elapsed
                if ($remaining -le [TimeSpan]::Zero) { break }
                $wait = [TimeSpan]::FromMilliseconds([Math]::Floor([Math]::Min($remaining.TotalMilliseconds, 60000)))
                if ($wait -le [TimeSpan]::Zero) { break }
                $finished = $process.WaitForExit($wait)
                if ($stopwatch.Elapsed.TotalMinutes -ge $GuardMinutes) { $finished = $false; break }
                if (-not $finished) {
                    Write-Host ($scriptName + ' still running after {0:n0} minutes.' -f [Math]::Round($stopwatch.Elapsed.TotalMinutes))
                }
            }
        } else {
            $finished = $process.WaitForExit([TimeSpan]::FromMinutes($GuardMinutes))
        }
        if (-not $finished -and -not $process.HasExited) {
            try { $process.Kill($true) } catch [System.InvalidOperationException] {
                if (-not $process.HasExited) { throw }
            }
        }
        Get-Content -LiteralPath $StandardOutputPath | Write-Host
        Get-Content -LiteralPath $StandardErrorPath | Write-Host
        if (-not $finished) {
            Write-Host "::error::$scriptName exceeded the $GuardMinutes-minute guard."
            return 1
        }
        return $process.ExitCode
    } finally {
        $process.Dispose()
    }
}

if ($MyInvocation.InvocationName -eq '.') { return }
exit (Invoke-GuardedChild -TargetScript $TargetScript -ScriptArguments $ScriptArguments -GuardMinutes $GuardMinutes `
    -StandardOutputPath $StandardOutputPath -StandardErrorPath $StandardErrorPath -Heartbeat:$Heartbeat)
