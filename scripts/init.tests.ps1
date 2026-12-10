#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '6.0.0' }
# In-process tests for the branch logic of init.ps1: one PowerShell process, Pester 6 mocks for every external
# command and for the two helper functions that reach the machine. The last Describe launches real child shells
# for what only a real launch proves: init.bat argument transport and exit codes, and restore output under
# PSNativeCommandUseErrorActionPreference. Run through scripts/test-init-pester.ps1.

BeforeAll {
    $script:repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
    function dotnet { throw 'dot-sourcing invoked dotnet' }
    function aislop { throw 'dot-sourcing invoked aislop' }
    function git { throw 'dot-sourcing invoked git' }
    . (Join-Path $script:repositoryRoot 'init.ps1')
    function aislop { }
}

Describe 'init.ps1 in process' {
    BeforeAll {
        $null = New-Item -ItemType Directory -Path "$TestDrive/scripts"
        Set-Content "$TestDrive/scripts/build-windows.ps1" @'
$events.Add('build')
if ($buildFailure) { throw $buildFailure }
$buildLines
exit $buildExit
'@
    }

    BeforeEach {
        $global:LASTEXITCODE = 0
        $initStatus = -1
        $script:initParameters = @{ RepositoryRoot = $TestDrive; Status = [ref]$initStatus }
        $script:events = [System.Collections.Generic.List[string]]::new()
        $script:output = [System.Collections.Generic.List[string]]::new()
        $script:errors = [System.Collections.Generic.List[string]]::new()
        $script:warnings = [System.Collections.Generic.List[string]]::new()
        $script:present = @{ dotnet = $true; aislop = $true; reportgenerator = $true }
        $script:restoreLines = @()
        $script:aislopInstallExit = 0
        $script:aislopInstallLines = @()
        $script:gitDiffExit = 0
        $script:gitStatusLines = @()
        $script:gitRestoreLines = @()
        $script:buildFailure = $null
        $script:buildExit = 0
        $script:buildLines = @()
        $script:msbuildFailure = $null
        $script:pesterVersion = [version]'6.2.0'

        Mock Write-Host { $script:output.Add([string]$Object) }
        Mock Write-Warning { $script:warnings.Add([string]$Message) }
        Mock Write-InitError { $script:errors.Add($Message) }
        Mock Test-CommandAvailable { $script:present[$Name] -eq $true }
        Mock Get-InstalledPesterVersion { $script:pesterVersion }
        Mock Get-WindowsMSBuild {
            if ($script:msbuildFailure) { throw $script:msbuildFailure }
            'C:\fixture\MSBuild.exe'
        }
        Mock dotnet {
            switch ($args[0]) {
                '--version' { '10.0.100'; $global:LASTEXITCODE = 0 }
                'restore' { $script:restoreLines; $global:LASTEXITCODE = 0 }
            }
        }
        Mock aislop {
            if ($args[0] -eq '--version') { 'fixture-aislop'; $global:LASTEXITCODE = 0 }
            else { $script:aislopInstallLines; $global:LASTEXITCODE = $script:aislopInstallExit }
        }
        Mock git {
            if ($args -contains 'diff') { $global:LASTEXITCODE = $script:gitDiffExit }
            elseif ($args -contains 'status') { $script:gitStatusLines; $global:LASTEXITCODE = 0 }
            else { $script:gitRestoreLines; $global:LASTEXITCODE = 0 }
        }
    }

    Context 'dot-sourcing' {
        It 'loads the functions without running init' {
            Get-Command Invoke-Init -CommandType Function | Should -Not -BeNullOrEmpty
        }
    }

    Context 'Test-WorktreeOnlyPrerequisites' {
        It 'fails with one line when the dotnet SDK is missing' {
            $script:present.dotnet = $false
            Test-WorktreeOnlyPrerequisites -Build | Should -BeFalse
            $script:errors | Should -Be @('worktree-only init: dotnet SDK is missing (https://dotnet.microsoft.com/download)')
            Should -Invoke Get-WindowsMSBuild -Times 0 -Exactly
        }

        It 'fails with one collapsed line when -Build finds no amd64 MSBuild' {
            $script:msbuildFailure = "vswhere found`r`n  nothing"
            Test-WorktreeOnlyPrerequisites -Build | Should -BeFalse
            $script:errors | Should -Be @('worktree-only init: amd64 MSBuild with the MSVC C++ workload is missing (vswhere found nothing)')
        }

        It 'does not look for MSBuild without -Build' {
            $script:msbuildFailure = 'unreachable'
            Test-WorktreeOnlyPrerequisites | Should -BeTrue
            Should -Invoke Get-WindowsMSBuild -Times 0 -Exactly
        }

        It 'passes when everything is present' {
            Test-WorktreeOnlyPrerequisites -Build | Should -BeTrue
            $script:errors | Should -BeNullOrEmpty
        }
    }

    Context 'Write-PrerequisiteReport' {
        It 'reports every tool and an empty missing list when all are present' {
            $report = Write-PrerequisiteReport
            $report.Missing.Count | Should -Be 0
            $report.AislopAvailable | Should -BeTrue
            $script:output | Should -Contain '  dotnet SDK          10.0.100'
            $script:output | Should -Contain '  MSBuild (MSVC)      C:\fixture\MSBuild.exe'
            $script:output | Should -Contain '  aislop              fixture-aislop'
            $script:output | Should -Contain '  reportgenerator     present'
            $script:output | Should -Contain '  Pester              6.2.0'
        }

        It 'lists each missing tool with its install hint' {
            $script:present = @{ dotnet = $false; aislop = $false; reportgenerator = $false }
            $script:msbuildFailure = 'no Visual Studio'
            $script:pesterVersion = $null
            $report = Write-PrerequisiteReport
            $report.AislopAvailable | Should -BeFalse
            $report.Missing.Count | Should -Be 5
            $report.Missing[0] | Should -BeLike 'dotnet SDK 10 - *'
            $report.Missing[1] | Should -BeLike 'Visual Studio with the MSVC C++ workload*no Visual Studio'
            $report.Missing[2] | Should -BeLike 'aislop - *'
            $report.Missing[3] | Should -BeLike 'reportgenerator *'
            $report.Missing[4] | Should -BeLike 'Pester 6 *'
            $script:output | Should -Contain '  dotnet SDK          MISSING'
            $script:output | Should -Contain '  MSBuild (MSVC)      MISSING'
            $script:output | Should -Contain '  aislop              MISSING'
            $script:output | Should -Contain '  Pester              missing (version 6 or newer runs the in-process init tests)'
        }

        It 'treats Pester 5 as missing' {
            $script:pesterVersion = [version]'5.7.1'
            $report = Write-PrerequisiteReport
            $report.Missing.Count | Should -Be 1
            $report.Missing[0] | Should -BeLike 'Pester 6 *'
        }
    }

    Context 'Invoke-Init exit paths' {
        It 'returns 1 before any prerequisite report when worktree-only has no dotnet' {
            $script:present.dotnet = $false
            Invoke-Init @initParameters -WorktreeOnly
            $initParameters.Status.Value | Should -Be 1
            $script:errors.Count | Should -Be 1
            $script:output | Should -Not -Contain 'Checking prerequisites...'
            Should -Invoke dotnet -Times 0 -Exactly
        }

        It 'returns 1 when worktree-only -Build has no amd64 MSBuild' {
            $script:msbuildFailure = 'missing'
            Invoke-Init @initParameters -WorktreeOnly -Build
            $initParameters.Status.Value | Should -Be 1
            $script:errors.Count | Should -Be 1
            Should -Invoke dotnet -Times 0 -Exactly
        }

        It 'returns 1 and lists missing prerequisites when dotnet is absent' {
            $script:present.dotnet = $false
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 1
            $script:output | Should -Contain 'Cannot continue without the dotnet SDK.'
            $script:output | Should -Contain 'Missing prerequisites (install manually):'
            $script:output | Should -Contain '  - dotnet SDK 10 - https://dotnet.microsoft.com/download'
            Should -Invoke dotnet -Times 0 -Exactly -ParameterFilter { $args[0] -eq 'restore' }
        }

        It 'returns 1 when the aislop hook install fails and does not build' {
            $script:aislopInstallExit = 5
            Invoke-Init @initParameters -Build
            $initParameters.Status.Value | Should -Be 1
            $script:output | Should -Contain 'aislop hook install failed.'
            $script:events | Should -BeNullOrEmpty
        }

        It 'fails when the build script <failure>' -ForEach @(
            @{ failure = 'throws' }, @{ failure = 'exits nonzero' }
        ) {
            if ($failure -eq 'throws') {
                $script:buildFailure = 'fixture build failed'
                { Invoke-Init @initParameters -Build } | Should -Throw -ExpectedMessage 'fixture build failed'
            } else {
                $script:buildExit = 3
                Invoke-Init @initParameters -Build
            }
            $initParameters.Status.Value | Should -Be 1
            $script:events | Should -Be @('build')
            $script:warnings | Should -BeNullOrEmpty
            $script:output | Should -Not -Contain '  Solution built (Release|x64)'
            $script:output | Should -Not -Contain 'Done.'
        }

        It 'preserves native output on the success stream separately from status' {
            $script:restoreLines = @('fixture restore output')
            $script:aislopInstallLines = @('fixture hook output')
            $script:gitStatusLines = @(' M .claude/settings.json')
            $script:gitRestoreLines = @('fixture git output')
            $script:buildLines = @('fixture build output')
            $result = @(Invoke-Init @initParameters -Build)
            $result | Should -Be @('fixture restore output', 'fixture hook output', 'fixture git output', 'fixture build output')
            $initParameters.Status.Value | Should -Be 0
        }
    }

    Context 'agent instruction files' {
        It 'installs the hook and lists the step' {
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            Should -Invoke aislop -Times 1 -Exactly -ParameterFilter { $args -join ' ' -eq 'hook install claude --project' }
            $script:output | Should -Contain '  .claude/AISLOP.md and .claude/CLAUDE.md restored'
        }

        It 'restores settings.json when only line endings changed' {
            $script:gitDiffExit = 0
            $script:gitStatusLines = @(' M .claude/settings.json')
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            Should -Invoke git -Times 1 -Exactly -ParameterFilter { $args -contains 'restore' }
            $script:output | Should -Contain 'Normalized line endings the installer left in .claude/settings.json.'
        }

        It 'leaves settings.json alone after a real content change' {
            $script:gitDiffExit = 1
            $script:gitStatusLines = @(' M .claude/settings.json')
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            Should -Invoke git -Times 0 -Exactly -ParameterFilter { $args -contains 'restore' }
        }

        It 'leaves settings.json alone when it is not modified' {
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            Should -Invoke git -Times 0 -Exactly -ParameterFilter { $args -contains 'restore' }
        }

        It 'skips the hook with a hint when aislop is not installed' {
            $script:present.aislop = $false
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            $script:output | Should -Contain 'Skipping agent instruction files: aislop is not installed.'
            $script:output | Should -Contain 'Once installed, run: aislop hook install claude --project'
            Should -Invoke aislop -Times 0 -Exactly -ParameterFilter { $args[0] -eq 'hook' }
        }
    }

    Context 'summary' {
        It 'points at -Build when not building' {
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            $script:output | Should -Contain 'Done.'
            $script:output | Should -Contain 'Next: .\init.ps1 -Build (.\init.bat -Build from cmd.exe),'
        }

        It 'lists the build and omits the hint after -Build' {
            Invoke-Init @initParameters -Build
            $initParameters.Status.Value | Should -Be 0
            $script:events | Should -Be @('build')
            $script:output | Should -Contain '  Solution built (Release|x64)'
            $script:output | Should -Not -Contain 'Next: .\init.ps1 -Build (.\init.bat -Build from cmd.exe),'
        }

        It 'reports missing optional prerequisites yet still succeeds' {
            $script:present.reportgenerator = $false
            $script:pesterVersion = $null
            Invoke-Init @initParameters
            $initParameters.Status.Value | Should -Be 0
            $script:output | Should -Contain 'Missing prerequisites (install manually):'
            $script:output | Should -Contain '  - Pester 6 (in-process init tests, scripts/init.tests.ps1) - Install-Module Pester -MinimumVersion 6.0 -Scope AllUsers'
        }
    }
}

