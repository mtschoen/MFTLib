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
. "$PSScriptRoot/coverage-child.ps1"
$callerRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib coverage caller ' + [guid]::NewGuid().ToString('N'))
$savedEvents = Get-Variable WindowsCallerEvents -Scope Global -ErrorAction SilentlyContinue | Select-Object Name, Value
$savedBuildExit = Get-Variable WindowsCallerBuildExit -Scope Global -ErrorAction SilentlyContinue | Select-Object Name, Value
$callerExitCode = $global:LASTEXITCODE
try {
    New-Item -ItemType Directory -Path (Join-Path $callerRoot 'scripts') -Force | Out-Null
    @'
param([string] $Configuration, [switch] $NoRestore)
$global:WindowsCallerEvents.Add([pscustomobject]@{
    Tool = 'build'; Arguments = @($Configuration, [bool]$NoRestore)
})
if ($global:WindowsCallerBuildExit -eq 0) {
    $outputDirectory = Join-Path (Split-Path $PSScriptRoot) 'MFTLib.Tests/bin/x64/Debug/net10.0'
    New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
    foreach ($name in @('MFTLibNative.dll', 'MFTLibNative.pdb')) {
        Set-Content -LiteralPath (Join-Path $outputDirectory $name) -Value 'fixture'
    }
}
exit $global:WindowsCallerBuildExit
'@ | Set-Content -LiteralPath (Join-Path $callerRoot 'scripts/build-windows.ps1')

    $fixtureScripts = Join-Path $callerRoot 'scripts'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'native-coverage.ps1') -Destination $fixtureScripts
    Set-Content -LiteralPath (Join-Path $fixtureScripts 'windows-tools.ps1') -Value @'
