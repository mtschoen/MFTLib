# The attended native instruction regression of test-release-package-validation.ps1 (-NativeIntegration): a packaged default x64 library is accepted and AVX2 rebuilds are rejected.
# Dot-sourced from test-release-package-validation.ps1 when -NativeIntegration is set; it needs Windows, a Release x64 build and its fixture helpers.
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
