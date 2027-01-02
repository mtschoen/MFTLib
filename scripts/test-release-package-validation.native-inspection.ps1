# The native inspection cases of test-release-package-validation.ps1: reviewed instruction baselines, disassembly rows, dependency rejection and dumpbin failures.
# Dot-sourced from test-release-package-validation.ps1; it uses that script's Assert-ReleasePackages and Assert-ReleaseSymbolPackages, its fixture helpers and its $mftLibPackage, $testExtensionsPackage, $temporaryDirectory and $passed. It drives the dumpbin doubles and $script:baselineDisassembly defined there.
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

# Inline .text jump-table RVA bytes after a function epilogue can decode as bogus VEX/EVEX
# instructions (e.g. 0x0002C4xx RVAs in UCRT strpbrk). Skip data at/after the table start
# while still rejecting AVX before the table or in any following symbol.
$inlineJumpTableFunction = @(
    'strpbrk:',
    '  000000018002C22E: 48 8D 35 CB 3D FD  lea         rsi,[180000000h]',
    '  000000018002C44D: 8B 8C 96 98 C5 02  mov         ecx,dword ptr [rsi+rdx*4+2C598h]',
    '  000000018002C518: C3                 ret',
    '  000000018002C5E1: C4 02 00 50 C4     vpdpwuud    xmm8,xmm15,xmm12'
)
$script:disassemblyOutput = $script:baselineDisassembly + $inlineJumpTableFunction
Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0'
$passed++

$script:disassemblyOutput = $script:baselineDisassembly + @(
    'strpbrk:',
    '  000000018002C22E: 48 8D 35 CB 3D FD  lea         rsi,[180000000h]',
    '  000000018002C44D: 8B 8C 96 98 C5 02  mov         ecx,dword ptr [rsi+rdx*4+2C598h]',
    '  000000018002C500: C5 F8 77           vzeroupper',
    '  000000018002C518: C3                 ret',
    '  000000018002C5E1: C4 02 00 50 C4     vpdpwuud    xmm8,xmm15,xmm12'
)
Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } 'strpbrk at 000000018002C500'
$passed++

$script:disassemblyOutput = $script:baselineDisassembly + $inlineJumpTableFunction + @(
    'NextFunction:',
    '  000000018002C600: C5 F8 77           vzeroupper'
)
Assert-Rejected { Assert-ReleasePackages $mftLibPackage $testExtensionsPackage '0.3.0' } 'NextFunction'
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