function Get-WindowsCodeCoverage { return 'Invoke-FakeNativeCoverageTool' }
'@

    $validXml = '<coverage><packages><package name="MFTLibNative" line-rate="1" branch-rate="1"><classes><class name="c"><lines><line number="1" hits="1" /></lines></class></classes></package></packages></coverage>'
    $cases = @(
        @{ Name = 'native-success'; Xml = $validXml },
        @{ Name = 'native-html'; Xml = $validXml; Html = $true },
        @{ Name = 'native-filter'; Xml = $validXml; Filter = 'TestCategory=Smoke&FullyQualifiedName~DumpParseNativeTests' },
        @{ Name = 'native-named-filter'; Xml = $validXml; Filter = 'TestCategory=Smoke'; Named = $true },
        @{ Name = 'issue-1067-empty-report'; Xml = '<coverage line-rate="0" branch-rate="0"><sources /><packages /></coverage>'; Exit = 1; Error = 'Expected one MFTLibNative package' },
        @{ Name = 'issue-1070-no-covered-lines'; Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0" branch-rate="0"><classes /></package></packages></coverage>'; Exit = 1; Error = 'no covered lines' },
        @{ Name = 'issue-541-build-failure'; BuildExit = 23; Exit = 1; Error = 'Build failed' },
        @{ Name = 'issue-592-stale-evidence'; Stale = $true; Exit = 1; Error = 'Coverage output not found' }
    )
    foreach ($case in $cases) {
        $global:WindowsCallerEvents = [Collections.Generic.List[object]]::new()
        $global:WindowsCallerBuildExit = [int]$case.BuildExit
        & {
            $reportPath = Join-Path $callerRoot 'native-coverage.cobertura.xml'
            $htmlPath = Join-Path $callerRoot 'native-coverage-html'
            foreach ($path in @($reportPath, $htmlPath)) {
                if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
            }
            if ($case.Stale) { Set-Content -LiteralPath $reportPath -Value $validXml }
            function Invoke-FakeNativeCoverageTool {
                $arguments = @($args)
                $global:WindowsCallerEvents.Add([pscustomobject]@{ Tool = 'coverage'; Arguments = $arguments })
                if ($arguments[0] -ceq 'instrument') {
                    Assert-Equal (Test-Path -LiteralPath $arguments[1] -PathType Leaf) $true 'build produced copied DLL before instrument'
                } elseif ($arguments[0] -ceq 'collect') {
                    Assert-Equal (Test-Path -LiteralPath $reportPath) $false "$($case.Name) removed previous evidence"
                    if ($null -ne $case.Xml) { Set-Content -LiteralPath $reportPath -Value $case.Xml }
                } else { throw "Unexpected coverage command: $arguments" }
                $global:LASTEXITCODE = 0
            }
            function dotnet { throw "Unexpected dotnet argument vector: $($args -join '|')" }
            function reportgenerator {
                $arguments = @($args)
                Assert-Equal ($arguments -join '|') (@("-reports:$reportPath", "-targetdir:$htmlPath", '-reporttypes:Html') -join '|') 'global reporter arguments'
                $global:WindowsCallerEvents.Add([pscustomobject]@{ Tool = 'reportgenerator'; Arguments = $arguments })
                New-Item -ItemType Directory -Path $htmlPath -Force | Out-Null
                Set-Content -LiteralPath (Join-Path $htmlPath 'index.html') -Value 'fresh HTML'
                $global:LASTEXITCODE = 0
            }
            $request = @{
                Target = (Join-Path $fixtureScripts 'native-coverage.ps1')
                Arguments = @(if ($case.Html) { '-HtmlReport' }; if ($case.Filter) { '-testfilter'; $case.Filter })
                WorkingDirectory = $callerRoot
                LogPath = (Join-Path $callerRoot 'native-fixture.log')
                DonePath = (Join-Path $callerRoot 'native-fixture.done')
                Environment = @{}
            }
            if ($case.Named) {
                & $request.Target -testfilter $case.Filter *> $request.LogPath
                $actualExit = $LASTEXITCODE
            } else {
                $actualExit = Invoke-CoverageTarget $request
            }
            $text = Get-Content -LiteralPath $request.LogPath -Raw
            Assert-Equal $actualExit ([int]$case.Exit) "$($case.Name) status"
            if ($case.Error) { Assert-Equal $text.Contains($case.Error) $true "$($case.Name) diagnostic" }
            Assert-Equal $text.Contains('=== Native Coverage Results ===') (-not $case.Exit) "$($case.Name) results gate"
            $expectedTools = @('build')
            if (-not $case.BuildExit) { $expectedTools += 'coverage', 'coverage' }
            if ($case.Html) { $expectedTools += 'reportgenerator' }
            Assert-Equal (($global:WindowsCallerEvents | ForEach-Object Tool) -join '|') ($expectedTools -join '|') "$($case.Name) tool sequence"
            if (-not $case.BuildExit -and -not $case.Stale) {
                $collectEvent = @($global:WindowsCallerEvents | Where-Object { $_.Tool -eq 'coverage' -and $_.Arguments[0] -ceq 'collect' })[0]
                if (-not $case.Filter) {
                    $expectedCollect = @(
                        'collect', '--settings', (Join-Path $callerRoot 'native-coverage.runsettings'),
                        '--output', $reportPath, '--output-format', 'cobertura', 'dotnet', 'test',
                        (Join-Path $callerRoot 'MFTLib.Tests/MFTLib.Tests.csproj'), '-p:', 'Platform=x64',
                        '--no-build', '-c', 'Debug', '--blame-hang-timeout', '15m', '--results-directory',
                        (Join-Path $callerRoot 'MFTLib.Tests/coverage-report/native-test-results')
                    )
                    $actualCollect = @($collectEvent.Arguments | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
                    Assert-Equal ($actualCollect -join '|') ($expectedCollect -join '|') "$($case.Name) collection arguments"
                }
                $collectTail = ($collectEvent.Arguments | Select-Object -Last 2) -join '|'
                $expectedTail = if ($case.Filter) { "--filter|$($case.Filter)" } else { "--results-directory|$(Join-Path $callerRoot 'MFTLib.Tests\coverage-report\native-test-results')" }
                Assert-Equal $collectTail $expectedTail "$($case.Name) collected test filter"
            }
        }
    }
}
finally {
    $global:LASTEXITCODE = $callerExitCode
    if ($savedEvents) { Set-Variable WindowsCallerEvents $savedEvents.Value -Scope Global }
    else { Remove-Variable WindowsCallerEvents -Scope Global -ErrorAction SilentlyContinue }
    if ($savedBuildExit) { Set-Variable WindowsCallerBuildExit $savedBuildExit.Value -Scope Global }
    else { Remove-Variable WindowsCallerBuildExit -Scope Global -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $callerRoot -Recurse -Force
}

# The offline assertion over a native Cobertura report: the empty report of issue 1067 must fail it.
$reportAssertionRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib native report ' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $reportAssertionRoot | Out-Null
try {
    & {
        . (Join-Path $PSScriptRoot 'native-coverage.ps1')
        $reportCases = @(
            @{ Name = 'empty report'; Error = 'Expected one MFTLibNative package'
               Xml = '<?xml version="1.0" encoding="utf-8"?><coverage line-rate="0" branch-rate="0" version="1" timestamp="0"><sources /><packages /></coverage>' },
            @{ Name = 'other package only'; Error = 'Expected one MFTLibNative package'
               Xml = '<coverage><packages><package name="Other" line-rate="1" branch-rate="1"><classes><class name="c"><lines><line number="1" hits="2" /></lines></class></classes></package></packages></coverage>' },
            @{ Name = 'package without covered lines'; Error = 'no covered lines'
               Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0" branch-rate="0"><classes><class name="c"><lines><line number="1" hits="0" /></lines></class></classes></package></packages></coverage>' },
            @{ Name = 'package with a covered line'; Covered = 1
               Xml = '<coverage><packages><package name="MFTLibNative" line-rate="0.5" branch-rate="0"><classes><class name="c"><lines><line number="1" hits="0" /><line number="2" hits="3" /></lines></class></classes></package></packages></coverage>' }
        )
        foreach ($reportCase in $reportCases) {
            $reportFile = Join-Path $reportAssertionRoot 'report.cobertura.xml'
            Set-Content -LiteralPath $reportFile -Value $reportCase.Xml
            if ($reportCase.Error) {
                Assert-Throws { Assert-NativeCoverageReport $reportFile } $reportCase.Error
            } else {
                $summary = Assert-NativeCoverageReport $reportFile
                Assert-Equal $summary.CoveredLineCount $reportCase.Covered "$($reportCase.Name) covered lines"
            }
        }
    }
} finally {
    Remove-Item -LiteralPath $reportAssertionRoot -Recurse -Force
}

[xml]$nativeRunsettings = Get-Content -LiteralPath (Join-Path $sourceRoot 'native-coverage.runsettings') -Raw
$dynamicInstrumentation = $nativeRunsettings.SelectSingleNode('/RunSettings/DataCollectionRunSettings/DataCollectors/DataCollector/Configuration/CodeCoverage/EnableDynamicNativeInstrumentation')
Assert-True ($null -ne $dynamicInstrumentation) 'native-coverage.runsettings declares EnableDynamicNativeInstrumentation'
Assert-Equal $dynamicInstrumentation.InnerText.Trim().ToLowerInvariant() 'false' 'native-coverage.runsettings disables dynamic native instrumentation'
$includedModulePaths = @(
    $nativeRunsettings.SelectNodes('/RunSettings/DataCollectionRunSettings/DataCollectors/DataCollector/Configuration/CodeCoverage/ModulePaths/Include/ModulePath') |
        ForEach-Object { $_.InnerText.Trim() }
)
Assert-True ($includedModulePaths -contains '.*MFTLibNative\.dll$') 'native-coverage.runsettings includes MFTLibNative.dll'

$releaseRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib release caller ' + [guid]::NewGuid().ToString('N'))
$releaseLocation = (Get-Location).Path
try {
    $fixtureScripts = Join-Path $releaseRoot 'scripts'
    New-Item -ItemType Directory -Path $fixtureScripts -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'release.ps1') -Destination $fixtureScripts
    Copy-Item -LiteralPath (Join-Path $sourceRoot 'Directory.Build.props') -Destination $releaseRoot
    Copy-Item -LiteralPath (Join-Path $sourceRoot 'CHANGELOG.md') -Destination $releaseRoot
    @'
param([string] $Configuration, [switch] $NativeOutputSupplied)
if ($Configuration -cne 'Release') { throw "Unexpected coverage configuration: $Configuration" }
Add-ReleaseEvent 'coverage'
Invoke-WindowsBuild -RepositoryRoot (Split-Path $PSScriptRoot) -Configuration $Configuration
exit 0
'@ | Set-Content -LiteralPath (Join-Path $fixtureScripts 'run-coverage.ps1')
    "Add-ReleaseEvent 'query-instrumentation'`nexit 0" | Set-Content -LiteralPath (Join-Path $fixtureScripts 'test-query-instrumentation.ps1')
    "Add-ReleaseEvent 'linux-native'`n'fixture-linux-library'" | Set-Content -LiteralPath (Join-Path $fixtureScripts 'build-linux-native.ps1')
    "function Get-WindowsMSBuild { 'Invoke-FakeReleaseMSBuild' }" | Set-Content -LiteralPath (Join-Path $fixtureScripts 'windows-tools.ps1')
    @'
function Assert-ReleasePackages { Add-ReleaseEvent 'validate-packages' }
function Assert-ReleaseSymbolPackages { Add-ReleaseEvent 'validate-symbols' }
'@ | Set-Content -LiteralPath (Join-Path $fixtureScripts 'Test-ReleasePackages.ps1')
    $releaseBootstrap = Join-Path $releaseRoot 'release-bootstrap.ps1'
    @'
param([string] $FixtureRoot, [string] $ProductionScripts, [int] $CleanExitCode)
$ErrorActionPreference = 'Stop'
. (Join-Path $ProductionScripts 'build-windows.ps1')
$env:MFTLIB_GITEA_REPOSITORY_URL = 'https://example.test/repository.git'
function Add-ReleaseEvent([string] $Name) {
    Add-Content -LiteralPath (Join-Path $FixtureRoot 'release-events.log') -Value $Name
}
function Invoke-FakeReleaseMSBuild {
    $arguments = @($args)
    if ($arguments -contains '-t:Clean') {
        $expected = @("$FixtureRoot\MFTLib.sln", '-t:Clean', '-p:Configuration=Release', '-p:Platform=x64', '-v:q', '-nologo')
        if (($arguments -join '|') -cne ($expected -join '|')) { throw "Unexpected release Clean arguments: $arguments" }
        Add-ReleaseEvent 'clean'
        $global:LASTEXITCODE = $CleanExitCode
    } elseif ($arguments -contains '-t:Build') {
        Add-ReleaseEvent $(if ($arguments[0] -like '*NativeParseDemo.vcxproj') { 'demo-build' } else { 'native-build' })
        $global:LASTEXITCODE = 0
    } elseif ($arguments -contains '-t:' -and $arguments -contains 'Pack') {
        [xml]$properties = Get-Content -LiteralPath (Join-Path $FixtureRoot 'Directory.Build.props')
        $version = $properties.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
        $packageName = if ($arguments[0] -like '*MFTLibTestExtensions.csproj') { 'MFTLib.TestExtensions' } else { 'MFTLib' }
        Add-ReleaseEvent "pack-$packageName"
        $packageDirectory = Join-Path (Split-Path $arguments[0]) 'bin/x64/Release'
        New-Item -ItemType Directory -Path $packageDirectory -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $packageDirectory "$packageName.$version.nupkg") -Value 'fixture'
        $global:LASTEXITCODE = 0
    } else { throw "Unexpected MSBuild operation: $arguments" }
}
function dotnet {
    $arguments = @($args)
    if ($arguments[0] -eq 'restore') {
        if ($arguments[1] -cne (Join-Path $FixtureRoot 'MFTLib.sln')) { throw "Unexpected release restore target: $($arguments[1])" }
        Add-ReleaseEvent 'restore'
    } elseif ($arguments[0] -eq 'build') {
        if ($arguments -notcontains '--no-restore') { throw 'Release managed build did not reuse restore' }
        Add-ReleaseEvent 'managed-build'
    } else { throw "Unexpected dotnet operation: $arguments" }
    $global:LASTEXITCODE = 0
}
function git {
    $arguments = @($args)
    if ($arguments[0] -eq 'rev-parse') { 'fixture-sha' }
    elseif ($arguments[0] -eq 'ls-remote') { "fixture-sha`trefs/heads/main" }
    $global:LASTEXITCODE = 0
}
function pwsh { Add-ReleaseEvent 'package-smoke'; $global:LASTEXITCODE = 0 }
& (Join-Path $FixtureRoot 'scripts/release.ps1') -DryRun
'@ | Set-Content -LiteralPath $releaseBootstrap
    foreach ($cleanExitCode in @(0, 23)) {
        $eventsPath = Join-Path $releaseRoot 'release-events.log'
        Remove-Item -LiteralPath $eventsPath -ErrorAction SilentlyContinue
        & (Get-Command pwsh -CommandType Application)[0].Source -NoProfile -File $releaseBootstrap $releaseRoot $PSScriptRoot $cleanExitCode *> (Join-Path $releaseRoot 'release-output.log')
        $actualExit = $LASTEXITCODE
        $events = if (Test-Path -LiteralPath $eventsPath) { @(Get-Content -LiteralPath $eventsPath) } else { @() }
        $releaseOutput = Get-Content -LiteralPath (Join-Path $releaseRoot 'release-output.log') -Raw
        if ($cleanExitCode) {
            Assert-Equal ($actualExit -ne 0) $true 'release Clean failure exits nonzero'
            $expected = @('clean')
        } else {
            Assert-Equal $actualExit 0 "release dry run with command doubles: $releaseOutput"
            $expected = @(
                'clean', 'coverage', 'restore', 'native-build', 'demo-build', 'managed-build',
                'query-instrumentation', 'linux-native', 'pack-MFTLib', 'pack-MFTLib.TestExtensions',
                'validate-packages', 'validate-symbols', 'package-smoke'
            )
        }
        Assert-Equal ($events -join '|') ($expected -join '|') "release Clean exit $cleanExitCode"
        Assert-Equal (Get-Location).Path $releaseLocation 'release build restores caller location'
    }
}
finally {
    Remove-Item -LiteralPath $releaseRoot -Recurse -Force
}

[xml]$nativeProject = Get-Content -LiteralPath (Join-Path $sourceRoot 'MFTLibNative/MFTLibNative.vcxproj') -Raw
Assert-Equal $nativeProject.SelectNodes("//*[local-name()='PostBuildEvent']").Count 0 'native project must not distribute managed outputs'
$debugGroup = $nativeProject.SelectSingleNode("//*[local-name()='ItemDefinitionGroup' and contains(@Condition, 'Debug|x64')]")
Assert-Equal $debugGroup.Link.Profile 'true' 'Debug native instrumentation uses PROFILE'
Assert-Equal $debugGroup.ClCompile.DebugInformationFormat 'ProgramDatabase' 'Debug native symbols use PDB'
$debugProperties = $nativeProject.SelectSingleNode("//*[local-name()='PropertyGroup' and contains(@Condition, 'Debug|x64') and *[local-name()='LinkIncremental']]")
Assert-Equal $debugProperties.LinkIncremental 'false' 'PROFILE disables incremental linking'
$solution = Get-Content -LiteralPath (Join-Path $sourceRoot 'MFTLib.sln') -Raw
Assert-Equal ([regex]::Matches($solution, 'ProjectSection\(ProjectDependencies\)').Count) 0 'project references own build ordering'
foreach ($relativeProject in @(
    'NativeParseDemo/NativeParseDemo.vcxproj',
    'MFTLib/MFTLib.csproj',
    'MFTLib.Tests/MFTLib.Tests.csproj',
    'SampleProgram.Direct/SampleProgram.Direct.csproj',
    'SampleProgram.Watch/SampleProgram.Watch.csproj',
    'Benchmark/Benchmark.csproj',
    'VolumeAccuracy/VolumeAccuracy.csproj'
)) {
    [xml]$project = Get-Content -LiteralPath (Join-Path $sourceRoot $relativeProject) -Raw
    $references = @($project.Project.ItemGroup.ProjectReference | Where-Object {
        $_.Include -eq '..\MFTLibNative\MFTLibNative.vcxproj'
    })
    Assert-Equal $references.Count 1 "$relativeProject retains native build ordering"
}
[xml]$testProject = Get-Content -LiteralPath (Join-Path $sourceRoot 'MFTLib.Tests/MFTLib.Tests.csproj') -Raw
$demoReference = $testProject.Project.ItemGroup.ProjectReference | Where-Object {
    $_.Include -eq '..\NativeParseDemo\NativeParseDemo.vcxproj'
}
Assert-Equal $demoReference.ReferenceOutputAssembly 'false' 'test project orders the demo build without referencing its output'

$sharedPropsName = 'MFTLibNative.Linux.props'
$sharedPropsPath = Join-Path $sourceRoot $sharedPropsName
Assert-Equal (Test-Path -LiteralPath $sharedPropsPath -PathType Leaf) $true 'shared Linux copy definition exists'

$callerSmokeArtifactsDirectory = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib caller smoke ' + [guid]::NewGuid().ToString('N'))
$hasOuterSmokeArtifactsDirectory = Test-Path Env:MFTLibSmokeArtifactsDirectory
$outerSmokeArtifactsDirectory = $env:MFTLibSmokeArtifactsDirectory
try {
    New-Item -ItemType Directory -Path $callerSmokeArtifactsDirectory | Out-Null
    $env:MFTLibSmokeArtifactsDirectory = $callerSmokeArtifactsDirectory

$fixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib native items ' + [guid]::NewGuid().ToString('N'))
try {
    New-Item -ItemType Directory -Path $fixtureRoot | Out-Null
    Copy-Item -LiteralPath (Join-Path $sourceRoot 'Directory.Build.props') -Destination $fixtureRoot
    Copy-Item -LiteralPath $sharedPropsPath -Destination $fixtureRoot
    Set-Content -LiteralPath (Join-Path $fixtureRoot 'AGENTS.md') -Value 'fixture document for the test project copy item'
    $projects = @('MFTLib/MFTLib.csproj', 'MFTLib.Tests/MFTLib.Tests.csproj')
    foreach ($relativeProject in $projects) {
        $destination = Join-Path $fixtureRoot $relativeProject
        New-Item -ItemType Directory -Path (Split-Path $destination) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $sourceRoot $relativeProject) -Destination $destination
    }
    $cases = @(
        @{ Name = 'absent'; HostIsWindows = 'false'; Sources = @(); Expected = '' },
        @{ Name = 'ordinary'; HostIsWindows = 'false'; Sources = @('linux'); Expected = 'linux' },
        @{ Name = 'coverage'; HostIsWindows = 'false'; Sources = @('linux-coverage'); Expected = 'linux-coverage' },
        @{ Name = 'coverage-wins'; HostIsWindows = 'false'; Sources = @('linux', 'linux-coverage'); Expected = 'linux-coverage' },
        @{ Name = 'release-flavor'; HostIsWindows = 'false'; Flavor = 'Release'; Sources = @('linux', 'linux-coverage'); Expected = 'linux' },
        @{ Name = 'release-flavor-no-release'; HostIsWindows = 'false'; Flavor = 'Release'; Sources = @('linux-coverage'); Expected = '' },
        @{ Name = 'coverage-flavor'; HostIsWindows = 'false'; Flavor = 'Coverage'; Sources = @('linux', 'linux-coverage'); Expected = 'linux-coverage' },
        @{ Name = 'windows'; HostIsWindows = 'true'; Sources = @('linux', 'linux-coverage'); Expected = '' }
    )
    foreach ($case in $cases) {
        $buildDirectory = Join-Path $fixtureRoot 'build'
        if (Test-Path -LiteralPath $buildDirectory) { Remove-Item -LiteralPath $buildDirectory -Recurse -Force }
        foreach ($sourceDirectory in $case.Sources) {
            $directory = Join-Path $buildDirectory $sourceDirectory
            New-Item -ItemType Directory -Path $directory -Force | Out-Null
            Set-Content -LiteralPath (Join-Path $directory 'libMFTLibNative.so') -Value $case.Name
        }
        foreach ($relativeProject in $projects) {
            $projectPath = Join-Path $fixtureRoot $relativeProject
            $msbuildArguments = @($projectPath, '-nologo', '-verbosity:quiet', '-getItem:None', "-p:MFTLibHostIsWindows=$($case.HostIsWindows)",
                '-p:ImportDirectoryBuildTargets=false', '-p:MFTLibSmokeArtifactsDirectory=')
            if ($case.Flavor) { $msbuildArguments += "-p:MFTLibNativeLinuxFlavor=$($case.Flavor)" }
            $output = & dotnet msbuild @msbuildArguments
            if ($LASTEXITCODE -ne 0) { throw "MSBuild evaluation failed: $relativeProject / $($case.Name)" }
            $evaluation = ($output -join [Environment]::NewLine) | ConvertFrom-Json
            $items = @($evaluation.Items.None | Where-Object { $_.Link -eq 'libMFTLibNative.so' })
            $label = "$relativeProject / $($case.Name)"
            $expectedCount = if ($case.Expected) { 1 } else { 0 }
            Assert-Equal $items.Count $expectedCount "$label selected library count"
            if ($expectedCount -eq 1) {
                $expectedPath = [IO.Path]::GetFullPath((Join-Path $fixtureRoot "build/$($case.Expected)/libMFTLibNative.so"))
                Assert-Equal $items[0].FullPath $expectedPath "$label selected source"
                Assert-Equal $items[0].CopyToOutputDirectory 'Always' "$label output policy"
                Assert-Equal $items[0].DefiningProjectFullPath (Join-Path $fixtureRoot $sharedPropsName) "$label shared owner"
            }
        }
    }

    # Copy content: a selected library that is OLDER than the library already in the output must still replace it
    # (Coverage-to-Release leaves the coverage build in bin, Release-to-Coverage leaves the release build).
    $switches = @(
        @{ Name = 'coverage-to-release'; Flavor = 'Release'; Selected = 'linux'; Previous = 'linux-coverage' },
        @{ Name = 'release-to-coverage'; Flavor = 'Coverage'; Selected = 'linux-coverage'; Previous = 'linux' }
    )
    foreach ($switch in $switches) {
        foreach ($relativeProject in $projects) {
            $buildDirectory = Join-Path $fixtureRoot 'build'
            if (Test-Path -LiteralPath $buildDirectory) { Remove-Item -LiteralPath $buildDirectory -Recurse -Force }
            foreach ($sourceDirectory in @('linux', 'linux-coverage')) {
                $directory = Join-Path $buildDirectory $sourceDirectory
                New-Item -ItemType Directory -Path $directory -Force | Out-Null
                $source = Join-Path $directory 'libMFTLibNative.so'
                Set-Content -LiteralPath $source -Value "source-$sourceDirectory" -NoNewline
                (Get-Item -LiteralPath $source).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(-2)
            }
            $outputDirectory = Join-Path $fixtureRoot "output/$($switch.Name)/"
            New-Item -ItemType Directory -Path $outputDirectory -Force | Out-Null
            $existing = Join-Path $outputDirectory 'libMFTLibNative.so'
            Set-Content -LiteralPath $existing -Value "source-$($switch.Previous)" -NoNewline
            (Get-Item -LiteralPath $existing).LastWriteTimeUtc = [DateTime]::UtcNow.AddHours(1)
            $projectPath = Join-Path $fixtureRoot $relativeProject
            $copyOutput = & dotnet msbuild $projectPath -nologo -verbosity:quiet -restore '-p:MFTLibHostIsWindows=false' "-p:MFTLibNativeLinuxFlavor=$($switch.Flavor)" `
                "-p:OutDir=$outputDirectory" '-p:ImportDirectoryBuildTargets=false' '-p:MFTLibSmokeArtifactsDirectory=' `
                '-t:GetCopyToOutputDirectoryItems;_CopyOutOfDateSourceItemsToOutputDirectoryAlways;_CopyOutOfDateSourceItemsToOutputDirectory' |
                Out-String
            if ($LASTEXITCODE -ne 0) { throw "MSBuild copy failed: $relativeProject / $($switch.Name)`n$copyOutput" }
            Assert-Equal (Get-Content -LiteralPath $existing -Raw) "source-$($switch.Selected)" "$relativeProject / $($switch.Name) copied content"
        }
    }
}
finally {
    if (Test-Path -LiteralPath $fixtureRoot) { Remove-Item -LiteralPath $fixtureRoot -Recurse -Force }
}

$projectPaths = @(& git -C $sourceRoot ls-files -- '*.csproj' '*.vcxproj')
if ($LASTEXITCODE -ne 0 -or $projectPaths.Count -eq 0) {
    throw 'Cannot enumerate tracked project files for the platform contract'
}
foreach ($relativePath in @('MFTLib.sln', 'Directory.Build.props') + $projectPaths) {
    $text = Get-Content -LiteralPath (Join-Path $sourceRoot $relativePath) -Raw
    if ($text -match '\b(?:x86|Win32)\b') {
        throw "$relativePath declares an unsupported x86/Win32 configuration"
    }
    if ($relativePath -eq 'Directory.Build.props' -or $relativePath -like 'scripts/*.csproj') {
        [xml] $project = $text
        $platforms = @($project.SelectNodes('/Project/PropertyGroup/Platforms'))
        Assert-Equal $platforms.Count 1 "$relativePath platform declaration count"
        Assert-Equal $platforms[0].InnerText 'x64' "$relativePath supported platforms"
    }
}
$solutionText = Get-Content -LiteralPath (Join-Path $sourceRoot 'MFTLib.sln') -Raw
$solutionSection = [regex]::Match(
    $solutionText,
    '(?s)GlobalSection\(SolutionConfigurationPlatforms\) = preSolution(.*?)EndGlobalSection'
)
Assert-Equal $solutionSection.Success $true 'solution configuration section exists'
$solutionConfigurations = @(
    $solutionSection.Groups[1].Value -split '\r?\n' |
        ForEach-Object { $_.Trim() } | Where-Object { $_ }
)
Assert-Equal ($solutionConfigurations -join ';') `
    'Debug|x64 = Debug|x64;Release|x64 = Release|x64' 'solution platforms'
[xml] $nativeProject = Get-Content -LiteralPath (
    Join-Path $sourceRoot 'MFTLibNative/MFTLibNative.vcxproj'
) -Raw
$nativeConfigurations = @(
    $nativeProject.SelectNodes("//*[local-name()='ProjectConfiguration']") |
        ForEach-Object { $_.GetAttribute('Include') }
)
Assert-Equal ($nativeConfigurations -join ';') `
    'Debug|x64;Release|x64' 'native platforms'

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

Write-Host 'Windows build regression tests passed.'
