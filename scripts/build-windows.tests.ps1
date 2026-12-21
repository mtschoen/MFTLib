# One regression entry point owns Windows build/discovery callers and the existing project-output contracts.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/build-windows.ps1"
. "$PSScriptRoot/test-assertions.ps1"

function Invoke-FakeBuildTool {
    $script:observedArguments = @($args)
    $global:LASTEXITCODE = $script:toolExitCode
    'tool output'
}

$savedExitCode = $global:LASTEXITCODE
$savedProgramFiles = ${env:ProgramFiles(x86)}
$savedWorkspace = $env:GITHUB_WORKSPACE
$savedCommand = (Get-Item Function:Invoke-WindowsBuildCommand).ScriptBlock
$originalLocation = (Get-Location).Path
$temporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib-build-' + [guid]::NewGuid().ToString('N'))
$repository = Join-Path $temporaryDirectory 'repository with spaces'
$programFiles = Join-Path $temporaryDirectory 'Program Files (x86)'
$visualStudio = Join-Path $temporaryDirectory 'Visual Studio'
$vswhere = Join-Path $programFiles 'Microsoft Visual Studio/Installer/vswhere.exe'
$msbuild = Join-Path $visualStudio 'MSBuild/Current/Bin/amd64/MSBuild.exe'
$commands = [Collections.Generic.List[object]]::new()

function Get-ExpectedBuildCommands([string] $Configuration, [bool] $NoRestore) {
    if (-not $NoRestore) {
        [pscustomobject]@{
            FilePath = 'dotnet'
            Arguments = @('restore', (Join-Path $repository 'MFTLib.sln'))
        }
    }
    [pscustomobject]@{
        FilePath = $msbuild
        Arguments = @(
            (Join-Path $repository 'MFTLibNative/MFTLibNative.vcxproj'),
            '-t:Build', "-p:Configuration=$Configuration", '-p:Platform=x64',
            '-p:PlatformToolset=v143', "-p:SolutionDir=$repository\", '-v:minimal', '-nologo'
        )
    }
    [pscustomobject]@{
        FilePath = $msbuild
        Arguments = @(
            (Join-Path $repository 'NativeParseDemo/NativeParseDemo.vcxproj'),
            '-t:Build', "-p:Configuration=$Configuration", '-p:Platform=x64',
            '-p:PlatformToolset=v143', '-p:BuildProjectReferences=false', "-p:SolutionDir=$repository\", '-v:minimal', '-nologo'
        )
    }
    [pscustomobject]@{
        FilePath = 'dotnet'
        Arguments = @('build', (Join-Path $repository 'MFTLib.Tests/MFTLib.Tests.csproj'), '-c', $Configuration, '-p:Platform=x64', '--no-restore')
    }
}

