# One regression entry point owns Windows build/discovery callers and the existing project-output contracts.
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/build-windows.ps1"

function Assert-Equal($Actual, $Expected, [string] $Label) {
    if ($Actual -cne $Expected) { throw "$Label`: expected $Expected, got $Actual" }
}

function Assert-Throws([scriptblock] $Action, [string] $Message) {
    $caught = $false
    try { & $Action | Out-Null } catch {
        $caught = $true
        if (-not $_.Exception.Message.Contains($Message)) { throw }
    }
    if (-not $caught) { throw "Expected failure containing: $Message" }
}

function Get-ScriptSection([string] $Path, [string] $Start, [string] $End = '') {
    $text = Get-Content -LiteralPath $Path -Raw
    $startIndex = $text.IndexOf($Start, [StringComparison]::Ordinal)
    if ($startIndex -lt 0) { throw "Missing section start in ${Path}: $Start" }
    $endIndex = if ($End) {
        $text.IndexOf($End, $startIndex + $Start.Length, [StringComparison]::Ordinal)
    } else { $text.Length }
    if ($endIndex -le $startIndex) { throw "Missing section end in ${Path}: $End" }
    return $text.Substring($startIndex, $endIndex - $startIndex)
}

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
$callers = @(
    @{ Path = 'scripts/run-coverage.ps1'; Invocation = '& "$PSScriptRoot/build-windows.ps1" -Configuration $Configuration' },
    @{ Path = 'scripts/run-tests.ps1'; Invocation = '& "$PSScriptRoot/build-windows.ps1" -NativeOutputSupplied:$NativeOutputSupplied' },
    @{ Path = 'init.ps1'; Invocation = '& "$RepositoryRoot/scripts/build-windows.ps1" -Configuration Release -NoRestore' },
    @{ Path = '.gitea/workflows/aislop.yml'; Invocation = '& "$env:GITHUB_WORKSPACE/scripts/build-windows.ps1" -Configuration Release' },
    @{ Path = 'scripts/native-coverage.ps1'; Invocation = '& "$PSScriptRoot/build-windows.ps1" -Configuration Debug' }
)
foreach ($caller in $callers) {
    $text = Get-Content -LiteralPath (Join-Path $sourceRoot $caller.Path) -Raw
    if (-not $text.Contains($caller.Invocation)) {
        throw "$($caller.Path) must delegate to the shared Windows build"
    }
    if ($text -match '(?im)^\s*(?:&\s+)?\$msbuild\b|^\s*(?:&\s+)?dotnet\s+build\b|\$managedProjects\s*=') {
        throw "$($caller.Path) still owns a duplicate build recipe"
    }
}

. "$PSScriptRoot/coverage-child.ps1"
$nativeBody = Get-ScriptSection (Join-Path $PSScriptRoot 'native-coverage.ps1') '$coverageTool ='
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
            $TestFilter = 'CallerScopeOnly'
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

$tokens = $null
$parseErrors = $null
$nativeSyntax = [Management.Automation.Language.Parser]::ParseInput($nativeBody, [ref]$tokens, [ref]$parseErrors)
Assert-Equal $parseErrors.Count 0 'native coverage parses'
$collectCommands = @($nativeSyntax.FindAll({
    param($node)
    $node -is [Management.Automation.Language.CommandAst] -and
        $node.CommandElements.Count -gt 1 -and
        $node.CommandElements[0].Extent.Text -ceq '$coverageTool' -and
        $node.CommandElements[1].Extent.Text -ceq 'collect'
}, $true))
Assert-Equal $collectCommands.Count 1 'one coverage collection command'
Assert-Equal (($collectCommands[0].CommandElements | ForEach-Object { $_.Extent.Text }) -join '|') `
    '$coverageTool|collect|--settings|$settings|--output|$coberturaOutput|--output-format|cobertura|--|dotnet|test|$testProject|-p:|Platform=x64|--no-build|-c|Debug|--blame-hang-timeout|15m|--results-directory|$resultsDirectory|@filterArguments' 'native collect executable tokens'
Assert-Equal $collectCommands[0].Extent.Text.Contains('-p:Platform=x64 --no-build -c Debug --blame-hang-timeout 15m --results-directory $resultsDirectory @filterArguments') $true 'native platform argument remains contiguous'
$htmlCommands = @($nativeSyntax.FindAll({
    param($node)
    $node -is [Management.Automation.Language.CommandAst] -and
        $node.GetCommandName() -ceq 'reportgenerator'
}, $true))
Assert-Equal $htmlCommands.Count 1 'one HTML tool command'
Assert-Equal (($htmlCommands[0].CommandElements | ForEach-Object { $_.Extent.Text }) -join '|') `
    'reportgenerator|"-reports:$coberturaOutput"|"-targetdir:$htmlOutput"|"-reporttypes:Html"' 'HTML executable tokens'

