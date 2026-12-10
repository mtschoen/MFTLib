# The query-instrumentation companion cases of build-windows.tests.ps1: its TRX, counter, project-wiring and define-constant checks.
# Dot-sourced from build-windows.tests.ps1 inside its caller-environment guard; it uses that script's Assert-Equal, Assert-Throws and $sourceRoot.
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
