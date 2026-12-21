# The release dry-run cases of build-windows.tests.ps1: release.ps1 against command doubles, with a passing and a failing Clean.
# Dot-sourced from build-windows.tests.ps1; it uses that script's Assert-Equal and $sourceRoot.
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