$discoveryCallers = @(
    @{ Path = 'scripts/build-windows.ps1'; Import = '. "$PSScriptRoot/windows-tools.ps1"' },
    @{ Path = 'init.ps1'; Import = '. "$PSScriptRoot/scripts/windows-tools.ps1"' },
    @{ Path = 'scripts/native-coverage.ps1'; Import = '. "$PSScriptRoot/windows-tools.ps1"' },
    @{ Path = 'scripts/release.ps1'; Import = '. "$PSScriptRoot/windows-tools.ps1"' },
    @{ Path = 'scripts/Test-ReleasePackages.ps1'; Import = '. "$PSScriptRoot/windows-tools.ps1"' }
)
foreach ($caller in $discoveryCallers) {
    $text = Get-Content -LiteralPath (Join-Path $sourceRoot $caller.Path) -Raw
    Assert-Equal $text.Contains($caller.Import) $true "$($caller.Path) imports shared discovery"
    Assert-Equal ($text -match 'vswhere|Microsoft Visual Studio[/\\]|function Get-WindowsMSBuild') $false "$($caller.Path) delegates discovery"
}
$releaseText = Get-Content -LiteralPath (Join-Path $sourceRoot 'scripts/release.ps1') -Raw
Assert-Equal $releaseText.Contains('$msbuild = Get-WindowsMSBuild') $true 'release selects shared MSBuild'
Assert-Equal ([regex]::Matches($releaseText, '(?m)^& \$msbuild .* -t:Pack ').Count) 2 'both packs retain shared MSBuild'
$preflightText = Get-Content -LiteralPath (Join-Path $sourceRoot 'tools/ci-preflight.sh') -Raw
Assert-Equal $preflightText.Contains('build-script) pwsh -NoProfile -File scripts/build-windows.tests.ps1 ;;') $true 'preflight retains build regression gate'

