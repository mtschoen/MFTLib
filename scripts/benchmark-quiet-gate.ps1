<#
.SYNOPSIS
Waits until the benchmark host has a quiet trailing window, or gives up after a time limit.
.DESCRIPTION
Samples total CPU utilisation and the busy percentage of the volume that holds the temporary folder the
enumeration-walk benchmark writes to. The box is quiet once a full trailing window of
Ceiling(QuietSeconds / SampleIntervalSeconds) samples has both its arithmetic mean CPU utilisation and its arithmetic
mean disk busy percentage at or under their limits; individual spikes within a qualifying window mean do not restart
the window. After TimeoutMinutes without a qualifying full window the gate reports the trailing window means (or that
the window was incomplete) alongside the individual sample observations and returns. Run standalone it prints the
result and exits 0 when quiet and 3 when busy, which is also the attended way to check the counter readings on an idle
and a loaded host.
Counters: '\Processor Information(_Total)\% Processor Utility' is the counter Task Manager reports (work done
against nominal frequency, so boost and throttling are accounted for); '\LogicalDisk(<drive>)\% Idle Time' for the
temporary folder's drive, whose busy percentage is 100 minus the idle percentage.
.PARAMETER TimeoutMinutes
Longest total wait before the box is declared busy; defaults to 30.
.PARAMETER QuietSeconds
Nominal length in seconds of the trailing window (Ceiling(QuietSeconds / SampleIntervalSeconds) samples) whose CPU and
disk-busy arithmetic means must both be at or under their limits; defaults to 60.
.PARAMETER SampleIntervalSeconds
Pause between samples; defaults to 5.
.PARAMETER CpuPercentLimit
Highest trailing-window mean total CPU utilisation, in percent, that still counts as quiet; defaults to 15.
.PARAMETER DiskBusyPercentLimit
Highest trailing-window mean busy percentage of the temporary folder's volume that still counts as quiet; defaults to 10.
.PARAMETER TemporaryDirectory
The folder whose volume is watched; defaults to the process temporary folder.
.PARAMETER ResultPath
Optional path that receives the result as JSON.
#>
[CmdletBinding()]
param(
    [int] $TimeoutMinutes = 30,
    [ValidateRange(1, [int]::MaxValue)][int] $QuietSeconds = 60,
    [ValidateRange(1, [int]::MaxValue)][int] $SampleIntervalSeconds = 5,
    [double] $CpuPercentLimit = 15,
    [double] $DiskBusyPercentLimit = 10,
    [string] $TemporaryDirectory = [IO.Path]::GetTempPath(),
    [string] $ResultPath
)

$ErrorActionPreference = 'Stop'

function Get-BenchmarkTemporaryVolume {
    param([Parameter(Mandatory)][string] $Path)
    # The drive qualifier, for example "C:", names the LogicalDisk counter instance.
    Split-Path -Path ([IO.Path]::GetFullPath($Path)) -Qualifier
}

function Read-BenchmarkLoadSample {
    param([Parameter(Mandatory)][string] $Volume)
    $counters = @('\Processor Information(_Total)\% Processor Utility', "\LogicalDisk($Volume)\% Idle Time")
    $readings = (Get-Counter -Counter $counters -ErrorAction Stop).CounterSamples
    $cpu = $readings | Where-Object { $_.Path -like '*% processor utility' } | Select-Object -First 1
    $idle = $readings | Where-Object { $_.Path -like '*% idle time' } | Select-Object -First 1
    if ($null -eq $cpu -or $null -eq $idle) { throw 'The load counters returned no reading.' }
    $busy = [Math]::Min(100.0, [Math]::Max(0.0, 100.0 - [double] $idle.CookedValue))
    [pscustomobject]@{ CpuPercent = [double] $cpu.CookedValue; DiskBusyPercent = $busy }
}

function ConvertTo-BenchmarkDecimal([double] $Value) {
    # A direct double-to-decimal cast can collapse adjacent readings on opposite sides of a limit.
    $culture = [Globalization.CultureInfo]::InvariantCulture
    [decimal]::Parse($Value.ToString('R', $culture), [Globalization.NumberStyles]::Float, $culture)
}

