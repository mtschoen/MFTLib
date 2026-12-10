# Release script for MFTLib.
# Runs coverage, builds the linux-x64 library in WSL, packs the NuGet packages, validates them, runs the Windows
# package smoke against the packed MFTLib package, and then either stops (dry run) or tags and publishes.
#
# Usage:
#   .\scripts\release.ps1 -DryRun  # everything except the NuGet push, the tag push and the GitHub release
#   .\scripts\release.ps1 -Publish # the same, then publish + tag + push
# Exactly one of the two switches is required. Set MFTLIB_GITEA_REPOSITORY_URL to the canonical repository URL for both modes.

param(
    [switch]$DryRun,
    [switch]$Publish
)

if ($DryRun -eq $Publish) {
    Write-Host "Pass exactly one of -DryRun or -Publish." -ForegroundColor Red
    exit 1
}

$nuGetKeyFile = if ($env:NUGET_KEY_FILE) { $env:NUGET_KEY_FILE } else { Join-Path $HOME "nugetkey" }

$ErrorActionPreference = "Stop"

. "$PSScriptRoot/windows-tools.ps1"

function Get-ReleaseNotes {
    param([string] $ChangelogPath, [string] $Version)

    $heading = "## $Version"
    $collecting = $false
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($line in Get-Content -LiteralPath $ChangelogPath) {
        if (-not $collecting) {
            if ($line -ceq $heading) { $collecting = $true } else { continue }
        } elseif ($line.StartsWith('## ')) {
            break
        }
        $lines.Add($line)
    }
    if (-not $collecting) {
        throw "Release notes heading '$heading' is missing from $ChangelogPath."
    }
    return $lines -join "`n"
}

# Writes the notes as UTF-8 without a byte order mark on every PowerShell host.
function Write-ReleaseNotesFile {
    param([string] $Path, [string] $Text)

    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($false))
}

function Get-ReleaseRepositoryUrl {
    param([string] $RepositoryUrl)

    if ([string]::IsNullOrWhiteSpace($RepositoryUrl) -or
        $RepositoryUrl -notmatch '^(https://[^/\s]+/|ssh://[^/\s]+/|[^@\s/:]+@[^:\s/]+:)[^\s]+\z') {
        throw 'Set MFTLIB_GITEA_REPOSITORY_URL to the canonical repository HTTPS or SSH URL, not a remote name.'
    }
    return $RepositoryUrl
}

$giteaRepositoryUrl = Get-ReleaseRepositoryUrl $env:MFTLIB_GITEA_REPOSITORY_URL
. "$PSScriptRoot\Test-ReleasePackages.ps1"
$repoRoot = Resolve-Path "$PSScriptRoot\.."
Set-Location $repoRoot

# Read the shared package version.
[xml]$versionProperties = Get-Content "$repoRoot\Directory.Build.props"
$version = $versionProperties.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
if (-not $version) {
    Write-Host "Could not read version from Directory.Build.props." -ForegroundColor Red
    exit 1
}

$tag = "v$version"
$releaseNotes = Get-ReleaseNotes -ChangelogPath "$repoRoot\CHANGELOG.md" -Version $version
$mftLibNupkg = "$repoRoot\MFTLib\bin\x64\Release\MFTLib.$version.nupkg"
$mftLibSnupkg = "$repoRoot\MFTLib\bin\x64\Release\MFTLib.$version.snupkg"
$testExtensionsNupkg = "$repoRoot\MFTLibTestExtensions\bin\x64\Release\MFTLib.TestExtensions.$version.nupkg"
$testExtensionsSnupkg = "$repoRoot\MFTLibTestExtensions\bin\x64\Release\MFTLib.TestExtensions.$version.snupkg"

Write-Host "Releasing MFTLib $tag" -ForegroundColor Cyan
Write-Host ""

# --- Preflight checks ---
if (git status --porcelain) {
    Write-Host "Working tree is dirty. Commit or stash changes before releasing." -ForegroundColor Red
    exit 1
}