Describe 'init.ps1 entry point' {
    BeforeAll {
        Copy-Item (Join-Path $repositoryRoot 'init.ps1') $TestDrive
        $null = New-Item -ItemType Directory -Path "$TestDrive/scripts"
        Set-Content "$TestDrive/scripts/windows-tools.ps1" 'function Get-WindowsMSBuild { "fixture MSBuild" }'
        Set-Content "$TestDrive/scripts/build-windows.ps1" @'
param([string]$Configuration, [switch]$NoRestore)
$calls.Add("build $Configuration NoRestore=$NoRestore")
exit 0
'@
        function dotnet {
            $global:LASTEXITCODE = 0
            if ($args[0] -eq '--version') { return '10.0.100' }
            $calls.Add("dotnet $args")
            if ($args[0] -eq 'restore') { $global:LASTEXITCODE = $restoreExit }
        }
        function aislop { if ($args[0] -ne '--version') { throw "unexpected aislop $args" } }
        function git { throw "unexpected git $args" }
    }

    BeforeEach {
        $calls = [System.Collections.Generic.List[string]]::new()
        $restoreExit = 0
    }

    It 'restores the solution and nothing else (build: <build>)' -ForEach @(
        @{ build = $false }, @{ build = $true }
    ) {
        $messages = & "$TestDrive/init.ps1" -WorktreeOnly -Build:$build 6>&1
        $LASTEXITCODE | Should -Be 0
        $expected = @("dotnet restore $(Join-Path $TestDrive 'MFTLib.sln')")
        if ($build) { $expected += 'build Release NoRestore=True' }
        $calls | Should -Be $expected
        [string[]]$messages | Should -Not -Contain 'Restoring agent instruction files...'
        [string[]]$messages | Should -Contain '  NuGet packages restored'
    }

    It 'exits 1 after a failed restore (worktree-only: <worktreeOnly>, build: <build>)' -ForEach @(
        @{ worktreeOnly = $false; build = $true }
        @{ worktreeOnly = $true; build = $false }
        @{ worktreeOnly = $true; build = $true }
    ) {
        $restoreExit = 17
        $messages = & "$TestDrive/init.ps1" -WorktreeOnly:$worktreeOnly -Build:$build 6>&1
        $LASTEXITCODE | Should -Be 1
        $calls | Should -Be @("dotnet restore $(Join-Path $TestDrive 'MFTLib.sln')")
        [string[]]$messages | Should -Contain 'Restore failed.'
        [string[]]$messages | Should -Not -Contain 'Done.'
    }
}

