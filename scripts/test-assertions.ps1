# Shared assertion helpers, dot-sourced by the PowerShell test scripts.
# Each helper throws on the first failure. A script that must report every failure in one run calls
# Enable-AssertionCollection once: the helpers then print "FAIL <message>" to standard error and keep
# going, and Get-AssertionSummary returns the check count and the failure messages.

# Global, not script scope: a helper called from a fixture or child script scope must reach the same state.
# Re-initialized on every dot-source so a second script in the same session never inherits prior state.
$global:AssertionState = [pscustomobject]@{
    Collecting = $false
    Checks = 0
    Failures = [Collections.Generic.List[string]]::new()
}

function Enable-AssertionCollection {
    $global:AssertionState.Collecting = $true
}

function Get-AssertionSummary {
    [pscustomobject]@{
        Checks = $global:AssertionState.Checks
        Failures = @($global:AssertionState.Failures)
    }
}

function Register-AssertionFailure([string] $Message) {
    if (-not $global:AssertionState.Collecting) { throw $Message }
    $global:AssertionState.Failures.Add($Message)
    [Console]::Error.WriteLine("FAIL $Message")
}

function Assert-Equal($Actual, $Expected, [string] $Label) {
    $global:AssertionState.Checks++
    if ($Actual -cne $Expected) { Register-AssertionFailure "$Label`: expected $Expected, got $Actual" }
}

function Assert-True([bool] $Condition, [string] $Message) {
    $global:AssertionState.Checks++
    if (-not $Condition) { Register-AssertionFailure $Message }
}

function Assert-Contains([string] $Text, [string] $Expected, [string] $Label = 'Output') {
    $global:AssertionState.Checks++
    if (-not $Text.Contains($Expected)) { Register-AssertionFailure "$Label`: missing [$Expected] in [$Text]" }
}

# Matches the expected text literally, never as a wildcard.
function Assert-Throws([scriptblock] $Action, [string] $Message) {
    $global:AssertionState.Checks++
    $actual = $null
    try { & $Action | Out-Null } catch { $actual = $_.Exception.Message }
    if ($null -eq $actual) { Register-AssertionFailure "Expected failure containing: $Message" }
    elseif (-not $actual.Contains($Message)) { Register-AssertionFailure "Expected failure containing: $Message`: got: $actual" }
}
