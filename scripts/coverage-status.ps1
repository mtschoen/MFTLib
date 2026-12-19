function ConvertFrom-CoveragePercentage {
    param([string]$Text)
    if ($Text -notmatch '^\d+(?:\.\d+)?$') { throw 'Invalid coverage percentage' }
    $number = [decimal]::Parse($Text, [cultureinfo]::InvariantCulture)
    if ($number -lt 0 -or $number -gt 100) { throw 'Invalid coverage percentage range' }
    return $number
}

# The nightly run compares with the newest nightly measurement on main ("N% line coverage"). Pull request and
# merge-train push runs report their advisory managed measurement without comparing to main.
$script:NightlyCoveragePattern = '^(\d+(?:\.\d+)?)% line coverage$'

# Walks main's first-parent history (up to 100 commits) and returns the percentage of the newest successful
# pr-crew/coverage status whose description matches $Pattern.
function Find-MainCoveragePercentage {
    param([scriptblock]$ReadApi, [string]$Pattern)
    $branch = & $ReadApi '/branches/main'
    $commit = [string]$branch.commit.id
    for ($depth = 0; $depth -lt 100 -and $commit; $depth++) {
        $exhausted = $false
        for ($page = 1; $page -le 20; $page++) {
            $statuses = @(& $ReadApi "/statuses/${commit}?sort=highestindex&page=$page&limit=50")
            if ($statuses.Count -eq 0) { $exhausted = $true; break }
            foreach ($status in $statuses) {
                if ($status.context -eq 'pr-crew/coverage' -and $status.status -eq 'success' -and
                    [string]$status.description -match $Pattern) {
                    return ConvertFrom-CoveragePercentage $Matches[1]
                }
            }
        }
        if (-not $exhausted) { throw 'Coverage baseline status search limit reached' }
        $details = & $ReadApi "/git/commits/$commit"
        $parents = @($details.parents)
        $commit = if ($parents.Count -gt 0) { [string]$parents[0].sha } else { '' }
    }
    throw 'No main coverage baseline status found within search limit'
}

function Get-MainCoverageBaseline {
    param([scriptblock]$ReadApi)
    Find-MainCoveragePercentage $ReadApi $script:NightlyCoveragePattern
}

function ConvertFrom-CoberturaRate {
    param($Root, [string]$Name)
    $text = [string]$Root.GetAttribute($Name)
    if ($text -notmatch '^(0|1)(\.\d+)?$') { throw "Invalid Cobertura $Name" }
    $rate = [decimal]::Parse($text, [cultureinfo]::InvariantCulture)
    if ($rate -gt 1) { throw "Invalid Cobertura $Name" }
    return [decimal]::Round($rate * 100, 2, [MidpointRounding]::AwayFromZero)
}

# Pull request and merge-train push runs: report the selection's managed coverage. The status
# is always success, as schoen-lab's ci/post-coverage-status.py posts its
# receipts: a coverage change never fails the run, and a measurement that cannot be read says
# "coverage unavailable: <cause>". Only a failed POST returns 1.
function Publish-AdvisoryCoverage {
    param(
        [string]$CoberturaPath, [string]$TestsOutcome, [string]$TargetUrl,
        [scriptblock]$PostStatus, [string]$SummaryPath
    )
    try {
        if ($TestsOutcome -ne 'success') { throw "tests $TestsOutcome" }
        [xml]$report = Get-Content -LiteralPath $CoberturaPath -Raw -ErrorAction Stop
        $root = $report.DocumentElement
        if ($null -eq $root -or $root.Name -ne 'coverage') { throw 'no Cobertura report' }
        $line = ConvertFrom-CoberturaRate $root 'line-rate'
        $branch = ConvertFrom-CoberturaRate $root 'branch-rate'
        $lineText = $line.ToString('0.00', [cultureinfo]::InvariantCulture)
        $description = "$lineText% line coverage (pull request selection)"
        $summary = @(
            '### Managed coverage, pull request selection (advisory)', '',
            "Line $lineText%, branch $($branch.ToString('0.00', [cultureinfo]::InvariantCulture))%.",
            '', 'Advisory only: the nightly run measures every test with native coverage and gates on it.'
        )
    } catch {
        $cause = ($_.Exception.Message -split "`n")[0].Trim()
        if ($cause.Length -gt 160) { $cause = $cause.Substring(0, 160) }
        $description = "coverage unavailable: $cause"
        $summary = @('### Managed coverage, pull request selection (advisory)', '', "$description.")
    }
    Write-Host $description
    if ($SummaryPath) { Add-Content -LiteralPath $SummaryPath -Value $summary -Encoding utf8 }
    $body = @{ context='pr-crew/coverage'; state='success'; description=$description; target_url=$TargetUrl }
    try { & $PostStatus $body | Out-Null }
    catch {
        Write-Host "::error::Coverage status could not be posted: $($_.Exception.Message)"
        return 1
    }
    return 0
}

