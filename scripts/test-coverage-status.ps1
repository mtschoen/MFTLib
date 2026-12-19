$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/coverage-status.ps1"
$directory = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory $directory | Out-Null
$summary = Join-Path $directory 'Summary.txt'
$coverage = Join-Path $directory 'coverage.xml'
function Assert-Equal($Actual, $Expected, [string]$Label) {
    if ($Actual -cne $Expected) { throw "$Label`: expected $Expected, got $Actual" }
}
function Assert-Throws([scriptblock]$Action, [string]$Message) {
    $caught = $false
    try { & $Action | Out-Null } catch {
        $caught = $true
        if ($_.Exception.Message -notlike "*$Message*") { throw }
    }
    if (-not $caught) { throw "Expected failure containing: $Message" }
}
function Write-Report([string]$Percentage, [int]$IndexHits = 1) {
    "Line coverage: $Percentage%" | Set-Content $summary
    @"
<coverage><packages><package name="MFTLib"><classes>
<class name="MFTLib.MftVolume"><lines><line number="1" hits="1"/></lines></class>
<class name="MFTLib.Index.FileRow"><lines><line number="1" hits="$IndexHits"/></lines></class>
<class name="MFTLib.Index.Uncovered"><lines><line number="2" hits="0"/></lines></class>
<class name="MFTLib.Index.FileIndex/Nested"><lines><line number="3" hits="0"/></lines></class>
<class name="MFTLib.IndexExtra.Other"><lines><line number="1" hits="1"/></lines></class>
<class name="MFTLib.NativeInterop.UsnJournalVolumeInterop"><lines><line number="1" hits="1"/></lines></class>
</classes></package><package name="SampleProgram.Direct"><classes>
<class name="SampleProgram.Direct.SampleHost"><lines><line number="1" hits="1"/></lines></class>
</classes></package><package name="SampleProgram.Watch"><classes>
<class name="SampleProgram.Watch.SampleHost"><lines><line number="1" hits="1"/></lines></class>
</classes></package><package name="Benchmark"><classes>
<class name="Benchmark.BenchmarkRunner"><lines><line number="1" hits="1"/></lines></class>
</classes></package><package name="VolumeAccuracy"><classes>
<class name="VolumeAccuracy.SampleHost"><lines><line number="1" hits="1"/></lines></class>
</classes></package><package name="MFTLibTestExtensions"><classes>
<class name="MFTLibTestExtensions.BrokerTestHarness" filename="MFTLibTestExtensions/BrokerTestHarness.cs">
<methods><method name="StartInProcess" signature="()" line-rate="1" branch-rate="1"><lines>
<line number="23" hits="1" branch="true" condition-coverage="100% (2/2)"/>
</lines></method></methods>
<lines><line number="23" hits="1" branch="true" condition-coverage="100% (2/2)"/></lines>
</class></classes></package></packages></coverage>
"@ | Set-Content $coverage
}
try {
    # Exercise the launcher in-process; only the build and dotnet test boundary are faked.
    Copy-Item "$PSScriptRoot/run-tests.ps1" $directory
    Set-Content (Join-Path $directory 'build-windows.ps1') 'param([switch] $NativeOutputSupplied); exit 0'
    $previousWorkspace = $env:GITHUB_WORKSPACE
    $previousShutdownTimeout = $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT
    $previousExpectQueryTests = $env:MFTLIB_EXPECT_QUERY_TESTS
    $env:GITHUB_WORKSPACE = $directory
    $results = Join-Path $directory 'TestResults/windows'
    New-Item -ItemType Directory $results | Out-Null
    $trx = Join-Path $results 'tests.trx'
    $cobertura = Join-Path $results 'coverage.cobertura.xml'
    $passingTrx = '<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><ResultSummary outcome="Completed"><Counters total="2" executed="1" passed="1" failed="0" /></ResultSummary></TestRun>'
    $expectedProject = Join-Path $directory 'MFTLib.Tests/MFTLib.Tests.csproj'
    $expectedSharedArgs = @(
        'test', $expectedProject, '--no-build', '-c', 'Release', '-p:Platform=x64',
        '--filter', 'TestCategory!=RequiresAdmin&TestCategory!=DumpFile',
        '--results-directory', $results,
        '--logger', 'trx;LogFileName=tests.trx',
        '--verbosity', 'quiet',
        '--logger', 'console;verbosity=normal'
    )
    $captured = @{}
    try {
        function dotnet {
            if ($args[0] -ne 'test') { throw "Unexpected dotnet command: $args" }
            $captured.Args = @($args)
            $captured.ShutdownTimeout = $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT
            $captured.ExpectQueryTests = $env:MFTLIB_EXPECT_QUERY_TESTS
            $captured.CoberturaExistedBeforeDotnet = Test-Path -LiteralPath $cobertura
            $captured.TrxExistedBeforeDotnet = Test-Path -LiteralPath $trx
            if ($case.Report) { Set-Content $trx $case.Report }
            if ($case.WriteCobertura) { Set-Content $cobertura '<coverage />' }
            $global:LASTEXITCODE = $case.DotnetExit
        }
        foreach ($case in @(
            @{ Name = 'default: collector failed after passing tests'; NoCoverage = $false; Report = $passingTrx; WriteCobertura = $true; DotnetExit = 1; Expected = 0 },
            @{ Name = 'default: test failed'; NoCoverage = $false; Report = $passingTrx.Replace('failed="0"', 'failed="1"').Replace('Completed', 'Failed'); WriteCobertura = $true; DotnetExit = 1; Expected = 1 },
            @{ Name = 'default: run aborted'; NoCoverage = $false; Report = $passingTrx.Replace('Completed', 'Aborted'); WriteCobertura = $true; DotnetExit = 1; Expected = 1 },
            @{ Name = 'default: stale passing TRX'; NoCoverage = $false; Report = ''; WriteCobertura = $true; DotnetExit = 1; Expected = 1 },
            @{ Name = 'no-coverage: passing run'; NoCoverage = $true; Report = $passingTrx; WriteCobertura = $false; DotnetExit = 0; Expected = 0 },
            @{ Name = 'no-coverage: nonzero exit with passing TRX'; NoCoverage = $true; Report = $passingTrx; WriteCobertura = $false; DotnetExit = 7; Expected = 7 },
            @{ Name = 'no-coverage: nonzero exit with stale TRX/Cobertura'; NoCoverage = $true; Report = ''; WriteCobertura = $false; DotnetExit = 3; Expected = 3 }
        )) {
            $captured.Clear()
            Remove-Item Env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT -ErrorAction SilentlyContinue
            Set-Content $trx $passingTrx
            Set-Content $cobertura '<coverage />'
            $launcherArguments = if ($case.NoCoverage) { @{ NoCoverage = $true } } else { @{} }
            & (Join-Path $directory 'run-tests.ps1') @launcherArguments
            Assert-Equal $LASTEXITCODE $case.Expected $case.Name
            Assert-Equal $captured.CoberturaExistedBeforeDotnet $false "$($case.Name): stale Cobertura cleared before dotnet test"
            Assert-Equal $captured.TrxExistedBeforeDotnet $false "$($case.Name): stale TRX cleared before dotnet test"
            Assert-Equal $captured.ExpectQueryTests '0' "$($case.Name): MFTLIB_EXPECT_QUERY_TESTS"
            foreach ($sharedArg in $expectedSharedArgs) {
                Assert-Equal ($captured.Args -ccontains $sharedArg) $true "$($case.Name): shared arg $sharedArg"
            }
            if ($case.NoCoverage) {
                Assert-Equal ($captured.Args -ccontains '-p:CollectCoverage=false') $true "$($case.Name): CollectCoverage=false"
                Assert-Equal ($captured.Args -ccontains '-p:CollectCoverage=true') $false "$($case.Name): no CollectCoverage=true"
                Assert-Equal (@($captured.Args | Where-Object { $_ -like '-p:CoverletOutput*' }).Count) 0 "$($case.Name): no CoverletOutput args"
                Assert-Equal $captured.ShutdownTimeout $null "$($case.Name): shutdown timeout not set"
                Assert-Equal (Test-Path -LiteralPath $cobertura) $false "$($case.Name): no Cobertura left"
            } else {
                Assert-Equal ($captured.Args -ccontains '-p:CollectCoverage=true') $true "$($case.Name): CollectCoverage=true"
                Assert-Equal ($captured.Args -ccontains '-p:CoverletOutputFormat=cobertura') $true "$($case.Name): CoverletOutputFormat"
                Assert-Equal ($captured.Args -ccontains "-p:CoverletOutput=$cobertura") $true "$($case.Name): CoverletOutput"
                Assert-Equal $captured.ShutdownTimeout '120000' "$($case.Name): shutdown timeout extended"
                if ($case.Expected -eq 0) {
                    Assert-Equal (Test-Path -LiteralPath $cobertura) $false 'failed coverage is not published'
                }
            }
        }
    } finally {
        Remove-Item Function:dotnet
        $env:GITHUB_WORKSPACE = $previousWorkspace
        if ($null -eq $previousShutdownTimeout) { Remove-Item Env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT -ErrorAction SilentlyContinue } else { $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT = $previousShutdownTimeout }
        if ($null -eq $previousExpectQueryTests) { Remove-Item Env:MFTLIB_EXPECT_QUERY_TESTS -ErrorAction SilentlyContinue } else { $env:MFTLIB_EXPECT_QUERY_TESTS = $previousExpectQueryTests }
    }

    $culture = [Threading.Thread]::CurrentThread.CurrentCulture
    try {
        [Threading.Thread]::CurrentThread.CurrentCulture = 'de-DE'
        foreach ($number in @('97.2', '87.2', '100')) {
            Write-Report $number
            $actual = Test-CoverageMeasurement $summary $coverage 97.2d
            Assert-Equal $actual ([decimal]::Parse($number, [cultureinfo]::InvariantCulture)) $number
        }
    } finally { [Threading.Thread]::CurrentThread.CurrentCulture = $culture }
    foreach ($number in @('77', '87.1')) {
        Write-Report $number
        Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'drop'
    }
    Write-Report '97.2' 0
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'MFTLib.Index'
    $extensionCases = @(
        @{ Name='missing package'; Change={ param($p) $p.ParentNode.RemoveChild($p) | Out-Null } },
        @{ Name='empty package'; Change={ param($p) $p.RemoveChild($p.classes) | Out-Null } },
        @{ Name='uncovered line'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').SetAttribute('hits','0') } },
        @{ Name='partial branch'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').SetAttribute('condition-coverage','50% (1/2)') } },
        @{ Name='rounded branch'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').SetAttribute('condition-coverage','100% (99999/100000)') } },
        @{ Name='missing branch counts'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').RemoveAttribute('condition-coverage') } },
        @{ Name='bad hits'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').SetAttribute('hits','bad') } },
        @{ Name='missing methods'; Change={ param($p) $p.SelectSingleNode('classes/class').RemoveChild($p.SelectSingleNode('classes/class/methods')) | Out-Null } },
        @{ Name='uncovered method'; Change={ param($p) $p.SelectSingleNode('classes/class/methods/method/lines/line').SetAttribute('hits','0') } },
        @{ Name='invalid branch marker'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').SetAttribute('branch','invalid') } },
        @{ Name='orphan condition coverage'; Change={ param($p) $p.SelectSingleNode('classes/class/lines/line').SetAttribute('branch','false') } },
        @{ Name='method-level partial branch'; Change={ param($p) $p.SelectSingleNode('classes/class/methods/method/lines/line').SetAttribute('condition-coverage','50% (1/2)') } },
        @{ Name='missing class lines'; Change={ param($p) $class = $p.SelectSingleNode('classes/class'); $class.RemoveChild($class.SelectSingleNode('lines')) | Out-Null } },
        @{ Name='partly covered method'; Change={ param($p)
            $missed = $p.OwnerDocument.CreateElement('line')
            $missed.SetAttribute('number', '24')
            $missed.SetAttribute('hits', '0')
            $p.SelectSingleNode('classes/class/methods/method/lines').AppendChild($missed) | Out-Null } }
    )
    foreach ($case in $extensionCases) {
        Write-Report '97.2'
        [xml]$document = Get-Content $coverage -Raw
        $package = $document.SelectSingleNode('/coverage/packages/package[@name="MFTLibTestExtensions"]')
        & $case.Change $package
        $document.Save($coverage)
        Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } ''
    }

    Write-Report '97.2'
    [xml]$document = Get-Content $coverage -Raw
    $extra = $document.CreateDocumentFragment()
    $extra.InnerXml = '<class name="MFTLibTestExtensions.Internal.Owner/Nested" filename="Owner.cs"><methods><method name="Run" signature="()"><lines><line number="8" hits="0"/></lines></method></methods><lines><line number="8" hits="0"/></lines></class>'
    $document.SelectSingleNode('/coverage/packages/package[@name="MFTLibTestExtensions"]/classes').AppendChild($extra) | Out-Null
    $document.Save($coverage)
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'MFTLibTestExtensions'

    Write-Report '97.2'
    [xml]$document = Get-Content $coverage -Raw
    $document.SelectSingleNode('/coverage/packages/package[@name="MFTLibTestExtensions"]/classes/class').SetAttribute('name', 'MFTLibTestExtensionsExtra.BrokerTestHarness')
    $document.Save($coverage)
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'MFTLibTestExtensions'

    Write-Report '97.2'
    [xml]$document = Get-Content $coverage -Raw
    $package = $document.SelectSingleNode('/coverage/packages/package[@name="MFTLibTestExtensions"]')
    $package.ParentNode.AppendChild($package.CloneNode($true)) | Out-Null
    $document.Save($coverage)
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'duplicate'
    Write-Report '97.2'
    foreach ($bad in @('101', '-1', 'NaN', '1.2.3', '97,2')) {
        Assert-Throws { ConvertFrom-CoveragePercentage $bad } 'percentage'
    }
    Set-Content $summary 'No measurement'
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'summary'
    Write-Report '97.2'
    Set-Content $coverage '<broken'
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } ''
    Set-Content $coverage '<coverage><packages/></coverage>'
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } 'lines'
    Write-Report '97.2'
    Remove-Item $summary
    Assert-Throws { Test-CoverageMeasurement $summary $coverage 97.2d } ''

    $readApi = {
        param($Path)
        switch ($Path) {
            '/branches/main' { return @{ commit = @{ id = 'main-tip' } } }
            '/statuses/main-tip?sort=highestindex&page=1&limit=50' {
                return @(@{ context='pr-crew/coverage'; status='error'; description='rejected' })
            }
            '/statuses/main-tip?sort=highestindex&page=2&limit=50' { return @() }
            '/git/commits/main-tip' { return @{ parents = @(@{ sha='main-parent' }, @{ sha='feature' }) } }
            '/statuses/main-parent?sort=highestindex&page=1&limit=50' {
                return @(@{ context='other'; status='success'; description='100% line coverage' })
            }
            '/statuses/main-parent?sort=highestindex&page=2&limit=50' {
                return @(
                    @{ context='pr-crew/coverage'; status='success'; description='97.2% line coverage' },
                    @{ context='pr-crew/coverage'; status='success'; description='77% line coverage' }
                )
            }
            default { throw "Unexpected API path: $Path" }
        }
    }
    Assert-Equal (Get-MainCoverageBaseline $readApi) (97.2d) 'paginated main baseline'
    $emptyApi = {
        param($Path)
        if ($Path -eq '/branches/main') { return @{ commit=@{ id='root' } } }
        if ($Path -eq '/git/commits/root') { return @{ parents=@() } }
        return @()
    }
    Assert-Throws { Get-MainCoverageBaseline $emptyApi } 'baseline'
    $brokenApi = { param($Path) throw 'GET unavailable' }
    Assert-Throws { Get-MainCoverageBaseline $brokenApi } 'GET unavailable'
    $malformedApi = {
        param($Path)
        if ($Path -eq '/branches/main') { return @{ commit=@{ id='root' } } }
        return @(@{ context='pr-crew/coverage'; status='success'; description='broken' })
    }
    Assert-Throws { Get-MainCoverageBaseline $malformedApi } 'baseline'

    $posted = [Collections.Generic.List[object]]::new()
    $postStatus = { param($Body) $posted.Add($Body) }
    foreach ($case in @(
        @{ Percentage='97.2'; Hits=1; Outcome='success'; Code=0; State='success'; Api=$readApi },
        @{ Percentage='77'; Hits=1; Outcome='success'; Code=1; State='error'; Api=$readApi },
        @{ Percentage='97.2'; Hits=0; Outcome='success'; Code=1; State='error'; Api=$readApi },
        @{ Percentage='97.2'; Hits=1; Outcome='failure'; Code=1; State='error'; Api=$readApi },
        @{ Percentage='97.2'; Hits=1; Outcome='skipped'; Code=1; State='error'; Api=$readApi },
        @{ Percentage='97.2'; Hits=1; Outcome='success'; Code=1; State='error'; Api=$brokenApi },
        @{ Percentage='97.2'; Hits=1; Outcome='success'; Code=1; State='error'; Api=$emptyApi }
    )) {
        Write-Report $case.Percentage $case.Hits
        $posted.Clear()
        $code = Publish-CoverageMeasurement $summary $coverage $case.Outcome 'https://example.test/run' $case.Api $postStatus
        Assert-Equal $code $case.Code 'exit code'
        Assert-Equal $posted.Count 1 'single POST'
        Assert-Equal $posted[0].state $case.State 'state'
        Assert-Equal $posted[0].context 'pr-crew/coverage' 'context'
        Assert-Equal $posted[0].target_url 'https://example.test/run' 'target URL'
        if ($case.State -eq 'error' -and $posted[0].description -match '[0-9%]') {
            throw 'Rejected measurement leaked numeric description'
        }
        if ($case.State -eq 'success') {
            Assert-Equal $posted[0].description '97.2% line coverage' 'success format'
        }
    }
    foreach ($case in $extensionCases) {
        Write-Report '97.2'
        [xml]$document = Get-Content $coverage -Raw
        $package = $document.SelectSingleNode('/coverage/packages/package[@name="MFTLibTestExtensions"]')
        & $case.Change $package
        $document.Save($coverage)
        $posted.Clear()
        $code = Publish-CoverageMeasurement $summary $coverage 'success' 'https://example.test/run' $readApi $postStatus
        Assert-Equal $code 1 $case.Name
        Assert-Equal $posted.Count 1 'single rejected POST'
        Assert-Equal $posted[0].state 'error' 'extension error state'
        Assert-Equal $posted[0].context 'pr-crew/coverage' 'extension status context'
        Assert-Equal $posted[0].target_url 'https://example.test/run' 'extension target URL'
        if ($posted[0].description -match '[0-9%]') { throw 'Rejected extension measurement leaked numeric description' }
    }

    Write-Report '97.2'
    [xml]$document = Get-Content $coverage -Raw
    $package = $document.SelectSingleNode('/coverage/packages/package[@name="MFTLibTestExtensions"]')
    foreach ($line in $package.SelectNodes('.//line')) {
        $line.RemoveAttribute('branch')
        $line.RemoveAttribute('condition-coverage')
    }
    $declaration = $document.CreateDocumentFragment()
    $declaration.InnerXml = '<method name="Declaration" signature="()"><lines/></method>'
    $package.SelectSingleNode('classes/class/methods').AppendChild($declaration) | Out-Null
    $document.Save($coverage)
    Assert-Equal (Test-CoverageMeasurement $summary $coverage 97.2d) (97.2d) 'branchless executable method'

    Write-Report '97.2'
    $failedPost = { param($Body) throw 'POST unavailable' }
    Assert-Equal (Publish-CoverageMeasurement $summary $coverage 'success' 'url' $readApi $failedPost) 1 'POST failure'

    # The nightly baseline reads only nightly statuses, never a pull request selection measurement.
    function New-StatusApi([object[]]$Tip) {
        return {
            param($Path)
            switch ($Path) {
                '/branches/main' { return @{ commit = @{ id = 'abcdef0123' } } }
                '/statuses/abcdef0123?sort=highestindex&page=1&limit=50' { return $Tip }
                '/statuses/abcdef0123?sort=highestindex&page=2&limit=50' { return @() }
                '/git/commits/abcdef0123' { return @{ parents = @() } }
                default { throw "Unexpected API path: $Path" }
            }
        }.GetNewClosure()
    }
    $selectionStatus = @{ context='pr-crew/coverage'; status='success'; description='95.00% line coverage (pull request selection)' }
    $nightlyStatus = @{ context='pr-crew/coverage'; status='success'; description='96.95% line coverage' }
    Assert-Equal (Get-MainCoverageBaseline (New-StatusApi @($selectionStatus, $nightlyStatus))) (96.95d) 'nightly baseline skips selection statuses'
    Assert-Throws { Get-MainCoverageBaseline (New-StatusApi @($selectionStatus)) } 'baseline'

    # Pull request and merge-train push runs: the selection's managed coverage alone (no comparison with main), always posted as
    # success, whatever the number.
    $cobertura = Join-Path $directory 'selection.cobertura.xml'
    $stepSummary = Join-Path $directory 'step-summary.md'
    foreach ($case in @(
        @{ Name='high'; Line='0.9512'; Outcome='success'; Description='95.12% line coverage (pull request selection)' },
        @{ Name='low'; Line='0.40'; Outcome='success'; Description='40.00% line coverage (pull request selection)' },
        @{ Name='tests failed'; Line='0.95'; Outcome='failure'; Description='coverage unavailable: tests failure' }
    )) {
        "<coverage line-rate=`"$($case.Line)`" branch-rate=`"0.9`"><packages/></coverage>" | Set-Content -LiteralPath $cobertura
        Remove-Item -LiteralPath $stepSummary -ErrorAction SilentlyContinue
        $posted.Clear()
        $code = Publish-AdvisoryCoverage $cobertura $case.Outcome 'https://example.test/run' $postStatus $stepSummary
        Assert-Equal $code 0 "$($case.Name) exit code"
        Assert-Equal $posted.Count 1 "$($case.Name) single POST"
        Assert-Equal $posted[0].context 'pr-crew/coverage' "$($case.Name) context"
        Assert-Equal $posted[0].state 'success' "$($case.Name) state"
        Assert-Equal $posted[0].description $case.Description "$($case.Name) description"
        Assert-Equal $posted[0].target_url 'https://example.test/run' "$($case.Name) target URL"
        if ((Get-Content -LiteralPath $stepSummary -Raw) -notlike '*Managed coverage, pull request selection (advisory)*') {
            throw "$($case.Name) step summary missing"
        }
    }
    Assert-Equal ((Get-Content -LiteralPath $stepSummary -Raw) -like '*coverage unavailable: tests failure*') $true 'failed tests summary'
    foreach ($broken in @('<coverage line-rate="1.5" branch-rate="0.9"/>', '<other/>', 'not xml')) {
        $broken | Set-Content -LiteralPath $cobertura
        $posted.Clear()
        Assert-Equal (Publish-AdvisoryCoverage $cobertura 'success' 'url' $postStatus '') 0 'unreadable report exit code'
        Assert-Equal $posted[0].state 'success' 'unreadable report state'
        if ($posted[0].description -notlike 'coverage unavailable: *' -or $posted[0].description -match '%') {
            throw "Unreadable report posted a measurement: $($posted[0].description)"
        }
    }
    Remove-Item -LiteralPath $cobertura
    $posted.Clear()
    Assert-Equal (Publish-AdvisoryCoverage $cobertura 'success' 'url' $postStatus '') 0 'missing report exit code'
    Assert-Equal ($posted[0].description -like 'coverage unavailable: *') $true 'missing report description'
    "<coverage line-rate=`"0.95`" branch-rate=`"0.9`"/>" | Set-Content -LiteralPath $cobertura
    Assert-Equal (Publish-AdvisoryCoverage $cobertura 'success' 'url' $failedPost '') 1 'advisory POST failure'
    # The Windows launchers above observe the timeout in their dotnet stubs. Exercise the Linux entry point
    # with command doubles and observe the environment at its test-host boundary as well.
    $linuxRoot = Join-Path $directory 'linux coverage'
    $linuxScripts = Join-Path $linuxRoot 'scripts'
    $linuxCommands = Join-Path $directory 'linux commands'
    New-Item -ItemType Directory $linuxScripts, $linuxCommands, (Join-Path $linuxRoot 'build/linux-coverage/native-parse-demo'), (Join-Path $linuxRoot '.git/objects'), (Join-Path $linuxRoot '.git/refs/heads') | Out-Null
    Set-Content -LiteralPath (Join-Path $linuxRoot '.git/HEAD') 'ref: refs/heads/main'
    Set-Content -LiteralPath (Join-Path $linuxRoot '.git/config') "[core]`nrepositoryformatversion = 0`nbare = false"
    Set-Content -LiteralPath (Join-Path $linuxRoot '.git/refs/heads/main') ('a' * 40)
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'coverage-linux.sh') -Destination $linuxScripts
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'build-linux.sh') -Destination $linuxScripts
    @'
#!/usr/bin/env bash
if [ "${1:-}" = test ]; then
    printf 'ShutdownTimeout=%s\n' "${VSTEST_TESTHOST_SHUTDOWN_TIMEOUT:-}" >> "$FIXTURE_LOG"
    mkdir -p coverage-report/managed/test-results
    printf '<TestRun />' > coverage-report/managed/test-results/managed.trx
    printf '{"modules":[]}' > coverage-report/managed/coverage.json
    printf '<coverage line-rate="1" branch-rate="1" lines-covered="1" lines-valid="1" branches-covered="1" branches-valid="1" />' > coverage-report/managed/coverage.cobertura.xml
fi
'@ | Set-Content -LiteralPath (Join-Path $linuxCommands 'dotnet')
    @'
#!/usr/bin/env bash
printf 'fixture-sha\n'
'@ | Set-Content -LiteralPath (Join-Path $linuxCommands 'git')
    @'
#!/usr/bin/env bash
if [ "${1:-}" = -S ]; then
    while [ "$#" -gt 0 ]; do
        if [ "$1" = -B ]; then
            mkdir -p "$2"
            break
        fi
        shift
    done
fi
'@ | Set-Content -LiteralPath (Join-Path $linuxCommands 'cmake')
    foreach ($tool in @('ninja', 'gcovr', 'python3')) {
        "#!/usr/bin/env bash`nexit 0" | Set-Content -LiteralPath (Join-Path $linuxCommands $tool)
    }
    $bashPath = 'bash'
    if ($env:OS -eq 'Windows_NT') {
        $bashCandidates = [System.Collections.Generic.List[string]]::new()
        $gitCommand = Get-Command git.exe -ErrorAction SilentlyContinue
        if ($null -ne $gitCommand) {
            $gitRoot = Split-Path (Split-Path $gitCommand.Source -Parent) -Parent
            $bashCandidates.Add((Join-Path $gitRoot 'bin\bash.exe'))
            $bashCandidates.Add((Join-Path $gitRoot 'usr\bin\bash.exe'))
        }
        foreach ($cmd in @(Get-Command bash.exe -All -ErrorAction SilentlyContinue)) {
            if ($cmd.Source -notmatch '[\\/](WindowsApps|System32)[\\/]bash\.exe$') {
                $bashCandidates.Add($cmd.Source)
            }
        }
        $bashPath = $bashCandidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
        if ([string]::IsNullOrWhiteSpace($bashPath)) {
            throw 'Could not locate Git Bash (bash.exe outside System32/WindowsApps)'
        }
    }
    & $bashPath -c 'chmod +x "${1:?}"/*' _ $linuxCommands
    if ($LASTEXITCODE -ne 0) { throw 'Could not prepare Linux command doubles' }
    $previousPath = $env:PATH
    $previousFixtureLog = $env:FIXTURE_LOG
    $previousShutdownTimeout = $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT
    $previousLocation = (Get-Location).Path
    try {
        $env:PATH = "$linuxCommands;$previousPath"
        $env:FIXTURE_LOG = 'linux-coverage-fixture.log'
        Remove-Item Env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT -ErrorAction SilentlyContinue
        Set-Location -LiteralPath $linuxRoot
        & $bashPath (Join-Path $linuxScripts 'coverage-linux.sh')
        Assert-Equal $LASTEXITCODE 0 'Linux coverage with command doubles'
    } finally {
        Set-Location -LiteralPath $previousLocation
        $env:PATH = $previousPath
        if ($null -eq $previousFixtureLog) { Remove-Item Env:FIXTURE_LOG -ErrorAction SilentlyContinue } else { $env:FIXTURE_LOG = $previousFixtureLog }
        if ($null -eq $previousShutdownTimeout) { Remove-Item Env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT -ErrorAction SilentlyContinue } else { $env:VSTEST_TESTHOST_SHUTDOWN_TIMEOUT = $previousShutdownTimeout }
    }
    $linuxTimeout = Get-Content -LiteralPath (Join-Path $linuxRoot 'linux-coverage-fixture.log')
    Assert-Equal ($linuxTimeout -join "`n") 'ShutdownTimeout=120000' 'Linux test host shutdown timeout'
    # Coverlet's default hit recorder is one locked increment on a process-wide counter per sequence point, so
    # parallel test classes running the same instrumented loops contend for its cache lines; SingleHit only reads after
    # the first hit. Every gate reads hits as zero or nonzero, so the measurement is unchanged.
    function Assert-SingleHit([xml]$Project, [string]$Label) {
        $settings = @($Project.SelectNodes('/Project/PropertyGroup[not(@Condition)]/SingleHit[not(@Condition)]'))
        if ($settings.Count -ne 1 -or $settings[0].InnerText.Trim() -ne 'true') {
            throw "$Label does not record coverlet hits once"
        }
    }
    $testProjectText = Get-Content -LiteralPath (Join-Path $PSScriptRoot '..' 'MFTLib.Tests' 'MFTLib.Tests.csproj') -Raw
    Assert-SingleHit $testProjectText 'MFTLib.Tests.csproj'
    Assert-Throws { Assert-SingleHit ($testProjectText -replace '<SingleHit>true</SingleHit>', '') 'mutant' } 'once'
    Assert-Throws { Assert-SingleHit ($testProjectText -replace '<SingleHit>true</SingleHit>', '<SingleHit>false</SingleHit>') 'mutant' } 'once'
    Assert-Throws { Assert-SingleHit ($testProjectText -replace '<SingleHit>true</SingleHit>', '<SingleHit Condition="false">true</SingleHit>') 'mutant' } 'once'
    Write-Host 'Coverage status regression tests passed.'
} finally { Remove-Item $directory -Recurse -Force }
