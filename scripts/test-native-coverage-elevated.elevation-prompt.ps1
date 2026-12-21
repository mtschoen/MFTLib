# The elevation heads-up and elevated-start seam cases of test-native-coverage-elevated.ps1, with an injected popup and no UI.
# Dot-sourced from test-native-coverage-elevated.ps1 inside its fixture try block; it uses that script's Assert-* helpers, New-TestRequest, Invoke-TestScript, Wait-TestProcess, Get-PwshPath and $testDir. It continues with $echoTarget from the target execution cases.
# Elevation heads-up: injectable popup seam, no UI shown
$headsUpRequest = New-TestRequest $echoTarget @('one', 'two') 'headsup'
foreach ($case in @(
    @{ Name = 'OK'; Answers = @(,@(1, 5.0)); Calls = 1; Expected = $true },
    @{ Name = 'Cancel'; Answers = @(,@(2, 5.0)); Calls = 1; Expected = $false },
    @{ Name = 'quick OK reshown'; Answers = @(@(1, 0.2), @(1, 4.0)); Calls = 2; Expected = $true },
    @{ Name = 'quick Cancel reshown'; Answers = @(@(2, 0.2), @(2, 4.0)); Calls = 2; Expected = $false },
    @{ Name = 'timeout is Cancel'; Answers = @(,@(-1, 300.0)); Calls = 1; Expected = $false }
)) {
    & {
        $script:popupAnswers = [Collections.Generic.Queue[object]]::new($case.Answers)
        $script:popupMessages = [Collections.Generic.List[string]]::new()
        function Invoke-ElevationPopup {
            param([string]$Message, [string]$Title, [int]$TimeoutSeconds)
            $script:popupMessages.Add("$Title|$TimeoutSeconds|$Message")
            $answer = $script:popupAnswers.Dequeue()
            [pscustomobject]@{ Result = $answer[0]; ElapsedSeconds = $answer[1] }
        }
        Assert-Equal (Confirm-CoverageElevation $headsUpRequest 'fixture.ps1') $case.Expected "heads-up $($case.Name)"
        Assert-Equal $script:popupMessages.Count $case.Calls "heads-up $($case.Name) shown count"
        Assert-Contains $script:popupMessages[0] 'fixture.ps1'
        Assert-Contains $script:popupMessages[0] 'UAC prompt'
        Assert-Contains $script:popupMessages[0] 'one two'
        Assert-Contains $script:popupMessages[0] '|300|'
    }
}
# Cancel and unattended runs never reach the elevated start.
& {
    function Invoke-ElevationPopup { [pscustomobject]@{ Result = 2; ElapsedSeconds = 5.0 } }
    $cancelled = $null
    try { Start-CoverageChild $headsUpRequest } catch { $cancelled = $_.ToString() }
    Assert-Contains $cancelled 'Elevation cancelled'
    Assert-Equal (Invoke-CoverageChild $headsUpRequest -TimeoutSeconds 1) 1 'cancelled elevation exit status'
}
& {
    function Invoke-ElevationPopup { throw 'Unattended run showed the heads-up dialog' }
    $saved = $env:MFTLIB_SAMPLE_UNATTENDED
    $env:MFTLIB_SAMPLE_UNATTENDED = '1'
    try {
        $skipped = $null
        try { Start-CoverageChild $headsUpRequest } catch { $skipped = $_.ToString() }
        Assert-Contains $skipped 'elevation skipped'
    } finally { $env:MFTLIB_SAMPLE_UNATTENDED = $saved }
}

# The shared protocol has one elevated-start seam; callers above exercise it with both coverage entry points.
& {
    $script:starts = 0
    function Start-CoverageChild {
        param([hashtable]$Request, [switch]$NoElevation)
        $script:starts++
        Assert-Equal $NoElevation $false 'default child start requests elevation'
        [IO.File]::WriteAllText($Request.LogPath, 'elevated start fixture')
        [IO.File]::WriteAllText($Request.DonePath, '0')
        $process = [pscustomobject]@{ HasExited = $true; ExitCode = 0 }
        $process | Add-Member ScriptMethod Dispose {}
        return $process
    }
    Assert-Equal (Invoke-CoverageChild $headsUpRequest) 0 'single elevated-start seam'
    Assert-Equal $starts 1 'one process start per coverage child'
}