function Assert-ExtensionLineBranchEvidence {
    param($Line, [string]$Location)
    $branchMarker = $Line.GetAttribute('branch')
    if ($branchMarker -notin @('', 'true', 'false')) {
        throw "Invalid MFTLibTestExtensions branch marker: $Location"
    }
    if ($branchMarker -ne 'true' -and $Line.HasAttribute('condition-coverage')) {
        throw "Inconsistent MFTLibTestExtensions branch evidence: $Location"
    }
    if ($branchMarker -eq 'true') {
        $condition = $Line.GetAttribute('condition-coverage')
        if ($condition -notmatch '^100% \((\d+)/(\d+)\)$') {
            throw "Incomplete MFTLibTestExtensions branch coverage: $Location"
        }
        if ([long]$Matches[1] -eq 0 -or [long]$Matches[1] -ne [long]$Matches[2]) {
            throw "Incomplete MFTLibTestExtensions branch counts: $Location"
        }
    }
}

function Assert-TestExtensionsCoverage {
    param([xml]$Report)
    $packages = @($Report.SelectNodes('/coverage/packages/package[@name="MFTLibTestExtensions"]'))
    if ($packages.Count -ne 1) { throw 'Missing or duplicate MFTLibTestExtensions coverage package' }
    $classes = @($packages[0].SelectNodes('classes/class'))
    $executableLines = 0
    $executableMethods = 0
    foreach ($class in $classes) {
        $lines = @($class.SelectNodes('lines/line'))
        foreach ($line in $lines) {
            $executableLines++
            $hits = $line.GetAttribute('hits')
            if ($hits -notmatch '^\d+$' -or [long]$hits -eq 0) {
                throw "Incomplete MFTLibTestExtensions line coverage: $($class.filename):$($line.number)"
            }
            Assert-ExtensionLineBranchEvidence $line "$($class.filename):$($line.number)"
        }
        $classMethods = 0
        foreach ($method in $class.SelectNodes('methods/method')) {
            $methodLines = @($method.SelectNodes('lines/line'))
            if ($methodLines.Count -eq 0) { continue }
            $classMethods++
            $executableMethods++
            $covered = $true
            foreach ($line in $methodLines) {
                $hits = $line.GetAttribute('hits')
                if ($hits -notmatch '^\d+$') { throw 'Invalid MFTLibTestExtensions method hit count' }
                if ([long]$hits -eq 0) { $covered = $false }
                Assert-ExtensionLineBranchEvidence $line "$($class.filename):$($line.number)"
            }
            if (-not $covered) { throw "Uncovered MFTLibTestExtensions method: $($class.name)::$($method.name)" }
        }
        if ($lines.Count -gt 0 -and $classMethods -eq 0) {
            throw "Missing MFTLibTestExtensions method evidence: $($class.name)"
        }
        if ($classMethods -gt 0 -and $lines.Count -eq 0) {
            throw "Missing MFTLibTestExtensions line evidence: $($class.name)"
        }
    }
    if ($executableLines -eq 0 -or $executableMethods -eq 0) {
        throw 'Missing executable MFTLibTestExtensions coverage evidence'
    }
}

