# The incomplete-line retention and final-drain cases of Process-NewLogOutput in test-native-coverage-elevated.ps1, for UTF-8 and Unicode logs.
# Dot-sourced from test-native-coverage-elevated.ps1 inside its fixture try block; it uses that script's Assert-* helpers, New-TestRequest, Invoke-TestScript, Wait-TestProcess, Get-PwshPath and $testDir.
# Recovered Test 5: Incomplete-line retention and final draining (UTF-8 and Unicode)
Write-Host "`nIncomplete-line retention and final draining via Process-NewLogOutput (UTF-8 and Unicode)..."
foreach ($testEncoding in @("UTF8", "Unicode")) {
    $probeFile = Join-Path $testDir "tailerProbe_$testEncoding.log"
    $encodingObj = if ($testEncoding -eq "Unicode") { [System.Text.Encoding]::Unicode } else { [System.Text.Encoding]::UTF8 }

    Reset-LogTailer

    $bytesPrefix = $encodingObj.GetBytes("Prefix without newline")
    $initialBytes = if ($testEncoding -eq "Unicode") { [System.Text.Encoding]::Unicode.GetPreamble() + $bytesPrefix } else { $bytesPrefix }
    [System.IO.File]::WriteAllBytes($probeFile, $initialBytes)

    # First call: incomplete prefix should remain in pendingText without emitting complete lines
    $emitted1 = @(Process-NewLogOutput -Path $probeFile -PassThru)
    if ($emitted1.Count -ne 0) {
        throw "Test 5 ($testEncoding) failed: incomplete line was emitted prematurely: $($emitted1 -join "; ")"
    }
    if ($script:pendingText -ne "Prefix without newline") {
        throw "Test 5 ($testEncoding) failed: pending text mismatch: '$($script:pendingText)'"
    }

    # Append completion and second line and trailing unterminated text
    $moreBytes = $encodingObj.GetBytes(" completed.`nSecond complete line.`nTrailing unterminated")
    $appendFs = [System.IO.FileStream]::new($probeFile, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)
    $appendFs.Write($moreBytes, 0, $moreBytes.Length)
    $appendFs.Dispose()

    # Second call: complete lines emitted, trailing unterminated remains in pendingText
    $emitted2 = @(Process-NewLogOutput -Path $probeFile -PassThru)
    if ($emitted2.Count -ne 2 -or $emitted2[0] -ne "Prefix without newline completed." -or $emitted2[1] -ne "Second complete line.") {
        throw "Test 5 ($testEncoding) failed: complete lines mismatch: $($emitted2 -join "; ")"
    }
    if ($script:pendingText -ne "Trailing unterminated") {
        throw "Test 5 ($testEncoding) failed: pending text mismatch: '$($script:pendingText)'"
    }

    # Final drain: trailing unterminated line is drained
    $emitted3 = @(Process-NewLogOutput -Path $probeFile -Drain -PassThru)
    if ($emitted3.Count -ne 1 -or $emitted3[0] -ne "Trailing unterminated") {
        throw "Test 5 ($testEncoding) failed: drained line mismatch: $($emitted3 -join "; ")"
    }
    if ($script:pendingText -ne "") {
        throw "Test 5 ($testEncoding) failed: pendingText should be empty after Drain"
    }

    Reset-LogTailer
    Remove-Item $probeFile -Force
}