if (git tag -l $tag) {
    Write-Host "Tag $tag already exists." -ForegroundColor Red
    exit 1
}

# --- Push destinations ---
# The canonical destination is resolved once from the release environment.
# Push to literal URLs: remote aliases and pushurl settings vary by checkout.
$githubRepositoryUrl = "git@github.com:mtschoen/MFTLib.git"

Write-Host "The release tag will be pushed to Gitea at $giteaRepositoryUrl." -ForegroundColor Cyan
Write-Host "The release tag will be pushed to GitHub at $githubRepositoryUrl." -ForegroundColor Cyan
Write-Host ""

# --- Verify the release commit is present on GitHub ---
# SourceLink (PublishRepositoryUrl=true + SourceLink.GitHub) embeds the exact commit
# being packed into the package, and symbol resolution for package consumers needs
# that commit reachable on the public GitHub mirror. This check runs in both dry-run
# and -Publish modes so the problem surfaces before the coverage run and pack, not
# only right before dotnet nuget push.
$releaseCommit = (git rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) {
    Write-Host "Could not resolve the release commit with git rev-parse HEAD." -ForegroundColor Red
    exit 1
}

$githubMirrorUrl = "https://github.com/mtschoen/MFTLib.git"
Write-Host "Verifying release commit $releaseCommit is present on the GitHub mirror ($githubMirrorUrl)..." -ForegroundColor Cyan

$githubMainReference = git ls-remote $githubMirrorUrl refs/heads/main
if ($LASTEXITCODE -ne 0) {
    Write-Host "Could not reach the GitHub mirror ($githubMirrorUrl) with git ls-remote. Check network connectivity and try again." -ForegroundColor Red
    exit 1
}

$githubMainCommit = ($githubMainReference -split "`t")[0]

git fetch $githubMirrorUrl main
if ($LASTEXITCODE -ne 0) {
    Write-Host "Could not fetch main from the GitHub mirror ($githubMirrorUrl)." -ForegroundColor Red
    exit 1
}

git merge-base --is-ancestor $releaseCommit FETCH_HEAD
if ($LASTEXITCODE -ne 0) {
    Write-Host "Release commit $releaseCommit is not present on GitHub main ($githubMirrorUrl)." -ForegroundColor Red
    Write-Host "GitHub main is currently at $githubMainCommit." -ForegroundColor Red
    Write-Host "Push the release commit to GitHub and re-run:" -ForegroundColor Yellow
    Write-Host "  git push $githubRepositoryUrl main" -ForegroundColor Yellow
    exit 1
}

Write-Host "Release commit $releaseCommit is present on GitHub main." -ForegroundColor Green
Write-Host ""

# --- Verify the release commit is present on Gitea ---
# Gitea is the canonical forge for this repository. This check runs in both
# dry-run and -Publish modes, alongside the GitHub mirror check above, so a
# release commit that has not reached Gitea main surfaces before the coverage
# run and pack, not only right before the tag is pushed.
Write-Host "Verifying release commit $releaseCommit is present on Gitea main ($giteaRepositoryUrl)..." -ForegroundColor Cyan

$giteaMainReference = git ls-remote $giteaRepositoryUrl refs/heads/main
if ($LASTEXITCODE -ne 0) {
    Write-Host "Could not reach Gitea ($giteaRepositoryUrl) with git ls-remote. Check network connectivity and try again." -ForegroundColor Red
    exit 1
}

$giteaMainCommit = ($giteaMainReference -split "`t")[0]

git fetch $giteaRepositoryUrl main
if ($LASTEXITCODE -ne 0) {
    Write-Host "Could not fetch main from Gitea ($giteaRepositoryUrl)." -ForegroundColor Red
    exit 1
}

git merge-base --is-ancestor $releaseCommit FETCH_HEAD
if ($LASTEXITCODE -ne 0) {
    Write-Host "Release commit $releaseCommit is not present on Gitea main ($giteaRepositoryUrl)." -ForegroundColor Red
    Write-Host "Gitea main is currently at $giteaMainCommit." -ForegroundColor Red
    Write-Host "Push the release commit to Gitea and re-run:" -ForegroundColor Yellow
    Write-Host "  git push $giteaRepositoryUrl main" -ForegroundColor Yellow
    exit 1
}