Describe 'init real launches' -Skip:(-not $IsWindows) {
    BeforeAll {
        $script:work = Join-Path $TestDrive 'launch work'
        $script:commands = Join-Path $script:work 'commands'
        $null = New-Item -ItemType Directory -Path $script:commands -Force
        Copy-Item (Join-Path $repositoryRoot 'init.bat') $script:work
        $script:cmdExe = Join-Path $env:SystemRoot 'System32\cmd.exe'
        # Every double logs its name and arguments, then exits with FIXTURE_EXIT.
        function New-CommandDouble([string]$Name) {
            Set-Content (Join-Path $script:commands "$Name.cmd") "@echo off`r`necho $Name %* >> `"%FIXTURE_LOG%`"`r`nexit /b %FIXTURE_EXIT%"
        }
        function Invoke-InitBatch([string[]]$Arguments, [int]$ExitCode) {
            $log = Join-Path $script:work 'calls.log'
            Remove-Item $log -ErrorAction SilentlyContinue
            $savedPath = $env:PATH
            try {
                $env:PATH = "$script:commands;$(Join-Path $env:SystemRoot 'System32')"
                $env:FIXTURE_LOG = $log
                $env:FIXTURE_EXIT = [string]$ExitCode
                & $script:cmdExe /c (Join-Path $script:work 'init.bat') @Arguments | Out-Null
                return @{ ExitCode = $LASTEXITCODE; Calls = @(if (Test-Path $log) { Get-Content $log | ForEach-Object { $_.TrimEnd() } }) }
            }
            finally {
                $env:PATH = $savedPath
                Remove-Item Env:FIXTURE_LOG, Env:FIXTURE_EXIT -ErrorAction SilentlyContinue
            }
        }
    }

    It 'init.bat prefers pwsh, forwards every flag exactly and propagates the exit code' {
        New-CommandDouble 'pwsh'
        $result = Invoke-InitBatch -Arguments @('-Build', '-WorktreeOnly') -ExitCode 37
        $result.ExitCode | Should -Be 37
        $result.Calls | Should -Be @("pwsh -NoProfile -ExecutionPolicy Bypass -File `"$(Join-Path $script:work 'init.ps1')`" -Build -WorktreeOnly")
    }

    It 'init.bat falls back to real Windows PowerShell without inventing -Build' {
        $checkout = Join-Path $TestDrive 'desktop fallback checkout'
        $null = New-Item -ItemType Directory -Path (Join-Path $checkout 'scripts') -Force
        Copy-Item (Join-Path $repositoryRoot 'init.bat') $checkout
        Copy-Item (Join-Path $repositoryRoot 'init.ps1') $checkout
        Set-Content (Join-Path $checkout 'scripts/windows-tools.ps1') 'function Get-WindowsMSBuild { "fixture MSBuild" }'
        $doubles = Join-Path $checkout 'doubles'
        $null = New-Item -ItemType Directory -Path $doubles
        $log = Join-Path $checkout 'calls.log'
        Set-Content (Join-Path $doubles 'dotnet.cmd') "@echo off`r`necho dotnet %* >> `"%FIXTURE_LOG%`"`r`nif `"%1`"==`"--version`" (echo 10.0.100& exit /b 0)`r`nexit /b 0"
        $savedPath = $env:PATH
        try {
            $env:PATH = "$doubles;$(Join-Path $env:SystemRoot 'System32');$(Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0')"
            $env:FIXTURE_LOG = $log
            & $script:cmdExe /c (Join-Path $checkout 'init.bat') -WorktreeOnly | Out-Null
            $exitCode = $LASTEXITCODE
            $calls = @(if (Test-Path $log) { Get-Content $log | ForEach-Object { $_.TrimEnd() } })
        }
        finally {
            $env:PATH = $savedPath
            Remove-Item Env:FIXTURE_LOG -ErrorAction SilentlyContinue
        }
        $exitCode | Should -Be 0
        $calls | Should -Be @('dotnet --version', "dotnet restore `"$(Join-Path $checkout 'MFTLib.sln')`"")
    }

    It 'passes restore output to the caller before Done. and still stops on a restore failure under native error preference' {
        $checkout = Join-Path $TestDrive 'native preference checkout'
        $null = New-Item -ItemType Directory -Path (Join-Path $checkout 'scripts') -Force
        Copy-Item (Join-Path $repositoryRoot 'init.ps1') $checkout
        Set-Content (Join-Path $checkout 'scripts/windows-tools.ps1') 'function Get-WindowsMSBuild { "fixture MSBuild" }'
        $doubles = Join-Path $checkout 'doubles'
        $null = New-Item -ItemType Directory -Path $doubles
        Set-Content (Join-Path $doubles 'dotnet.cmd') "@echo off`r`nif `"%1`"==`"--version`" (echo 10.0.100& exit /b 0)`r`necho fixture dotnet restore output`r`nexit /b %FIXTURE_RESTORE_EXIT%"
        $script = @'
$PSNativeCommandUseErrorActionPreference = $true
$env:FIXTURE_RESTORE_EXIT = '17'
try {
    & './init.ps1' -WorktreeOnly | ForEach-Object { "failure pipeline: $_" }
    throw 'Expected restore to terminate init'
} catch [System.Management.Automation.NativeCommandExitException] {
    if ($_.Exception.ExitCode -ne 17) { throw }
}
$env:FIXTURE_RESTORE_EXIT = '0'
& './init.ps1' -WorktreeOnly | ForEach-Object { "success pipeline: $_" }
exit $LASTEXITCODE
'@
        $savedPath = $env:PATH
        try {
            $env:PATH = "$doubles;$env:PATH"
            Push-Location $checkout
            $output = @(& (Get-Process -Id $PID).Path -NoProfile -Command $script)
            $exitCode = $LASTEXITCODE
        }
        finally {
            Pop-Location
            $env:PATH = $savedPath
        }
        $exitCode | Should -Be 0
        $output | Should -Contain 'failure pipeline: fixture dotnet restore output'
        $restore = $output.IndexOf('success pipeline: fixture dotnet restore output')
        $restore | Should -BeGreaterThan -1
        $restore | Should -BeLessThan $output.IndexOf('Done.')
    }
}
