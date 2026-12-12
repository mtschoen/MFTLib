param([switch] $NativeIntegration)

$ErrorActionPreference = 'Stop'

. "$PSScriptRoot\Test-ReleasePackages.ps1"

function New-TestPackage {
    param(
        [string] $PackagePath,
        [string] $Identity,
        [string[]] $Entries,
        [string] $NativeLibraryPath,
        [string] $ManagedLibraryPath
    )

    $archive = [IO.Compression.ZipFile]::Open($PackagePath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        $dependency = if ($Identity -eq 'MFTLib.TestExtensions') {
            '<dependencies><dependency id="MFTLib" version="[0.3.0]" /></dependencies>'
        } else { '' }
        $specification = "<package><metadata><id>$Identity</id><version>0.3.0</version>$dependency</metadata></package>"
        $writer = [IO.StreamWriter]::new($archive.CreateEntry("$Identity.nuspec").Open())
        try { $writer.Write($specification) } finally { $writer.Dispose() }
        foreach ($entry in $Entries) {
            $createdEntry = $archive.CreateEntry($entry)
            if ($entry -ceq 'runtimes/win-x64/native/MFTLibNative.dll') {
                if ($NativeLibraryPath) {
                    $source = [IO.File]::OpenRead($NativeLibraryPath)
                    try {
                        $destination = $createdEntry.Open()
                        try { $source.CopyTo($destination) }
                        finally { $destination.Dispose() }
                    }
                    finally { $source.Dispose() }
                }
                else {
                    $writer = [IO.StreamWriter]::new($createdEntry.Open())
                    try { $writer.Write('packed-native-fixture-540') }
                    finally { $writer.Dispose() }
                }
            }
            elseif ($entry -ceq 'lib/net10.0/MFTLib.dll') {
                $selectedManagedPath = if ($ManagedLibraryPath) { $ManagedLibraryPath } else { $script:cleanManagedLibraryPath }
                if ($selectedManagedPath) {
                    $source = [IO.File]::OpenRead($selectedManagedPath)
                    try {
                        $destination = $createdEntry.Open()
                        try { $source.CopyTo($destination) }
                        finally { $destination.Dispose() }
                    }
                    finally { $source.Dispose() }
                }
            }
            elseif ($entry -ceq 'lib/net10.0/MFTLibTestExtensions.dll') {
                $selectedExtensionsPath = if ($ManagedLibraryPath) { $ManagedLibraryPath } else { $script:cleanExtensionsLibraryPath }
                if ($selectedExtensionsPath) {
                    $source = [IO.File]::OpenRead($selectedExtensionsPath)
                    try {
                        $destination = $createdEntry.Open()
                        try { $source.CopyTo($destination) }
                        finally { $destination.Dispose() }
                    }
                    finally { $source.Dispose() }
                }
            }
        }
    }
    finally { $archive.Dispose() }
}

function New-TestSymbolPackage {
    param([string] $PackagePath, [string[]] $Entries)

    $archive = [IO.Compression.ZipFile]::Open($PackagePath, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entryName in $Entries) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry($entryName).Open())
            try { $writer.Write('symbol-entry-fixture') }
            finally { $writer.Dispose() }
        }
    }
    finally { $archive.Dispose() }
}

function Assert-Rejected {
    param([scriptblock] $Action, [string] $ExpectedMessage)

    $failure = $null
    try { & $Action } catch { $failure = $_.Exception.Message }
    Assert-True ($null -ne $failure) "Validation accepted an incomplete release: $ExpectedMessage"
    Assert-True ($failure.Contains($ExpectedMessage)) "Unexpected validation failure: $failure"
}

