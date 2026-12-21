param([switch] $NativeIntegration)

$ErrorActionPreference = 'Stop'

. "$PSScriptRoot\Test-ReleasePackages.ps1"

. "$PSScriptRoot/test-release-package-validation.fixtures.ps1"

if ($NativeIntegration) {
    . "$PSScriptRoot/test-release-package-validation.native-integration.ps1"
    return
}

$script:dependencyOutput = @('    KERNEL32.dll')
$script:dependencyExitCode = 0
$script:baselineDisassembly = @(
    '',
    '__isa_available_init:',
    '  0000000180001000: 33 C0              xor         eax,eax',
    'GetMftNativeAbiVersion:',
    '  0000000180001010: B8 08 00 00 00     mov         eax,8',
    '  0000000180001015: C3                 ret',
    '  0000000180001016: C5',
    # dumpbin renders padding bytes before the next symbol as code-page-dependent glyphs, not as int 3.
    ('  0000000180001017: CC' + (' ' * 47) + [char] 0x00CC),
    ('  0000000180001018: CC' + (' ' * 47) + [char] 0x00CC + ' '),
    ('  0000000180001019: CC' + (' ' * 47) + [char] 0x00CC + "`r"),
    ('  000000018000101A: CC CC' + (' ' * 44) + [char] 0x00CC + [char] 0x00CC),
    ('  000000018000101C: CC' + (' ' * 47) + [char] 0x00C3 + [char] 0x0152),
    ('  000000018000101D: CC' + (' ' * 47) + [char] 0xFFFD),
    ('  000000018000101E: CC' + (' ' * 47) + 'I'),
    ('  000000018000101F: CC' + (' ' * 47) + '?'),
    ('  0000000180001020: CC' + (' ' * 47) + [char] 0x00CC + [char] 0)
)
$script:disassemblyOutput = $script:baselineDisassembly
$script:disassemblyExitCode = 0
$script:dumpbinUnavailable = $false
$script:inspectedNativePaths = [Collections.Generic.List[string]]::new()
$previousExitCode = $global:LASTEXITCODE

function Get-WindowsDumpbin {
    if ($script:dumpbinUnavailable) { throw 'dumpbin.exe was not found.' }
    return 'Invoke-TestDumpbin'
}

function Invoke-TestDumpbin {
    param([string] $NoLogo, [string] $Operation, [string] $LibraryPath)

    Assert-Equal $NoLogo '/nologo' 'dumpbin banner option'
    Assert-Equal ([IO.File]::ReadAllText($LibraryPath)) 'packed-native-fixture-540' 'Packed DLL bytes'
    $script:inspectedNativePaths.Add($LibraryPath)
    switch -CaseSensitive ($Operation) {
        '/dependents' {
            $global:LASTEXITCODE = $script:dependencyExitCode
            $script:dependencyOutput
        }
        '/disasm:bytes' {
            $global:LASTEXITCODE = $script:disassemblyExitCode
            $script:disassemblyOutput
        }
        default { throw "Unexpected dumpbin operation: $Operation" }
    }
}

$temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib package validation-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temporaryDirectory | Out-Null

try {
    $compiledFixturesDirectory = Join-Path $temporaryDirectory 'compiled-clean'
    $missingOwnerDirectory = Join-Path $temporaryDirectory 'compiled-missing-owner'
    New-Item -ItemType Directory -Path $compiledFixturesDirectory, $missingOwnerDirectory | Out-Null
    $script:cleanManagedLibraryPath = Join-Path $compiledFixturesDirectory 'MFTLib.dll'
    $script:cleanExtensionsLibraryPath = Join-Path $compiledFixturesDirectory 'MFTLibTestExtensions.dll'
    $missingOwnerLibraryPath = Join-Path $missingOwnerDirectory 'MFTLib.dll'
    $cleanSource = @'
using System;
using System.Threading;
namespace MFTLib.Index
{
    public sealed class SearchQuery { }
    sealed class BlockFile { }
    sealed class SubtreeMembership { }
    static class NamePool
    {
        internal static bool TryFindOrdinal(BlockFile block, ReadOnlySpan<char> name, out uint nameId) { nameId = 0; return false; }
        internal static bool TryFindOrdinal(BlockFile block, ReadOnlySpan<char> name, CancellationToken cancellationToken, out uint nameId) { nameId = 0; return false; }
        internal static ChainWalker WalkChain(BlockFile block, ulong hash, CancellationToken cancellationToken) => new ChainWalker(block, hash, cancellationToken);
        internal ref struct ChainWalker
        {
            internal ChainWalker(BlockFile block, ulong hash, CancellationToken cancellationToken, bool anyTag = false) { }
        }
    }
    sealed class NameQueryMatches
    {
        internal NameQueryMatches(BlockFile block, SearchQuery query, CancellationToken cancellationToken) { }
    }
    sealed class PostingCandidates
    {
        PostingCandidates(BlockFile block, CancellationToken cancellationToken) { }
        internal static PostingCandidates Gather(BlockFile block, ReadOnlySpan<uint> nameIds, CancellationToken cancellationToken) => new PostingCandidates(block, cancellationToken);
    }
    struct ScanCheckpoint
    {
        internal ScanCheckpoint(CancellationToken cancellationToken) { }
    }
}
'@
    New-CompiledFixtureAssembly -OutputPath $script:cleanManagedLibraryPath -AssemblyName 'MFTLib' -Source $cleanSource
    New-CompiledFixtureAssembly -OutputPath $script:cleanExtensionsLibraryPath -AssemblyName 'MFTLibTestExtensions' -Source 'namespace MFTLibTestExtensions { public static class Fixture { } }'
    New-CompiledFixtureAssembly -OutputPath $missingOwnerLibraryPath -AssemblyName 'MFTLib' -Source 'namespace MFTLib.Index { sealed class BlockFile { } }'

    $mftLibPackage = Join-Path $temporaryDirectory 'MFTLib.nupkg'
    $testExtensionsPackage = Join-Path $temporaryDirectory 'MFTLib.TestExtensions.nupkg'
    $mftLibEntries = @(
        'lib/net10.0/MFTLib.dll',
        'lib/net10.0/MFTLib.xml',
        'runtimes/win-x64/native/MFTLibNative.dll',
        'runtimes/linux-x64/native/libMFTLibNative.so',
        'LICENSE.txt',
        'README.md'
    )
    $testExtensionsEntries = @(
        'lib/net10.0/MFTLibTestExtensions.dll',
        'lib/net10.0/MFTLibTestExtensions.xml',
        'LICENSE.txt',
        'README.md'
    )
    New-TestPackage $mftLibPackage 'MFTLib' $mftLibEntries
    New-TestPackage $testExtensionsPackage 'MFTLib.TestExtensions' $testExtensionsEntries
    Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0'
    $passed = 1

    . "$PSScriptRoot/test-release-package-validation.assembly-metadata.ps1"

    . "$PSScriptRoot/test-release-package-validation.native-inspection.ps1"

    . "$PSScriptRoot/test-release-package-validation.package-entries.ps1"

    Assert-True ($script:inspectedNativePaths.Count -gt 0) 'The packaged DLL was never inspected.'
    foreach ($nativePath in $script:inspectedNativePaths) {
        Assert-True (-not (Test-Path -LiteralPath (Split-Path -Parent $nativePath))) "Inspection directory leaked: $nativePath"
    }

    Write-Host "Release package validation regressions passed: $passed checks."
}
finally {
    $global:LASTEXITCODE = $previousExitCode
    Assert-Equal (Resolve-Path -LiteralPath $temporaryDirectory).Path $temporaryDirectory 'Temporary package directory'
    Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
}