Write-Host "Release commit $releaseCommit is present on Gitea main." -ForegroundColor Green
Write-Host ""

# --- Clean ---
$msbuild = Get-WindowsMSBuild
Write-Host "Cleaning solution..." -ForegroundColor Cyan
Invoke-WindowsBuildCommand $msbuild @(
    "$repoRoot\MFTLib.sln", '-t:Clean', '-p:Configuration=Release',
    '-p:Platform=x64', '-v:q', '-nologo'
)

# --- Run coverage (restores and builds through the shared Windows build) ---
Write-Host "Running coverage..." -ForegroundColor Cyan
& "$PSScriptRoot\run-coverage.ps1" -Configuration Release
if ($LASTEXITCODE -ne 0) {
    Write-Host "Coverage failed. Aborting release." -ForegroundColor Red
    exit 1
}

Write-Host ""

# --- Run query instrumentation tests ---
Write-Host "Running query instrumentation tests..." -ForegroundColor Cyan
& "$PSScriptRoot\test-query-instrumentation.ps1" -Platform Windows
if ($LASTEXITCODE -ne 0) {
    Write-Host "Query instrumentation tests failed. Aborting release." -ForegroundColor Red
    exit 1
}

Write-Host ""

# --- Build the linux-x64 native library ---
# Rebuild in WSL from the validated release commit (clean HEAD); see [Linux package](../docs/linux-package.md).
Write-Host "Building the linux-x64 native library..." -ForegroundColor Cyan
try {
    $linuxNativeLibrary = & "$PSScriptRoot\build-linux-native.ps1"
}
catch {
    Write-Host "Linux native library build failed: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

Write-Host ""

# --- Pack NuGet ---
Write-Host "Packing NuGet packages..." -ForegroundColor Cyan
& $msbuild "$repoRoot\MFTLib\MFTLib.csproj" -t:Pack -p:Configuration=Release -p:Platform=x64 "-p:MFTLibLinuxNativeLibrary=$linuxNativeLibrary" -p:ContinuousIntegrationBuild=true -v:q -nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "MFTLib pack failed." -ForegroundColor Red
    exit 1
}

if (!(Test-Path $mftLibNupkg)) {
    Write-Host "Expected package not found: $mftLibNupkg" -ForegroundColor Red
    exit 1
}

Write-Host "Package created: $mftLibNupkg" -ForegroundColor Green

& $msbuild "$repoRoot\MFTLibTestExtensions\MFTLibTestExtensions.csproj" -t:Pack -p:Configuration=Release -p:Platform=x64 -p:ContinuousIntegrationBuild=true -v:q -nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "MFTLib.TestExtensions pack failed." -ForegroundColor Red
    exit 1
}

if (!(Test-Path $testExtensionsNupkg)) {
    Write-Host "Expected package not found: $testExtensionsNupkg" -ForegroundColor Red
    exit 1
}

Write-Host "Package created: $testExtensionsNupkg" -ForegroundColor Green