function Wait-BenchmarkQuietBox {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][scriptblock] $ReadSample,
        [scriptblock] $GetNow = { [DateTime]::UtcNow },
        [scriptblock] $Sleep = { param($Seconds) Start-Sleep -Seconds $Seconds },
        [int] $TimeoutMinutes = 30,
        [ValidateRange(1, [int]::MaxValue)][int] $QuietSeconds = 60,
        [ValidateRange(1, [int]::MaxValue)][int] $SampleIntervalSeconds = 5,
        [double] $CpuPercentLimit = 15,
        [double] $DiskBusyPercentLimit = 10
    )
    $started = & $GetNow
    $windowSampleCount = [int] [Math]::Ceiling([double] $QuietSeconds / [double] $SampleIntervalSeconds)
    $cpuWindow = [System.Collections.Generic.Queue[double]]::new($windowSampleCount)
    $diskWindow = [System.Collections.Generic.Queue[double]]::new($windowSampleCount)
    $cpuLimit = ConvertTo-BenchmarkDecimal $CpuPercentLimit
    $diskLimit = ConvertTo-BenchmarkDecimal $DiskBusyPercentLimit
    $sampleCount = 0
    $busySampleCount = 0
    $peakCpu = 0.0
    $peakDisk = 0.0
    while ($true) {
        $sample = & $ReadSample
        $now = & $GetNow
        $sampleCount++
        $cpu = [double] $sample.CpuPercent
        $disk = [double] $sample.DiskBusyPercent
        $peakCpu = [Math]::Max($peakCpu, $cpu)
        $peakDisk = [Math]::Max($peakDisk, $disk)
        if (($cpu -gt $CpuPercentLimit) -or ($disk -gt $DiskBusyPercentLimit)) {
            $busySampleCount++
        }
        if ($cpuWindow.Count -eq $windowSampleCount) {
            $null = $cpuWindow.Dequeue()
            $null = $diskWindow.Dequeue()
        }
        $cpuWindow.Enqueue($cpu)
        $diskWindow.Enqueue($disk)
        $windowComplete = $cpuWindow.Count -eq $windowSampleCount
        $windowMeanCpu = $null
        $windowMeanDisk = $null
        $isQuiet = $false
        if ($windowComplete) {
            # Center on a reading so a constant fractional window averages to that exact reading.
            $firstCpu = $cpuWindow.Peek()
            $firstDisk = $diskWindow.Peek()
            $cpuDeviationSum = 0.0
            $cpuLimitDeviationSum = 0d
            foreach ($value in $cpuWindow) {
                $cpuDeviationSum += $value - $firstCpu
                $cpuLimitDeviationSum += (ConvertTo-BenchmarkDecimal $value) - $cpuLimit
            }
            $diskDeviationSum = 0.0
            $diskLimitDeviationSum = 0d
            foreach ($value in $diskWindow) {
                $diskDeviationSum += $value - $firstDisk
                $diskLimitDeviationSum += (ConvertTo-BenchmarkDecimal $value) - $diskLimit
            }
            $isQuiet = $cpuLimitDeviationSum -le 0 -and $diskLimitDeviationSum -le 0
            $windowMeanCpu = $firstCpu + $cpuDeviationSum / $windowSampleCount
            $windowMeanDisk = $firstDisk + $diskDeviationSum / $windowSampleCount
        }
        if ($isQuiet -or (($now - $started).TotalMinutes -ge $TimeoutMinutes)) {
            return [pscustomobject]@{
                Quiet = $isQuiet
                WindowComplete = $windowComplete
                WindowSampleCount = $windowSampleCount
                SampleCount = $sampleCount
                BusySampleCount = $busySampleCount
                WaitedSeconds = [int] ($now - $started).TotalSeconds
                QuietSeconds = $QuietSeconds
                CpuPercentLimit = $CpuPercentLimit
                DiskBusyPercentLimit = $DiskBusyPercentLimit
                WindowMeanCpuPercent = $windowMeanCpu
                WindowMeanDiskBusyPercent = $windowMeanDisk
                PeakCpuPercent = $peakCpu
                PeakDiskBusyPercent = $peakDisk
                LastCpuPercent = $cpu
                LastDiskBusyPercent = $disk
            }
        }
        & $Sleep $SampleIntervalSeconds
    }
}