if ($NativeIntegration) {
    if (-not $IsWindows) { throw 'Native instruction regression requires Windows.' }
    $repositoryRoot = Split-Path -Parent $PSScriptRoot
    $baselineLibrary = Join-Path $repositoryRoot 'x64/Release/MFTLibNative.dll'
    Assert-True (Test-Path -LiteralPath $baselineLibrary -PathType Leaf) 'Build Release/x64 before native instruction regression.'
    $directory = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib instruction regression-' + [guid]::NewGuid().ToString('N'))
    $previousCompilerOptions = $env:_CL_
    New-Item -ItemType Directory -Path $directory | Out-Null
    try {
        $baselinePackage = Join-Path $directory 'baseline.nupkg'
        New-TestPackage $baselinePackage 'MFTLib' @('runtimes/win-x64/native/MFTLibNative.dll') $baselineLibrary
        $archive = [IO.Compression.ZipFile]::OpenRead($baselinePackage)
        try { Assert-PackagedWindowsRuntime $archive }
        finally { $archive.Dispose() }

        # A native build restored from the CI cache embeds the PDB path of the workspace that built it, which
        # this checkout lacks: the plain x64 DLL is attributed only through the symbols passed beside it.
        $relocatedOutputDirectory = Join-Path $directory 'relocated-output'
        $relocatedSymbolDirectory = Join-Path $directory 'relocated-symbols'
        Invoke-WindowsBuildCommand (Get-WindowsMSBuild) @(
            (Join-Path $repositoryRoot 'MFTLibNative/MFTLibNative.vcxproj'),
            '-t:Rebuild', '-p:Configuration=Release', '-p:Platform=x64',
            '-p:PlatformToolset=v143', "-p:SolutionDir=$repositoryRoot\",
            "-p:OutDir=$relocatedOutputDirectory\", "-p:IntDir=$(Join-Path $directory 'relocated-intermediate')\",
            '-v:minimal', '-nologo'
        )
        [IO.Directory]::CreateDirectory($relocatedSymbolDirectory) | Out-Null
        $relocatedSymbols = Join-Path $relocatedSymbolDirectory 'MFTLibNative.pdb'
        Move-Item -LiteralPath (Join-Path $relocatedOutputDirectory 'MFTLibNative.pdb') -Destination $relocatedSymbols
        $relocatedPackage = Join-Path $directory 'relocated.nupkg'
        New-TestPackage $relocatedPackage 'MFTLib' @('runtimes/win-x64/native/MFTLibNative.dll') (Join-Path $relocatedOutputDirectory 'MFTLibNative.dll')
        $archive = [IO.Compression.ZipFile]::OpenRead($relocatedPackage)
        try {
            Assert-Rejected { Assert-PackagedWindowsRuntime $archive } 'requires AVX outside reviewed runtime'
            Assert-PackagedWindowsRuntime $archive -SymbolPath $relocatedSymbols
        }
        finally { $archive.Dispose() }

        $outputDirectory = Join-Path $directory 'avx2-output'
        $intermediateDirectory = Join-Path $directory 'avx2-intermediate'
        $env:_CL_ = "$previousCompilerOptions /arch:AVX2"
        Invoke-WindowsBuildCommand (Get-WindowsMSBuild) @(
            (Join-Path $repositoryRoot 'MFTLibNative/MFTLibNative.vcxproj'),
            '-t:Rebuild', '-p:Configuration=Release', '-p:Platform=x64',
            '-p:PlatformToolset=v143', "-p:SolutionDir=$repositoryRoot\",
            "-p:OutDir=$outputDirectory\", "-p:IntDir=$intermediateDirectory\",
            '-v:minimal', '-nologo'
        )
        $negativeLibrary = Join-Path $outputDirectory 'MFTLibNative.dll'
        Assert-True (Test-Path -LiteralPath $negativeLibrary -PathType Leaf) 'AVX2 rebuild produced no DLL.'
        Assert-True (Test-Path -LiteralPath (Join-Path $outputDirectory 'MFTLibNative.pdb') -PathType Leaf) 'AVX2 rebuild produced no matching symbols.'
        $negativePackage = Join-Path $directory 'avx2.nupkg'
        New-TestPackage $negativePackage 'MFTLib' @('runtimes/win-x64/native/MFTLibNative.dll') $negativeLibrary
        $archive = [IO.Compression.ZipFile]::OpenRead($negativePackage)
        try {
            Assert-Rejected { Assert-PackagedWindowsRuntime $archive } 'requires AVX outside reviewed runtime'
        }
        finally { $archive.Dispose() }
        Write-Host 'Native instruction regression passed: packaged default x64 accepted; packaged AVX2 rejected.'
    }
    finally {
        $env:_CL_ = $previousCompilerOptions
        Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction Stop
    }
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

function New-CompiledFixtureAssembly {
    param([string] $OutputPath, [string] $AssemblyName, [string] $Source)

    Add-Type -AssemblyName Microsoft.CodeAnalysis, Microsoft.CodeAnalysis.CSharp
    $trees = [Microsoft.CodeAnalysis.SyntaxTree[]]@([Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($Source))
    $references = [Microsoft.CodeAnalysis.MetadataReference[]]@(
        [Microsoft.CodeAnalysis.MetadataReference]::CreateFromFile([object].Assembly.Location)
    )
    $options = [Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions]::new([Microsoft.CodeAnalysis.OutputKind]::DynamicallyLinkedLibrary)
    $compilation = [Microsoft.CodeAnalysis.CSharp.CSharpCompilation]::Create($AssemblyName, $trees, $references, $options)
    $fileStream = [IO.File]::Create($OutputPath)
    try {
        $emitResult = $compilation.Emit($fileStream, $null, $null, $null, $null, $null, $null, $null, $null, $null, [Threading.CancellationToken]::None)
    }
    finally {
        $fileStream.Dispose()
    }
    if (-not $emitResult.Success) {
        $messages = ($emitResult.Diagnostics | ForEach-Object { $_.ToString() }) -join "`n"
        throw "Failed to compile fixture assembly '$AssemblyName':`n$messages"
    }
}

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

    foreach ($parameter in @('ref uint nameId', 'out uint nameId, __arglist')) {
        $variantLibrary = Join-Path $temporaryDirectory 'signature-variant.dll'
        New-CompiledFixtureAssembly -OutputPath $variantLibrary -AssemblyName 'MFTLib' -Source ($cleanSource.Replace('out uint nameId', $parameter))
        Assert-Rejected { [MFTLib.Tests.QueryInstrumentationMetadata]::AssertClean([IO.File]::ReadAllBytes($variantLibrary)) } 'signature mismatch on MFTLib.Index.NamePool.TryFindOrdinal'
        $passed++
    }

    foreach ($instruction in @(
        'C5 F9 EF C0        vpxor       xmm0,xmm0,xmm0',
        'C4 E2 7D 58 C0     vpbroadcastd ymm0,xmm0',
        '62 F1 7C 48 58 C0  vaddps      zmm0,zmm0,zmm0',
        '67 C5 F8 77        vzeroupper'
    )) {
        $script:disassemblyOutput = $script:baselineDisassembly + @(
            'ParseMftRecordsWithProgress:',
            "  0000000180001020: $instruction"
        )
        Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } 'outside reviewed runtime'
        $passed++
    }

    foreach ($symbol in @('memcpy', 'memset', 'strnlen', 'wcslen', 'wcsnlen', 'log10')) {
        $script:disassemblyOutput = $script:baselineDisassembly + @(
            "${symbol}:",
            '  0000000180001030: C5 F8 77           vzeroupper'
        )
        Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0'
        $script:disassemblyOutput += @(
            'ProjectFunction:',
            '  0000000180001040: C5 F8 77           vzeroupper'
        )
        Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } 'ProjectFunction'
        $passed += 2
    }

    foreach ($case in @(
        @{ Lines = @(); ExitCode = 0; Message = 'no instructions' },
        @{ Lines = @('unrecognized output'); ExitCode = 0; Message = 'no instructions' },
        @{ Lines = @('  0000000180001000: 33 C0              xor eax,eax'); ExitCode = 0; Message = 'matching native PDB' },
        @{ Lines = @('__isa_available_init:', '  0000000180001000: ???'); ExitCode = 0; Message = 'Unrecognized instruction row' },
        @{ Lines = @('__isa_available_init:', '  0000000180001000: 90                 ???'); ExitCode = 0; Message = 'Unrecognized instruction row' },
        @{ Lines = @('__isa_available_init:', ('  0000000180001017: CC' + (' ' * 47) + 'I')); ExitCode = 0; Message = 'no instructions' },
        @{ Lines = @('__isa_available_init:', ('  000000018000101A: CC CC CC' + (' ' * 41) + [char] 0x70EB + '?')); ExitCode = 0; Message = 'no instructions' },
        @{ Lines = $script:baselineDisassembly; ExitCode = 7; Message = 'dumpbin /disasm:bytes failed with exit code 7' },
        @{ Lines = @('  0000000180001000: C5 F8 77           vzeroupper') + $script:baselineDisassembly; ExitCode = 0; Message = 'outside reviewed runtime' },
        @{ Lines = $script:baselineDisassembly + @('memcpy_project:', '  0000000180001040: C5 F8 77           vzeroupper'); ExitCode = 0; Message = 'outside reviewed runtime' }
    )) {
        $script:disassemblyOutput = $case.Lines
        $script:disassemblyExitCode = $case.ExitCode
        Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } $case.Message
        $passed++
    }
    $script:disassemblyOutput = @(
        '__isa_available_init:',
        '  0000000180001017: CC                 int         3'
    )
    $script:disassemblyExitCode = 0
    Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0'
    $passed++
    $script:disassemblyOutput = $script:baselineDisassembly
    $script:disassemblyExitCode = 0

    foreach ($dependency in @(
        'MSVCP140.dll', 'VCRUNTIME140.dll', 'VCRUNTIME140_1.dll',
        'MSVCP140D.dll', 'VCRUNTIME140D.dll', 'msvcp140_atomic_wait.dll',
        'vcruntime140_1d.DLL'
    )) {
        $script:dependencyOutput = @(
            'Dump of file MFTLibNative.dll',
            '  Image has the following dependencies:',
            '    KERNEL32.dll',
            "    $dependency",
            '  Summary'
        )
        Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } $dependency
        $passed++
    }

    $script:dependencyOutput = @(
        'Dump of file MFTLibNative.dll',
        '  Image has the following dependencies:',
        '    KERNEL32.dll',
        '    api-ms-win-crt-runtime-l1-1-0.dll',
        '    ucrtbase.dll',
        '  Summary'
    )
    Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0'
    $passed++

    foreach ($inspectionFailure in @(
        @{ Output = @('    KERNEL32.dll'); ExitCode = 7; Message = 'dumpbin /dependents failed with exit code 7' },
        @{ Output = @(); ExitCode = 0; Message = 'dumpbin reported no dependency filenames' },
        @{ Output = @('unrecognized output'); ExitCode = 0; Message = 'dumpbin reported no dependency filenames' }
    )) {
        $script:dependencyOutput = $inspectionFailure.Output
        $script:dependencyExitCode = $inspectionFailure.ExitCode
        Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } $inspectionFailure.Message
        $passed++
    }

    $script:dependencyExitCode = 0
    $script:dependencyOutput = @('    KERNEL32.dll')
    $script:dumpbinUnavailable = $true
    try {
        Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } 'dumpbin.exe was not found'
        $passed++
    }
    finally { $script:dumpbinUnavailable = $false }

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
