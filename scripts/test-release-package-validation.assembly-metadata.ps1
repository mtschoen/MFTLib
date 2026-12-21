# The managed assembly metadata cases of test-release-package-validation.ps1: signature variants, unreadable and wrongly identified libraries, a missing owner type and the instrumented negative control.
# Dot-sourced from test-release-package-validation.ps1; it uses that script's Assert-ReleasePackages and Assert-ReleaseSymbolPackages, its fixture helpers and its $mftLibPackage, $testExtensionsPackage, $temporaryDirectory and $passed.
foreach ($parameter in @('ref uint nameId', 'out uint nameId, __arglist')) {
    $variantLibrary = Join-Path $temporaryDirectory 'signature-variant.dll'
    New-CompiledFixtureAssembly -OutputPath $variantLibrary -AssemblyName 'MFTLib' -Source ($cleanSource.Replace('out uint nameId', $parameter))
    Assert-Rejected { [MFTLib.Tests.QueryInstrumentationMetadata]::AssertClean([IO.File]::ReadAllBytes($variantLibrary)) } 'signature mismatch on MFTLib.Index.NamePool.TryFindOrdinal'
    $passed++
}

$duplicateManagedPackage = Join-Path $temporaryDirectory 'duplicate-managed.nupkg'
New-TestPackage $duplicateManagedPackage 'MFTLib' ($mftLibEntries + @('lib/net10.0/MFTLib.dll'))
Assert-Rejected { Assert-ReleasePackages $duplicateManagedPackage $testExtensionsPackage '0.3.0' } 'MFTLib package lib/net10.0/MFTLib.dll entry count'
$passed++

$unreadableManagedPath = Join-Path $temporaryDirectory 'unreadable-MFTLib.dll'
[IO.File]::WriteAllText($unreadableManagedPath, 'not a managed PE image')
$unreadableManagedPackage = Join-Path $temporaryDirectory 'unreadable-managed.nupkg'
New-TestPackage $unreadableManagedPackage 'MFTLib' $mftLibEntries -ManagedLibraryPath $unreadableManagedPath
Assert-Rejected { Assert-ReleasePackages $unreadableManagedPackage $testExtensionsPackage '0.3.0' } 'Invalid MFTLib metadata image'
$passed++

$wrongIdentityPackage = Join-Path $temporaryDirectory 'wrong-identity.nupkg'
New-TestPackage $wrongIdentityPackage 'MFTLib' $mftLibEntries -ManagedLibraryPath $script:cleanExtensionsLibraryPath
Assert-Rejected { Assert-ReleasePackages $wrongIdentityPackage $testExtensionsPackage '0.3.0' } "expected assembly identity 'MFTLib'"
$passed++

$missingOwnerPackage = Join-Path $temporaryDirectory 'missing-owner.nupkg'
New-TestPackage $missingOwnerPackage 'MFTLib' $mftLibEntries -ManagedLibraryPath $missingOwnerLibraryPath
Assert-Rejected { Assert-ReleasePackages $missingOwnerPackage $testExtensionsPackage '0.3.0' } 'missing expected owner type'
$passed++

# Negative control: build the real MFTLib project once with QueryTestInstrumentation=true under Core MSBuild into an
# isolated artifacts directory and prove Assert-ReleasePackages rejects its MFTLib.dll specifically for instrumentation.
$repositoryRoot = Split-Path -Parent $PSScriptRoot
$instrumentedSmokeRoot = Join-Path $temporaryDirectory 'instrumented-build'
$mftLibProjectPath = Join-Path $repositoryRoot 'MFTLib/MFTLib.csproj'
$instrumentedProperties = @(
    '-p:QueryTestInstrumentation=true',
    '-p:Configuration=Release',
    '-p:Platform=x64',
    "-p:MFTLibSmokeArtifactsDirectory=$instrumentedSmokeRoot"
)
Invoke-WindowsBuildCommand 'dotnet' (@('restore', $mftLibProjectPath, '--locked-mode') + $instrumentedProperties)
Invoke-WindowsBuildCommand 'dotnet' (@('build', $mftLibProjectPath, '--no-restore') + $instrumentedProperties)
foreach ($operation in @('pack', 'publish')) {
    $destination = Join-Path $temporaryDirectory $operation
    New-Item -ItemType Directory -Path $destination | Out-Null
    $output = (& dotnet $operation $mftLibProjectPath --no-build --output $destination @instrumentedProperties 2>&1) | Out-String
    Assert-True ($LASTEXITCODE -ne 0 -and $output.Contains('QueryTestInstrumentation=true is forbidden')) "Unexpected $operation result: $output"
    Assert-Equal @(Get-ChildItem -LiteralPath $destination -Force).Count 0 "Rejected $operation destination must stay empty"
    $passed++
}
$instrumentedManagedLibrary = Join-Path $instrumentedSmokeRoot 'query-tests/MFTLib/bin/x64/Release/net10.0/MFTLib.dll'
Assert-True (Test-Path -LiteralPath $instrumentedManagedLibrary -PathType Leaf) "Instrumented negative-control build produced no MFTLib.dll at '$instrumentedManagedLibrary'."
$instrumentedPackage = Join-Path $temporaryDirectory 'instrumented.nupkg'
New-TestPackage $instrumentedPackage 'MFTLib' $mftLibEntries -ManagedLibraryPath $instrumentedManagedLibrary
Assert-Rejected { Assert-ReleasePackages $instrumentedPackage $testExtensionsPackage '0.3.0' } 'MFTLib.dll contains query test instrumentation'
$passed++