function Format-BenchmarkGateSummary {
    param([Parameter(Mandatory)] $Result, [string] $Volume)
    $culture = [Globalization.CultureInfo]::InvariantCulture
    $number = { param([double] $Value) $Value.ToString('0.0', $culture) }
    $where = if ($Volume) { " on volume $Volume" } else { '' }
    if ($Result.Quiet) {
        return ('quiet over {0} s window ({1} samples){2} after {3} s: window mean CPU {4} percent (limit {5}), window mean disk busy {6} percent (limit {7}); {8} of {9} samples over a limit; peak CPU {10} percent, peak disk busy {11} percent; last sample CPU {12} percent, disk busy {13} percent' -f
            $Result.QuietSeconds, $Result.WindowSampleCount, $where, $Result.WaitedSeconds,
            (& $number $Result.WindowMeanCpuPercent), (& $number $Result.CpuPercentLimit),
            (& $number $Result.WindowMeanDiskBusyPercent), (& $number $Result.DiskBusyPercentLimit),
            $Result.BusySampleCount, $Result.SampleCount,
            (& $number $Result.PeakCpuPercent), (& $number $Result.PeakDiskBusyPercent),
            (& $number $Result.LastCpuPercent), (& $number $Result.LastDiskBusyPercent))
    }
    if (-not $Result.WindowComplete -or $null -eq $Result.WindowMeanCpuPercent -or $null -eq $Result.WindowMeanDiskBusyPercent) {
        return ('busy after {0} s{1} ({2} s window incomplete, {3} of {4} samples): {5} of {6} samples over a limit; peak CPU {7} percent (limit {8}), peak disk busy {9} percent (limit {10}); last sample CPU {11} percent, disk busy {12} percent' -f
            $Result.WaitedSeconds, $where, $Result.QuietSeconds, $Result.SampleCount, $Result.WindowSampleCount,
            $Result.BusySampleCount, $Result.SampleCount,
            (& $number $Result.PeakCpuPercent), (& $number $Result.CpuPercentLimit),
            (& $number $Result.PeakDiskBusyPercent), (& $number $Result.DiskBusyPercentLimit),
            (& $number $Result.LastCpuPercent), (& $number $Result.LastDiskBusyPercent))
    }
    ('busy after {0} s{1} ({2} s window, {3} samples): window mean CPU {4} percent (limit {5}), window mean disk busy {6} percent (limit {7}); {8} of {9} samples over a limit; peak CPU {10} percent, peak disk busy {11} percent; last sample CPU {12} percent, disk busy {13} percent' -f
        $Result.WaitedSeconds, $where, $Result.QuietSeconds, $Result.WindowSampleCount,
        (& $number $Result.WindowMeanCpuPercent), (& $number $Result.CpuPercentLimit),
        (& $number $Result.WindowMeanDiskBusyPercent), (& $number $Result.DiskBusyPercentLimit),
        $Result.BusySampleCount, $Result.SampleCount,
        (& $number $Result.PeakCpuPercent), (& $number $Result.PeakDiskBusyPercent),
        (& $number $Result.LastCpuPercent), (& $number $Result.LastDiskBusyPercent))
}

# Dot-sourcing (the tests and the refresh script) loads the functions only.
if ($MyInvocation.InvocationName -ne '.') {
    $volume = Get-BenchmarkTemporaryVolume -Path $TemporaryDirectory
    $reader = { Read-BenchmarkLoadSample -Volume $volume }.GetNewClosure()
    $result = Wait-BenchmarkQuietBox -ReadSample $reader -TimeoutMinutes $TimeoutMinutes -QuietSeconds $QuietSeconds `
        -SampleIntervalSeconds $SampleIntervalSeconds -CpuPercentLimit $CpuPercentLimit -DiskBusyPercentLimit $DiskBusyPercentLimit
    Write-Host (Format-BenchmarkGateSummary -Result $result -Volume $volume)
    if ($ResultPath) { $result | ConvertTo-Json | Set-Content -LiteralPath $ResultPath -Encoding utf8 }
    if ($result.Quiet) { exit 0 }
    exit 3
}
