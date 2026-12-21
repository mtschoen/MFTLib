# The package and assembly fixture builders of test-release-package-validation.ps1: ZIP packages, symbol packages, compiled fixture assemblies and the rejection assertion.
# Dot-sourced from test-release-package-validation.ps1.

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
