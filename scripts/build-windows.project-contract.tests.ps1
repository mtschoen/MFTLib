# The project and platform contract cases of build-windows.tests.ps1: native project settings, build ordering references and the x64-only platform declarations.
# Dot-sourced from build-windows.tests.ps1; it uses that script's Assert-Equal, Assert-True and $sourceRoot, and defines $sharedPropsName and $sharedPropsPath for the native items cases.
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