$releasePreparation = Get-ScriptSection (Join-Path $PSScriptRoot 'release.ps1') `
    '# --- Clean' '# --- Build the linux-x64 native library ---'
$releaseRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib release caller ' + [guid]::NewGuid().ToString('N'))
$savedReleaseEvents = Get-Variable WindowsReleaseEvents -Scope Global -ErrorAction SilentlyContinue | Select-Object Name, Value
$releaseExitCode = $global:LASTEXITCODE
$releaseLocation = (Get-Location).Path
try {
    New-Item -ItemType Directory -Path (Join-Path $releaseRoot 'scripts') -Force | Out-Null
    @'
param([string] $Configuration)
if ($Configuration -cne 'Release') { throw "Unexpected coverage configuration: $Configuration" }
$global:WindowsReleaseEvents.Add('coverage')
Invoke-WindowsBuild -RepositoryRoot (Split-Path $PSScriptRoot) -Configuration $Configuration
exit 0
'@ | Set-Content -LiteralPath (Join-Path $releaseRoot 'scripts/run-coverage.ps1')
    @'
[CmdletBinding()]
param()
$global:WindowsReleaseEvents.Add('query-instrumentation')
exit 0
'@ | Set-Content -LiteralPath (Join-Path $releaseRoot 'scripts/test-query-instrumentation.ps1')
    foreach ($cleanExitCode in @(0, 23)) {
        $global:WindowsReleaseEvents = [Collections.Generic.List[string]]::new()
        & {
            $fixtureScripts = Join-Path $releaseRoot 'scripts'
            $repoRoot = $releaseRoot
            $releaseInvocation = [scriptblock]::Create('$PSScriptRoot = $fixtureScripts' + "`n" + $releasePreparation)
            function Get-WindowsMSBuild { return 'Invoke-FakeReleaseMSBuild' }
            function Invoke-FakeReleaseMSBuild {
                $arguments = @($args)
                if ($arguments -contains '-t:Clean') {
                    Assert-Equal ($arguments -join '|') `
                        (@("$repoRoot\MFTLib.sln", '-t:Clean', '-p:Configuration=Release', '-p:Platform=x64', '-v:q', '-nologo') -join '|') 'release clean arguments'
                    $global:WindowsReleaseEvents.Add('clean')
                    $global:LASTEXITCODE = $cleanExitCode
                } elseif ($arguments -contains '-t:Build') {
                    $global:WindowsReleaseEvents.Add($(if ($arguments[0] -like '*NativeParseDemo.vcxproj') { 'demo-build' } else { 'native-build' }))
                    $global:LASTEXITCODE = 0
                } else { throw "Unexpected MSBuild operation: $arguments" }
            }
            function dotnet {
                $arguments = @($args)
                if ($arguments[0] -eq 'restore') {
                    Assert-Equal $arguments[1] (Join-Path $releaseRoot 'MFTLib.sln') 'release restore target'
                    $global:WindowsReleaseEvents.Add('restore')
                } elseif ($arguments[0] -eq 'build') {
                    Assert-Equal ($arguments -contains '--no-restore') $true 'release managed build reuses restore'
                    $global:WindowsReleaseEvents.Add('managed-build')
                } else { throw "Unexpected dotnet operation: $arguments" }
                $global:LASTEXITCODE = 0
            }
            if ($cleanExitCode) {
                Assert-Throws { & $releaseInvocation } 'exited with code 23'
            } else {
                & $releaseInvocation
            }
        }
        $expected = if ($cleanExitCode) { @('clean') } else {
            @('clean', 'coverage', 'restore', 'native-build', 'demo-build') + @('managed-build') + @('query-instrumentation')
        }
        Assert-Equal ($global:WindowsReleaseEvents -join '|') ($expected -join '|') "release Clean exit $cleanExitCode"
        Assert-Equal (Get-Location).Path $releaseLocation 'release build restores caller location'
    }
}
finally {
    $global:LASTEXITCODE = $releaseExitCode
    if ($savedReleaseEvents) { Set-Variable WindowsReleaseEvents $savedReleaseEvents.Value -Scope Global }
    else { Remove-Variable WindowsReleaseEvents -Scope Global -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $releaseRoot -Recurse -Force
}

$workflow = Get-Content -LiteralPath (Join-Path $sourceRoot '.gitea/workflows/test.yml') -Raw
if (-not $workflow.Contains('run: pwsh -NoProfile -File scripts/build-windows.tests.ps1')) {
    throw 'Windows CI must run the build regression script'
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

$linuxInit = Get-Content -LiteralPath (Join-Path $sourceRoot 'init.sh') -Raw
$managedBuild = 'dotnet build "$ROOT/MFTLib.Tests/MFTLib.Tests.csproj" -c Release -p:Platform=x64'
if (-not $linuxInit.Contains($managedBuild)) {
    throw 'init.sh --build must select Release/x64 for the managed build'
}

. "$PSScriptRoot/test-query-instrumentation.ps1"
$companionFixtureRoot = Join-Path ([IO.Path]::GetTempPath()) ('MFTLib query companion ' + [guid]::NewGuid().ToString('N'))
$savedCompanionCommand = (Get-Item Function:Invoke-QueryInstrumentationCommand).ScriptBlock
$hasSavedSmokeArtifactsDirectory = Test-Path Env:MFTLibSmokeArtifactsDirectory
$savedSmokeArtifactsDirectory = $env:MFTLibSmokeArtifactsDirectory
try {
    Remove-Item Env:MFTLibSmokeArtifactsDirectory -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $companionFixtureRoot | Out-Null
    $trxFixturePath = Join-Path $companionFixtureRoot 'fixture.trx'
    Assert-Throws { Assert-QueryInstrumentationTrx -TrxPath $trxFixturePath } 'TRX not found'

    foreach ($malformed in @('<broken', '<Root/>', '<TestRun/>')) {
        Set-Content -LiteralPath $trxFixturePath -Value $malformed
        Assert-Throws { Assert-QueryInstrumentationTrx -TrxPath $trxFixturePath } 'Malformed query instrumentation TRX'
    }

    foreach ($invalidCounter in @(
        @{ Xml = '<TestRun><ResultSummary><Counters total="22" passed="22" failed="0" notExecuted="0"/></ResultSummary></TestRun>'; Message = 'below the required 23' },
        @{ Xml = '<TestRun><ResultSummary><Counters total="24" passed="23" failed="1" notExecuted="0"/></ResultSummary></TestRun>'; Message = 'failed test(s)' },
        @{ Xml = '<TestRun><ResultSummary><Counters total="24" passed="23" failed="0" notExecuted="1"/></ResultSummary></TestRun>'; Message = 'skipped test(s)' },
        @{ Xml = '<TestRun><Results><UnitTestResult outcome="NotExecuted"/></Results><ResultSummary><Counters total="24" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>'; Message = 'skipped test(s)' },
        @{ Xml = '<TestRun><ResultSummary><Counters total="24" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>'; Message = 'does not equal passed' },
        @{ Xml = '<TestRun><ResultSummary><Counters total="bad" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>'; Message = 'invalid' }
    )) {
        Set-Content -LiteralPath $trxFixturePath -Value $invalidCounter.Xml
        Assert-Throws { Assert-QueryInstrumentationTrx -TrxPath $trxFixturePath } $invalidCounter.Message
    }

    Set-Content -LiteralPath $trxFixturePath -Value '<TestRun><ResultSummary><Counters total="23" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>'
    $validCounts = Assert-QueryInstrumentationTrx -TrxPath $trxFixturePath
    Assert-Equal $validCounts.Passed 23 'valid TRX passed count'
    Assert-Equal $validCounts.Total 23 'valid TRX total count'

    # Orchestration and native SHA-256 verification of the Windows companion vectors without spawning test hosts.
    $companionCalls = [Collections.Generic.List[string]]::new()
    $writeCompanionTrx = $true
    Set-Item Function:Invoke-QueryInstrumentationCommand {
        param([string] $FilePath, [string[]] $Arguments)
        $script:companionCalls.Add("$FilePath $($Arguments -join ' ')")
        if ($Arguments[0] -ceq 'test') {
            $resultsIndex = [Array]::IndexOf($Arguments, '--results-directory')
            $resultsDirectory = Join-Path (Get-Location).Path $Arguments[$resultsIndex + 1]
            $expectedTrx = Join-Path $resultsDirectory 'query-instrumentation.trx'
            Assert-Equal (Test-Path -LiteralPath $expectedTrx) $false 'companion deleted stale TRX before dotnet test'
            if ($script:writeCompanionTrx) {
                New-Item -ItemType Directory -Path $resultsDirectory -Force | Out-Null
                Set-Content -LiteralPath $expectedTrx -Value '<TestRun><ResultSummary><Counters total="23" passed="23" failed="0" notExecuted="0"/></ResultSummary></TestRun>'
            }
        }
    }

    $staleWindowsTrx = Join-Path $companionFixtureRoot 'MFTLib.Tests/coverage-report/query-instrumentation.trx'
    New-Item -ItemType Directory -Path (Split-Path $staleWindowsTrx) -Force | Out-Null
    Copy-Item -LiteralPath $trxFixturePath -Destination $staleWindowsTrx
    Assert-Throws { Invoke-QueryInstrumentationTests -RepositoryRoot $companionFixtureRoot } 'Windows native library was not found'
    Assert-Equal (Test-Path -LiteralPath $staleWindowsTrx) $false 'missing native prerequisite clears stale TRX'
    $windowsNativeDirectory = Join-Path $companionFixtureRoot 'x64/Release'
    New-Item -ItemType Directory -Path $windowsNativeDirectory -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $windowsNativeDirectory 'MFTLibNative.dll') -Value 'windows-native-dll' -NoNewline
    Set-Content -LiteralPath (Join-Path $windowsNativeDirectory 'MFTLibNative.pdb') -Value 'windows-native-pdb' -NoNewline
    foreach ($projectName in @('MFTLib', 'MFTLibTestExtensions', 'SampleProgram.Direct', 'SampleProgram.Watch', 'Benchmark', 'VolumeAccuracy', 'MFTLib.Tests')) {
        $projectOut = Join-Path $companionFixtureRoot "artifacts/query-tests/$projectName/bin/x64/Release/net10.0"
        New-Item -ItemType Directory -Path $projectOut -Force | Out-Null
        Set-Content -LiteralPath (Join-Path $projectOut 'MFTLibNative.dll') -Value 'windows-native-dll' -NoNewline
        Set-Content -LiteralPath (Join-Path $projectOut 'MFTLibNative.pdb') -Value 'windows-native-pdb' -NoNewline
    }
    Copy-Item -LiteralPath $trxFixturePath -Destination $staleWindowsTrx

    $companionCalls.Clear()
    $windowsResult = Invoke-QueryInstrumentationTests -RepositoryRoot $companionFixtureRoot 6>$null
    Assert-Equal $windowsResult.Passed 23 'Windows companion passed count'
    Assert-Equal $companionCalls.Count 2 'Windows companion command count'
    Assert-Equal $companionCalls[0] 'dotnet restore MFTLib.Tests/MFTLib.Tests.csproj --locked-mode -p:QueryTestInstrumentation=true -p:Platform=x64 -p:Configuration=Release' 'Windows companion restore vector'
    Assert-Equal $companionCalls[1] 'dotnet test MFTLib.Tests/MFTLib.Tests.csproj --no-restore -p:QueryTestInstrumentation=true -p:Platform=x64 -p:Configuration=Release -p:CollectCoverage=false --filter TestCategory=QueryInstrumentation --environment MFTLIB_EXPECT_QUERY_TESTS=1 --results-directory MFTLib.Tests/coverage-report --logger trx;LogFileName=query-instrumentation.trx' 'Windows companion test vector'

    $writeCompanionTrx = $false
    Assert-Throws { Invoke-QueryInstrumentationTests -RepositoryRoot $companionFixtureRoot 6>$null } 'TRX not found'
    $writeCompanionTrx = $true

    Set-Content -LiteralPath (Join-Path $companionFixtureRoot 'artifacts/query-tests/MFTLib.Tests/bin/x64/Release/net10.0/MFTLibNative.dll') -Value 'tampered' -NoNewline
    Assert-Throws { Invoke-QueryInstrumentationTests -RepositoryRoot $companionFixtureRoot 6>$null } 'SHA-256 mismatch'

    Set-Content -LiteralPath (Join-Path $companionFixtureRoot 'artifacts/query-tests/MFTLib.Tests/bin/x64/Release/net10.0/MFTLibNative.dll') -Value 'windows-native-dll' -NoNewline

    Rename-Item (Join-Path $companionFixtureRoot 'artifacts') 'private artifacts'
    Assert-QueryInstrumentationNativeOutputs -RepositoryRoot $companionFixtureRoot -SmokeArtifactsDirectory 'private artifacts' -VerifyCopies

    # Evaluate all seven managed projects under QueryTestInstrumentation=false/true, with and without MFTLibSmokeArtifactsDirectory,
    # and check the pack, publish and non-boolean/host target guards in Directory.Build.targets.
    $managedGraph = @(
        'MFTLib/MFTLib.csproj',
        'MFTLibTestExtensions/MFTLibTestExtensions.csproj',
        'SampleProgram.Direct/SampleProgram.Direct.csproj',
        'SampleProgram.Watch/SampleProgram.Watch.csproj',
        'Benchmark/Benchmark.csproj',
        'VolumeAccuracy/VolumeAccuracy.csproj',
        'MFTLib.Tests/MFTLib.Tests.csproj'
    )
    $smokeOverride = Join-Path $companionFixtureRoot 'smoke-override'
    foreach ($relativeProject in $managedGraph) {
        $projectFile = Join-Path $sourceRoot $relativeProject
        $projectName = [IO.Path]::GetFileNameWithoutExtension($relativeProject)
        $shippingJson = (& dotnet msbuild $projectFile -nologo -verbosity:quiet -p:Configuration=Release -p:Platform=x64 `
            -getProperty:QueryTestInstrumentation,BaseOutputPath,DefineConstants) -join "`n"
        if ($LASTEXITCODE -ne 0) { throw "Shipping evaluation failed: $relativeProject" }
        $shippingProperties = ($shippingJson | ConvertFrom-Json).Properties
        Assert-Equal $shippingProperties.QueryTestInstrumentation 'false' "$relativeProject default QueryTestInstrumentation"
        Assert-Equal $shippingProperties.DefineConstants.Contains('QUERY_TEST_INSTRUMENTATION') $false "$relativeProject shipping defines"

        $overrideArgument = if ($projectName -ceq 'SampleProgram.Watch') { [IO.Path]::GetRelativePath($sourceRoot, $smokeOverride) } else { $smokeOverride }
        foreach ($smokeRoot in @('', $overrideArgument)) {
            $evaluationArguments = @($projectFile, '-nologo', '-verbosity:quiet', '-p:QueryTestInstrumentation=true', '-p:Configuration=Release', '-p:Platform=x64',
                '-getProperty:BaseOutputPath,BaseIntermediateOutputPath,MSBuildProjectExtensionsPath,NuspecOutputPath,DefineConstants,DefaultItemExcludes')
            $expectsDefine = $projectName -in @('MFTLib', 'MFTLib.Tests')
            if ($smokeRoot) {
                $evaluationArguments += "-p:MFTLibSmokeArtifactsDirectory=$smokeRoot"
                $evaluationArguments += '-p:DefineConstants=CALLER_SYMBOL'
            }
            $instrumentedJson = (& dotnet msbuild @evaluationArguments) -join "`n"
            if ($LASTEXITCODE -ne 0) { throw "Instrumented evaluation failed: $relativeProject ($smokeRoot)" }
            $instrumentedProperties = ($instrumentedJson | ConvertFrom-Json).Properties
            $expectedPrefix = if ($smokeRoot) {
                ($smokeOverride.Replace('\', '/').TrimEnd('/') + "/query-tests/$projectName/")
            } else {
                "$sourceRoot\artifacts/query-tests/$projectName/"
            }
            Assert-Equal $instrumentedProperties.BaseOutputPath "${expectedPrefix}bin/" "$relativeProject BaseOutputPath ($smokeRoot)"
            Assert-Equal $instrumentedProperties.BaseIntermediateOutputPath "${expectedPrefix}obj/" "$relativeProject BaseIntermediateOutputPath ($smokeRoot)"
            Assert-Equal $instrumentedProperties.MSBuildProjectExtensionsPath "${expectedPrefix}obj/" "$relativeProject MSBuildProjectExtensionsPath ($smokeRoot)"
            Assert-Equal $instrumentedProperties.NuspecOutputPath "${expectedPrefix}nuspec/" "$relativeProject NuspecOutputPath ($smokeRoot)"
            $definedTokens = @($instrumentedProperties.DefineConstants -split ';' | Where-Object { $_ })
            if ($smokeRoot) {
                Assert-Equal ($definedTokens -ccontains 'CALLER_SYMBOL') $true "$relativeProject retains caller symbol"
            }
            Assert-Equal ($definedTokens -contains 'QUERY_TEST_INSTRUMENTATION') $expectsDefine "$relativeProject QUERY_TEST_INSTRUMENTATION define"
            if ($projectName -ceq 'SampleProgram.Watch') {
                Assert-Equal ($definedTokens -contains 'SAMPLE_WATCH') $true 'SampleProgram.Watch retains SAMPLE_WATCH'
            }
        }
    }

    $PSNativeCommandUseErrorActionPreference = $false
    $invalidValueOutput = (& dotnet msbuild (Join-Path $sourceRoot 'MFTLib/MFTLib.csproj') -t:ValidateQueryTestInstrumentation -p:QueryTestInstrumentation=1 -nologo 2>&1) | Out-String
    Assert-Equal ($LASTEXITCODE -ne 0) $true 'non-boolean QueryTestInstrumentation fails'
    Assert-Equal $invalidValueOutput.Contains("QueryTestInstrumentation must be 'true' or 'false'") $true 'non-boolean diagnostic'

    $symbolGuardOutput = (& dotnet msbuild (Join-Path $sourceRoot 'MFTLibTestExtensions/MFTLibTestExtensions.csproj') -t:RejectQueryTestInstrumentationPackOrPublish '-p:DefineConstants=TRACE%3BQUERY_TEST_INSTRUMENTATION' -nologo 2>&1) | Out-String
    Assert-Equal ($LASTEXITCODE -ne 0) $true 'RejectQueryTestInstrumentationPackOrPublish rejects exact symbol'
    Assert-Equal $symbolGuardOutput.Contains('symbol QUERY_TEST_INSTRUMENTATION in DefineConstants is forbidden') $true 'symbol pack/publish diagnostic'

    $similarTokenOutput = (& dotnet msbuild (Join-Path $sourceRoot 'MFTLibTestExtensions/MFTLibTestExtensions.csproj') -t:RejectQueryTestInstrumentationPackOrPublish '-p:DefineConstants=TRACE%3BNOT_QUERY_TEST_INSTRUMENTATION%3Bquery_test_instrumentation' -nologo 2>&1) | Out-String
    Assert-Equal $LASTEXITCODE 0 "similar nonmatching define tokens must pass: $similarTokenOutput"
}
finally {
    if ($hasSavedSmokeArtifactsDirectory) {
        $env:MFTLibSmokeArtifactsDirectory = $savedSmokeArtifactsDirectory
    } else {
        Remove-Item Env:MFTLibSmokeArtifactsDirectory -ErrorAction SilentlyContinue
    }
    Set-Item Function:Invoke-QueryInstrumentationCommand $savedCompanionCommand
    if (Test-Path -LiteralPath $companionFixtureRoot) {
        Remove-Item -LiteralPath $companionFixtureRoot -Recurse -Force
    }
}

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

Write-Host 'Windows build regression tests passed.'
