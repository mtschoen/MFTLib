# The failure-path, literal-matching, collection-mode and state-reset cases of scripts/test-assertions.ps1.
# Dot-sourced from build-windows.tests.ps1; it re-dot-sources test-assertions.ps1 inside its own scope block.
# Regression coverage for scripts/test-assertions.ps1 failure paths, literal matching,
# collection mode, and state reset across re-dot-sourcing.
& {
    . "$PSScriptRoot/test-assertions.ps1"

    # Default throw-on-failure for all four helpers and literal Assert-Throws matching.
    Assert-Throws { Assert-Equal 1 2 'mismatch' } 'mismatch: expected 2, got 1'
    Assert-Throws { Assert-True $false 'must be true' } 'must be true'
    Assert-Throws { Assert-Contains 'hello' 'world' 'greeting' } 'greeting: missing [world] in [hello]'
    Assert-Throws { Assert-Throws { } 'expected error' } 'Expected failure containing: expected error'
    Assert-Throws { Assert-Throws { throw 'actual error' } 'expected error' } 'Expected failure containing: expected error: got: actual error'
    Assert-Throws { Assert-Throws { throw 'abc' } '*' } 'Expected failure containing: *: got: abc'
    Assert-Throws { Assert-Throws { throw 'abc' } '[a-z]' } 'Expected failure containing: [a-z]: got: abc'
    Assert-Throws { throw 'literal * and [a-z]' } '* and [a-z]'

    # Collection mode records failures without throwing and writes FAIL lines to stderr.
    . "$PSScriptRoot/test-assertions.ps1"
    Enable-AssertionCollection
    $originalError = [Console]::Error
    $capturedError = [IO.StringWriter]::new()
    try {
        [Console]::SetError($capturedError)
        Assert-Equal 'ok' 'ok' 'passing check'
        Assert-Equal 'a' 'b' 'collected equal'
        Assert-True $false 'collected true'
        Assert-Contains 'abc' 'xyz' 'collected contains'
        Assert-Throws { } 'collected no-throw'
        Assert-Throws { throw 'other' } '*'
    }
    finally {
        [Console]::SetError($originalError)
    }
    $collectedSummary = Get-AssertionSummary
    $stderrText = $capturedError.ToString()

    # Re-dot-sourcing resets Collecting, Checks, and Failures.
    . "$PSScriptRoot/test-assertions.ps1"
    $resetSummary = Get-AssertionSummary
    Assert-Equal $resetSummary.Checks 0 'reset checks count'
    Assert-Equal $resetSummary.Failures.Count 0 'reset failures count'
    Assert-Throws { Assert-Equal 1 2 'after reset' } 'after reset: expected 2, got 1'

    Assert-Equal $collectedSummary.Checks 6 'collected check count'
    Assert-Equal $collectedSummary.Failures.Count 5 'collected failure count'
    Assert-Equal $collectedSummary.Failures[0] 'collected equal: expected b, got a' 'collected equal message'
    Assert-Equal $collectedSummary.Failures[1] 'collected true' 'collected true message'
    Assert-Equal $collectedSummary.Failures[2] 'collected contains: missing [xyz] in [abc]' 'collected contains message'
    Assert-Equal $collectedSummary.Failures[3] 'Expected failure containing: collected no-throw' 'collected no-throw message'
    Assert-Equal $collectedSummary.Failures[4] 'Expected failure containing: *: got: other' 'collected literal mismatch message'
    Assert-Contains $stderrText 'FAIL collected equal: expected b, got a' 'collected stderr output'
}