try {
    $toolExitCode = 0
    $output = Invoke-WindowsBuildCommand 'Invoke-FakeBuildTool' @('one argument with spaces', '-p:Platform=x64')
    Assert-Equal $output 'tool output' 'tool output is streamed'
    Assert-Equal ($observedArguments | ConvertTo-Json -Compress) ('one argument with spaces', '-p:Platform=x64' | ConvertTo-Json -Compress) 'argument boundaries'
    $toolExitCode = 23
    Assert-Throws { Invoke-WindowsBuildCommand 'Invoke-FakeBuildTool' @('failure') } 'exited with code 23'

    New-Item -ItemType Directory -Path $repository, (Split-Path $vswhere), (Split-Path $msbuild) -Force | Out-Null
    New-Item -ItemType File -Path $vswhere, $msbuild | Out-Null
    ${env:ProgramFiles(x86)} = $programFiles
    $env:GITHUB_WORKSPACE = Join-Path $temporaryDirectory 'unrelated checkout'
    $discoveryResult = $visualStudio
    $discoveryFailure = $false
    $failureArguments = $null

    Set-Item Function:Invoke-WindowsBuildCommand {
        param([string] $FilePath, [string[]] $Arguments)
        if ($FilePath -eq $script:vswhere) {
            $script:discoveryArguments = $Arguments
            if ($script:discoveryFailure) { throw 'vswhere exited with code 23' }
            return $script:discoveryResult
        }
        if ($FilePath -ne 'dotnet' -and $FilePath -ne $script:msbuild) {
            throw "Unexpected executable: $FilePath"
        }
        Assert-Equal (Get-Location).Path $script:repository 'build working directory'
        $script:commands.Add([pscustomobject]@{ FilePath = $FilePath; Arguments = $Arguments })
        if (($Arguments -join '|') -ceq $script:failureArguments) { throw 'build tool exited with code 23' }
    }

    & {
        $compilerRoot = Join-Path $visualStudio 'VC/Tools/MSVC'
        $sdkRoot = Join-Path $programFiles 'Windows Kits/10/Include'
        New-Item -ItemType Directory -Path (Join-Path $sdkRoot '10.0') -Force | Out-Null
        $ErrorActionPreference = 'Continue' # Match a fresh pwsh -Command process.
        Assert-Throws { Get-WindowsNativeCacheToolchain } $compilerRoot
        New-Item -ItemType Directory -Path $compilerRoot -Force | Out-Null
        Assert-Throws { Get-WindowsNativeCacheToolchain } 'requires both'
        New-Item -ItemType Directory -Path (Join-Path $compilerRoot '14.44') | Out-Null
        Assert-Equal (Get-WindowsNativeCacheToolchain) 'msvc=14.44 sdk=10.0' 'complete toolchain identity'
        Remove-Item -LiteralPath (Join-Path $sdkRoot '10.0')
        Assert-Throws { Get-WindowsNativeCacheToolchain } 'requires both'
        Remove-Item -LiteralPath $sdkRoot
        Assert-Throws { Get-WindowsNativeCacheToolchain } $sdkRoot
    }

    foreach ($configuration in @('Release', 'Debug')) {
        foreach ($noRestore in @($false, $true)) {
            $commands.Clear()
            $parameters = @{ RepositoryRoot = "$repository\"; NoRestore = $noRestore }
            if ($configuration -eq 'Debug') { $parameters.Configuration = 'Debug' }
            Invoke-WindowsBuild @parameters
            $expected = @(Get-ExpectedBuildCommands $configuration $noRestore)
            Assert-Equal ($commands.ToArray() | ConvertTo-Json -Depth 5 -Compress) ($expected | ConvertTo-Json -Depth 5 -Compress) "$configuration NoRestore=$noRestore"
            Assert-Equal ($discoveryArguments -join '|') '-products|*|-requires|Microsoft.Component.MSBuild|-property|installationPath|-latest' 'BuildTools discovery'
            Assert-Equal (Get-Location).Path $originalLocation 'success restores location'
        }
    }

    $coverageExecutable = Join-Path $visualStudio 'Common7/IDE/Extensions/Microsoft/CodeCoverage.Console/Microsoft.CodeCoverage.Console.exe'
    Assert-Throws { Get-WindowsCodeCoverage } 'Microsoft.CodeCoverage.Console was not found'
    Assert-Equal (Get-WindowsMSBuild) $msbuild 'ordinary discovery needs no coverage component'
    New-Item -ItemType Directory -Path (Split-Path $coverageExecutable) -Force | Out-Null
    New-Item -ItemType Directory -Path $coverageExecutable | Out-Null
    Assert-Throws { Get-WindowsCodeCoverage } 'Microsoft.CodeCoverage.Console was not found'
    Remove-Item -LiteralPath $coverageExecutable
    New-Item -ItemType File -Path $coverageExecutable | Out-Null
    $discoveryResult = "  $visualStudio`r`n"
    Assert-Equal (Get-WindowsVisualStudioInstallation) $visualStudio 'trim installation output'
    Assert-Equal (Get-WindowsCodeCoverage) $coverageExecutable 'coverage executable in selected installation'
    Assert-Equal ($discoveryArguments -join '|') '-products|*|-requires|Microsoft.Component.MSBuild|-property|installationPath|-latest' 'coverage uses canonical discovery'
    $discoveryResult = $visualStudio

    & {
        $pathDumpbin = Join-Path $temporaryDirectory 'PATH tools/dumpbin.exe'
        $selectedDumpbin = Join-Path $visualStudio 'VC/Tools/MSVC/14.44/bin/Hostx64/x64/dumpbin.exe'
        New-Item -ItemType Directory -Path (Split-Path $selectedDumpbin) -Force | Out-Null
        New-Item -ItemType File -Path $selectedDumpbin | Out-Null
        function Get-Command {
            param($Name, $CommandType, $ErrorAction)
            if ($Name -cne 'dumpbin.exe' -or $CommandType -cne 'Application') {
                throw "Unexpected command lookup: $Name / $CommandType"
            }
            if ($pathHit) { [pscustomobject]@{ Source = $pathDumpbin } }
        }
        $pathHit = $true
        $script:discoveryFailure = $true
        Assert-Equal (Get-WindowsDumpbin) $pathDumpbin 'dumpbin prefers PATH without Visual Studio discovery'
        $pathHit = $false
        Assert-Throws { Get-WindowsDumpbin } 'vswhere exited with code 23'
        $script:discoveryFailure = $false
        Assert-Equal (Get-WindowsDumpbin) $selectedDumpbin 'dumpbin from selected VC installation'
        Assert-Equal ($discoveryArguments -join '|') '-products|*|-requires|Microsoft.VisualStudio.Component.VC.Tools.x86.x64|-property|installationPath|-latest' 'dumpbin requests VC tools including BuildTools'
        $dumpbinFailures = [Collections.Generic.List[string]]::new()
        foreach ($case in @(
            @{ Name = 'bracket installation'; Installation = 'Visual Studio [review]'; Versions = @('14.44'); Sibling = $false },
            @{ Name = 'unmatched bracket installation'; Installation = 'Visual Studio [unterminated'; Versions = @('14.44'); Sibling = $false },
            @{ Name = 'sibling installation'; Installation = 'Visual Studio [review]'; Versions = @('14.44'); Sibling = $true },
            @{ Name = 'highest toolset'; Installation = 'Visual Studio versions'; Versions = @('14.10', '14.44'); Sibling = $false },
            @{ Name = 'numeric toolset order'; Installation = 'Visual Studio numeric versions'; Versions = @('14.9', '14.44'); Sibling = $false }
        )) {
            $caseRoot = Join-Path $temporaryDirectory $case.Name
            $script:discoveryResult = Join-Path $caseRoot $case.Installation
            foreach ($version in $case.Versions) {
                $candidate = Join-Path $script:discoveryResult "VC/Tools/MSVC/$version/bin/Hostx64/x64/dumpbin.exe"
                [IO.Directory]::CreateDirectory((Split-Path $candidate)) | Out-Null
                Set-Content -LiteralPath $candidate -Value 'selected installation'
            }
            if ($case.Sibling) {
                $siblingDumpbin = Join-Path $caseRoot 'Visual Studio r/VC/Tools/MSVC/14.44/bin/Hostx64/x64/dumpbin.exe'
                [IO.Directory]::CreateDirectory((Split-Path $siblingDumpbin)) | Out-Null
                Set-Content -LiteralPath $siblingDumpbin -Value 'wrong installation'
            }
            $expectedDumpbin = Join-Path $script:discoveryResult 'VC/Tools/MSVC/14.44/bin/Hostx64/x64/dumpbin.exe'
            try {
                Assert-Equal (Get-WindowsDumpbin) $expectedDumpbin $case.Name
            } catch {
                $dumpbinFailures.Add("$($case.Name): $($_.Exception.Message)")
            }
        }
        $script:discoveryResult = $visualStudio
        if ($dumpbinFailures.Count) { throw ($dumpbinFailures -join "`n") }
        Remove-Item -LiteralPath $selectedDumpbin
        New-Item -ItemType Directory -Path $selectedDumpbin | Out-Null
        Assert-Throws { Get-WindowsDumpbin } 'dumpbin.exe was not found'
        $script:discoveryResult = " `r`n "
        Assert-Throws { Get-WindowsDumpbin } 'MSVC C++ tools'
        $script:discoveryResult = $visualStudio
        Remove-Item -LiteralPath $vswhere
        Assert-Throws { Get-WindowsDumpbin } 'vswhere was not found'
        New-Item -ItemType File -Path $vswhere | Out-Null
        ${env:ProgramFiles(x86)} = $null
        Assert-Throws { Get-WindowsDumpbin } 'ProgramFiles(x86) is not set'
        ${env:ProgramFiles(x86)} = $programFiles
        Write-Host 'Dumpbin discovery: 13 regression cases passed.'
    }

    $expected = @(Get-ExpectedBuildCommands 'Release' $false)
    for ($index = 0; $index -lt $expected.Count; $index++) {
        $commands.Clear()
        $failureArguments = $expected[$index].Arguments -join '|'
        Assert-Throws { Invoke-WindowsBuild -RepositoryRoot $repository } 'exited with code 23'
        $prefix = @($expected[0..$index])
        Assert-Equal ($commands.ToArray() | ConvertTo-Json -Depth 5 -Compress) ($prefix | ConvertTo-Json -Depth 5 -Compress) "failure stops at $failureArguments"
        Assert-Equal (Get-Location).Path $originalLocation 'failure restores location'
    }
    $failureArguments = $null

    # A supplied native output skips only the native build, and only when dll, pdb and lib are all present and non-empty.
    $suppliedDirectory = Join-Path $repository 'x64/Release'
    foreach ($case in @(
        @{ Name = 'valid'; Skips = $true },
        @{ Name = 'missing dll'; Absent = 'dll'; Skips = $false },
        @{ Name = 'missing pdb'; Absent = 'pdb'; Skips = $false },
        @{ Name = 'empty lib'; Hollow = 'lib'; Skips = $false }
    )) {
        New-Item -ItemType Directory -Path $suppliedDirectory -Force | Out-Null
        foreach ($extension in @('dll', 'pdb', 'lib')) {
            Set-Content -LiteralPath (Join-Path $suppliedDirectory "MFTLibNative.$extension") -Value 'restored'
        }
        if ($case.Absent) { Remove-Item -LiteralPath (Join-Path $suppliedDirectory "MFTLibNative.$($case.Absent)") }
        if ($case.Hollow) { Clear-Content -LiteralPath (Join-Path $suppliedDirectory "MFTLibNative.$($case.Hollow)") }
        $commands.Clear()
        Invoke-WindowsBuild -RepositoryRoot $repository -NoRestore -NativeOutputSupplied 6>$null
        $expected = @(Get-ExpectedBuildCommands 'Release' $true)
        # A valid supplied output skips only the native project; the demo still builds against its import library.
        if ($case.Skips) { $expected = @($expected | Where-Object { $_.Arguments[0] -notlike '*MFTLibNative.vcxproj' }) }
        Assert-Equal ($commands.ToArray() | ConvertTo-Json -Depth 5 -Compress) ($expected | ConvertTo-Json -Depth 5 -Compress) "supplied native output: $($case.Name)"
    }
    $commands.Clear()
    Remove-Item -LiteralPath $suppliedDirectory -Recurse -Force
    Invoke-WindowsBuild -RepositoryRoot $repository -NoRestore 6>$null
    Assert-Equal (@($commands | Where-Object { $_.Arguments[0] -like '*MFTLibNative.vcxproj' }).Count) 1 'native build runs when no output is supplied'

    $commands.Clear()
    $discoveryFailure = $true
    Assert-Throws { Invoke-WindowsBuild -RepositoryRoot $repository } 'vswhere exited with code 23'
    Assert-Throws { Get-WindowsCodeCoverage } 'vswhere exited with code 23'
    $discoveryFailure = $false
    $discoveryResult = " `r`n "
    Assert-Throws { Get-WindowsMSBuild } 'Visual Studio with MSBuild was not found'
    Assert-Throws { Get-WindowsCodeCoverage } 'Visual Studio with MSBuild was not found'
    $discoveryResult = $visualStudio

    $discoveryCommand = ${function:Invoke-WindowsBuildCommand}
    $discoveryFailure = $true
    try {
        & {
            # Dot-sourcing init.ps1 loads its functions and its own windows-tools.ps1; keep this test's command seam.
            . (Join-Path (Split-Path $PSScriptRoot) 'init.ps1')
            ${function:Invoke-WindowsBuildCommand} = $discoveryCommand
            function Test-CommandAvailable { param([string] $Name) return $false }
            function Get-InstalledPesterVersion { return [version]'6.2.0' }
            $missingPrerequisites = (Write-PrerequisiteReport 6>$null).Missing
            Assert-Equal $missingPrerequisites.Count 4 'init collects every missing prerequisite'
            Assert-Equal ($missingPrerequisites[1].Contains('vswhere exited with code 23')) $true 'init reports discovery error'
            Assert-Equal ($missingPrerequisites[3].StartsWith('reportgenerator')) $true 'init continues after discovery failure'
        }
    }
    finally { $discoveryFailure = $false }

    Remove-Item -LiteralPath $msbuild
    Assert-Throws { Invoke-WindowsBuild -RepositoryRoot $repository } '64-bit MSBuild was not found'
    Remove-Item -LiteralPath $vswhere
    Assert-Throws { Invoke-WindowsBuild -RepositoryRoot $repository } 'vswhere was not found'
    Assert-Throws { Get-WindowsCodeCoverage } 'vswhere was not found'
    ${env:ProgramFiles(x86)} = $null
    Assert-Throws { Invoke-WindowsBuild -RepositoryRoot $repository } 'ProgramFiles(x86) is not set'
    Assert-Throws { Get-WindowsCodeCoverage } 'ProgramFiles(x86) is not set'
    Assert-Equal $commands.Count 0 'discovery failure launches no build'
    Assert-Equal (Get-Location).Path $originalLocation 'discovery failure restores location'
}
finally {
    Set-Item Function:Invoke-WindowsBuildCommand $savedCommand
    ${env:ProgramFiles(x86)} = $savedProgramFiles
    $env:GITHUB_WORKSPACE = $savedWorkspace
    $global:LASTEXITCODE = $savedExitCode
    if (Test-Path -LiteralPath $temporaryDirectory) {
        Remove-Item -LiteralPath $temporaryDirectory -Recurse -Force
    }
}

$sourceRoot = Split-Path -Parent $PSScriptRoot
. "$PSScriptRoot/build-windows.native-coverage.tests.ps1"

. "$PSScriptRoot/build-windows.release-caller.tests.ps1"

. "$PSScriptRoot/build-windows.project-contract.tests.ps1"

$callerSmokeArtifactsDirectory = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib caller smoke ' + [guid]::NewGuid().ToString('N'))
$hasOuterSmokeArtifactsDirectory = Test-Path Env:MFTLibSmokeArtifactsDirectory
$outerSmokeArtifactsDirectory = $env:MFTLibSmokeArtifactsDirectory
try {
    New-Item -ItemType Directory -Path $callerSmokeArtifactsDirectory | Out-Null
    $env:MFTLibSmokeArtifactsDirectory = $callerSmokeArtifactsDirectory

. "$PSScriptRoot/build-windows.native-items.tests.ps1"

. "$PSScriptRoot/build-windows.companion.tests.ps1"

Assert-Equal (Test-Path Env:MFTLibSmokeArtifactsDirectory) $true 'caller MFTLibSmokeArtifactsDirectory survives regression fixtures'
Assert-Equal $env:MFTLibSmokeArtifactsDirectory $callerSmokeArtifactsDirectory 'caller MFTLibSmokeArtifactsDirectory value survives regression fixtures'
$callerEntries = @(Get-ChildItem -LiteralPath $callerSmokeArtifactsDirectory -Force)
Assert-Equal $callerEntries.Count 0 "caller MFTLibSmokeArtifactsDirectory stayed empty (found: $($callerEntries.Name -join ', '))"
}
finally {
    if ($hasOuterSmokeArtifactsDirectory) {
        $env:MFTLibSmokeArtifactsDirectory = $outerSmokeArtifactsDirectory
    } else {
        Remove-Item Env:MFTLibSmokeArtifactsDirectory -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $callerSmokeArtifactsDirectory) {
        Remove-Item -LiteralPath $callerSmokeArtifactsDirectory -Recurse -Force
    }
}

. "$PSScriptRoot/build-windows.assertion-helpers.tests.ps1"

Write-Host 'Windows build regression tests passed.'