function Test-CoverageMeasurement {
    param([string]$SummaryPath, [string]$CoveragePath, [decimal]$Baseline)
    $summaryText = Get-Content -LiteralPath $SummaryPath -Raw -ErrorAction Stop
    $coverageMatches = [regex]::Matches($summaryText, '(?m)^\s*Line coverage:\s*(\d+(?:\.\d+)?)%\s*$')
    if ($coverageMatches.Count -ne 1) { throw 'Invalid coverage summary' }
    $percentage = ConvertFrom-CoveragePercentage $coverageMatches[0].Groups[1].Value
    [xml]$report = Get-Content -LiteralPath $CoveragePath -Raw -ErrorAction Stop
    $classes = @($report.SelectNodes('/coverage/packages/package/classes/class'))
    if ($classes.Count -eq 0) { throw 'Coverage XML has no executable lines' }
    $totals = @{}
    foreach ($class in $classes) {
        $typeName = ([string]$class.name -split '[/+]')[0]
        $separator = $typeName.LastIndexOf('.')
        if ($separator -lt 0) { continue }
        $namespace = $typeName.Substring(0, $separator)
        if (-not $totals.ContainsKey($namespace)) { $totals[$namespace] = @{ Lines=0; Covered=0 } }
        foreach ($line in $class.SelectNodes('lines/line')) {
            $hitText = $line.GetAttribute('hits')
            if ($hitText -notmatch '^\d+$') { throw 'Invalid coverage XML hit count' }
            $hits = [long]::Parse($hitText, [cultureinfo]::InvariantCulture)
            $totals[$namespace].Lines++
            if ($hits -gt 0) { $totals[$namespace].Covered++ }
        }
    }
    # These namespaces have non-admin Windows tests; interop-only declarations do not.
    foreach ($namespace in @('MFTLib', 'MFTLib.Index', 'MFTLib.NativeInterop', 'SampleProgram.Direct', 'SampleProgram.Watch', 'Benchmark', 'VolumeAccuracy', 'MFTLibTestExtensions')) {
        if (-not $totals.ContainsKey($namespace) -or $totals[$namespace].Lines -eq 0) {
            throw "No executable coverage lines for tested namespace $namespace"
        }
        if ($totals[$namespace].Covered -eq 0) {
            throw "No covered lines for tested namespace $namespace"
        }
    }
    Assert-TestExtensionsCoverage $report
    if ($Baseline - $percentage -gt 10) {
        throw "Implausible coverage drop: baseline=$Baseline current=$percentage"
    }
    return $percentage
}

function Publish-CoverageMeasurement {
    param(
        [string]$SummaryPath, [string]$CoveragePath, [string]$CoverageOutcome,
        [string]$TargetUrl, [scriptblock]$ReadApi, [scriptblock]$PostStatus
    )
    $state = 'error'
    $description = 'coverage measurement rejected; inspect run and rerun'
    try {
        if ($CoverageOutcome -ne 'success') { throw "Coverage step outcome: $CoverageOutcome" }
        $baseline = Get-MainCoverageBaseline $ReadApi
        $percentage = Test-CoverageMeasurement $SummaryPath $CoveragePath $baseline
        $state = 'success'
        $description = $percentage.ToString([cultureinfo]::InvariantCulture) + '% line coverage'
        Write-Host "Validated coverage against main baseline $baseline"
    } catch { Write-Host "::error::Coverage measurement rejected: $($_.Exception.Message)" }
    $body = @{ context='pr-crew/coverage'; state=$state; description=$description; target_url=$TargetUrl }
    try { & $PostStatus $body | Out-Null }
    catch {
        Write-Host "::error::Coverage status could not be posted: $($_.Exception.Message)"
        return 1
    }
    if ($state -eq 'success') { return 0 }
    return 1
}
