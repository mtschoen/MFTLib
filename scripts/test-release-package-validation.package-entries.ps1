# The package entry cases of test-release-package-validation.ps1: each missing release entry and every malformed symbol package.
# Dot-sourced from test-release-package-validation.ps1; it uses that script's Assert-ReleasePackages and Assert-ReleaseSymbolPackages, its fixture helpers and its $mftLibPackage, $testExtensionsPackage, $temporaryDirectory and $passed.
$validationFailures = [Collections.Generic.List[string]]::new()
foreach ($package in @(
    @{ Identity = 'MFTLib'; Path = $mftLibPackage; Entries = $mftLibEntries },
    @{ Identity = 'MFTLib.TestExtensions'; Path = $testExtensionsPackage; Entries = $testExtensionsEntries }
)) {
    foreach ($missingEntry in $package.Entries) {
        $incompletePackage = Join-Path $temporaryDirectory ("incomplete-$passed.nupkg")
        New-TestPackage $incompletePackage $package.Identity @($package.Entries | Where-Object { $_ -cne $missingEntry })
        $libraryPath = if ($package.Identity -eq 'MFTLib') { $incompletePackage } else { $mftLibPackage }
        $extensionsPath = if ($package.Identity -eq 'MFTLib.TestExtensions') { $incompletePackage } else { $testExtensionsPackage }
        $expectedMessage = if ($missingEntry -ceq 'lib/net10.0/MFTLibTestExtensions.dll') {
            'MFTLibTestExtensions.dll'
        } else {
            $missingEntry
        }
        try {
            Assert-Rejected { Assert-ReleasePackages $libraryPath $extensionsPath '0.3.0' } $expectedMessage
        }
        catch {
            $validationFailures.Add("$($package.Identity): $($_.Exception.Message)")
        }
        $passed++
    }
}
Assert-Equal $validationFailures.Count 0 ("Missing-entry regressions: " + ($validationFailures -join "`n"))

$mftLibSymbols = Join-Path $temporaryDirectory 'MFTLib.snupkg'
$testExtensionsSymbols = Join-Path $temporaryDirectory 'MFTLib.TestExtensions.snupkg'
$symbolPackages = @(
    @{ Path = $mftLibSymbols; Entry = 'lib/net10.0/MFTLib.pdb'; OtherEntry = 'lib/net10.0/MFTLibTestExtensions.pdb' },
    @{ Path = $testExtensionsSymbols; Entry = 'lib/net10.0/MFTLibTestExtensions.pdb'; OtherEntry = 'lib/net10.0/MFTLib.pdb' }
)
foreach ($package in $symbolPackages) {
    New-TestSymbolPackage $package.Path @($package.Entry)
}
Assert-ReleaseSymbolPackages $mftLibSymbols $testExtensionsSymbols
$passed++

$symbolFailures = [Collections.Generic.List[string]]::new()
foreach ($package in $symbolPackages) {
    foreach ($case in @(
        @{ Name = 'missing-file'; Message = "Expected symbol package not found: $($package.Path)" },
        @{ Name = 'directory'; Message = "Expected symbol package not found: $($package.Path)" },
        @{ Name = 'empty-file'; Message = "Cannot read symbol package '$($package.Path)' as a ZIP archive" },
        @{ Name = 'non-zip'; Message = "Cannot read symbol package '$($package.Path)' as a ZIP archive" },
        @{ Name = 'pdb-less-zip'; Message = "Symbol package '$($package.Path)' is missing $($package.Entry)." },
        @{ Name = 'other-package-pdb'; Message = "Symbol package '$($package.Path)' is missing $($package.Entry)." },
        @{ Name = 'wrong-directory'; Message = "Symbol package '$($package.Path)' is missing $($package.Entry)." },
        @{ Name = 'wrong-case'; Message = "Symbol package '$($package.Path)' is missing $($package.Entry)." }
    )) {
        Remove-Item -LiteralPath $package.Path -Force
        try {
            switch ($case.Name) {
                'missing-file' { }
                'directory' { [IO.Directory]::CreateDirectory($package.Path) | Out-Null }
                'empty-file' { [IO.File]::WriteAllBytes($package.Path, [byte[]]@()) }
                'non-zip' { [IO.File]::WriteAllText($package.Path, 'not a ZIP archive') }
                'pdb-less-zip' { New-TestSymbolPackage $package.Path @('README.md') }
                'other-package-pdb' { New-TestSymbolPackage $package.Path @($package.OtherEntry) }
                'wrong-directory' { New-TestSymbolPackage $package.Path @([IO.Path]::GetFileName($package.Entry)) }
                'wrong-case' { New-TestSymbolPackage $package.Path @($package.Entry.ToUpperInvariant()) }
            }
            try {
                Assert-Rejected {
                    Assert-ReleaseSymbolPackages $mftLibSymbols $testExtensionsSymbols
                } $case.Message
                $passed++
            }
            catch {
                $symbolFailures.Add("$($case.Name) / $($package.Path): $($_.Exception.Message)")
            }
        }
        finally {
            if (Test-Path -LiteralPath $package.Path) {
                Remove-Item -LiteralPath $package.Path -Recurse -Force
            }
            New-TestSymbolPackage $package.Path @($package.Entry)
        }
    }
}
Assert-Equal $symbolFailures.Count 0 ("Symbol-package regressions: " + ($symbolFailures -join "`n"))
Assert-ReleaseSymbolPackages $mftLibSymbols $testExtensionsSymbols
$passed++