# --- Validate both packages before the dry run returns or anything publishes ---
Write-Host "Validating packages, required assets, and symbol files..." -ForegroundColor Cyan
try {
    Assert-ReleasePackages -MftLibPackagePath $mftLibNupkg -TestExtensionsPackagePath $testExtensionsNupkg -ExpectedVersion $version
    Assert-ReleaseSymbolPackages -LibrarySymbolPackagePath $mftLibSnupkg -TestExtensionsSymbolPackagePath $testExtensionsSnupkg
}
catch {
    Write-Host "Package validation failed: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}

Write-Host "Package validation passed." -ForegroundColor Green

# --- Smoke the packed MFTLib package on Windows before anything publishes ---
# A fresh pwsh process runs it: the smoke needs PowerShell 7 and sets process-wide NuGet environment.
Write-Host ""
Write-Host "Running the Windows package smoke on the packed MFTLib package..." -ForegroundColor Cyan
& pwsh -NoProfile -File "$PSScriptRoot\smoke-package-windows.ps1" -PackagePath $mftLibNupkg
if ($LASTEXITCODE -ne 0) {
    Write-Host "Windows package smoke failed. Aborting release." -ForegroundColor Red
    exit 1
}

# --- Dry run stops here ---
if ($DryRun) {
    Write-Host ""
    Write-Host "Dry run complete. To publish, re-run with:" -ForegroundColor Yellow
    Write-Host "  .\scripts\release.ps1 -Publish" -ForegroundColor Yellow
    exit 0
}

# --- Read NuGet API key ---
if (!(Test-Path -LiteralPath $nuGetKeyFile -PathType Leaf)) {
    Write-Host "NuGet API key file not found: $nuGetKeyFile" -ForegroundColor Red
    exit 1
}

$NuGetApiKey = (Get-Content -LiteralPath $nuGetKeyFile -Raw).Trim()
if (-not $NuGetApiKey) {
    Write-Host "NuGet API key file is empty." -ForegroundColor Red
    exit 1
}

# --- Publish to NuGet ---
Write-Host ""
Write-Host "Publishing to NuGet..." -ForegroundColor Cyan
dotnet nuget push $mftLibNupkg --api-key $NuGetApiKey --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) {
    Write-Host "MFTLib NuGet push failed." -ForegroundColor Red
    exit 1
}

Write-Host "Published MFTLib $version to NuGet." -ForegroundColor Green

dotnet nuget push $testExtensionsNupkg --api-key $NuGetApiKey --source https://api.nuget.org/v3/index.json
if ($LASTEXITCODE -ne 0) {
    Write-Host "MFTLib.TestExtensions NuGet push failed." -ForegroundColor Red
    exit 1
}

Write-Host "Published MFTLib.TestExtensions $version to NuGet." -ForegroundColor Green

# --- Tag and push ---
# Gitea is the canonical forge, so the tag goes there first. Both tag pushes
# must succeed before creating the GitHub release. Gitea's push mirror to
# GitHub can prune refs that Gitea lacks, so a GitHub-only tag can disappear.
# Both pushes target literal URLs rather than checkout-specific remote names.
Write-Host ""
Write-Host "Tagging $tag..." -ForegroundColor Cyan
git tag $tag

Write-Host "Pushing tag $tag to Gitea ($giteaRepositoryUrl)..." -ForegroundColor Cyan
git push $giteaRepositoryUrl "refs/tags/$tag"
if ($LASTEXITCODE -ne 0) {
    Write-Host "Failed to push tag $tag to Gitea ($giteaRepositoryUrl). Gitea is the canonical forge for this repository; aborting so the tag is not left missing there." -ForegroundColor Red
    exit 1
}

Write-Host "Pushing tag $tag to GitHub ($githubRepositoryUrl)..." -ForegroundColor Cyan
git push $githubRepositoryUrl "refs/tags/$tag"
if ($LASTEXITCODE -ne 0) {
    Write-Host "Failed to push tag $tag to GitHub ($githubRepositoryUrl)." -ForegroundColor Red
    exit 1
}

# --- Create GitHub release ---
Write-Host ""
Write-Host "Creating GitHub release..." -ForegroundColor Cyan
$releaseNotesPath = [IO.Path]::GetTempFileName()
try {
    Write-ReleaseNotesFile -Path $releaseNotesPath -Text $releaseNotes
    gh release create $tag $mftLibNupkg $mftLibSnupkg $testExtensionsNupkg $testExtensionsSnupkg --title $tag --notes-file $releaseNotesPath
    if ($LASTEXITCODE -ne 0) {
        Write-Host "GitHub release creation failed." -ForegroundColor Red
        exit 1
    }
}
finally {
    Remove-Item -LiteralPath $releaseNotesPath -Force
}

Write-Host ""
Write-Host "Release $tag complete." -ForegroundColor Green
