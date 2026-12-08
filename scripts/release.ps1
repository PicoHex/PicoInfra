# Release script — packs to the local folder feed, tags, and pushes.
#
# Why: after pushing a release tag, nuget.org needs minutes to index the new
# packages (plus NuGet's 30-minute HTTP index cache on consumer machines).
# Sibling repos (PicoActor, PicoNode, PicoAgent, ...) consume PicoInfra packages
# via PackageReference, so local development would stall until indexing
# completes. This script packs ALL packages into the local folder feed
# (Directory.Build.props: RestoreAdditionalProjectSources -> artifacts/nupkg,
# added only when the folder exists) before tagging, so local restores
# resolve the new version instantly. CI (release.yml) still publishes to
# nuget.org as usual; once indexed, both sources serve the same bits.
#
# Usage (from repo root):
#   ./scripts/release.ps1 -Version 2026.8.9
#   ./scripts/release.ps1 -Version 2026.8.9 -SkipTests
#   ./scripts/release.ps1 -Version 2026.8.9 -NoPush   # pack + tag only
#
# The pack phase mirrors release.yml exactly (three phases, staged
# RestoreAdditionalProjectSources), so local nupkgs match CI output.

param(
    [Parameter(Mandatory = $true)]
    [string]$Version,

    [switch]$SkipTests,

    [switch]$NoPush
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

function Fail([string]$message) {
    Write-Error $message
    exit 1
}

# --- Target-framework guard ---------------------------------------------------
#
# Ported from PicoNode's release.ps1, structurally rather than by line: this script has no
# api-surface decision block (the version is a mandatory parameter, typed by a human), so the
# equivalent "third place" is here - before anything is packed or tagged.
#
# The problem is the same one: `TargetFramework` is not part of the public API surface, so a release
# that drops a framework looks identical to one that does not. PicoInfra is the UPSTREAM of six
# repositories, so its TFM set reaches every consumer of its packages - which makes this the highest
# value place for the guard. It WARNS and never blocks: the version you typed stays your decision,
# and a release must not fail because nuget.org was slow.
function Get-PackableProjects([string]$root) {
    # The projects this repository ships. Read from the csproj files rather than from the Pack calls
    # above, because a new packable project must appear here without anyone remembering to add it.
    #
    # XPath rather than `$_.IsPackable`: this script sets `Set-StrictMode -Version Latest`, under which
    # reading a property that a given <PropertyGroup> does not carry throws instead of returning $null.
    $found = @()
    foreach ($file in Get-ChildItem -Path $root -Filter "*.csproj" -Recurse -File |
            Where-Object { $_.FullName -notmatch "[\/](obj|bin)[\/]" }) {
        $doc = New-Object System.Xml.XmlDocument
        $doc.Load($file.FullName)

        $packable = @($doc.SelectNodes("//*[local-name()='IsPackable']") | ForEach-Object { "$($_.InnerText)".Trim() })
        if (-not ($packable -contains "true")) { continue }

        $values = {
            param($name)
            @($doc.SelectNodes("//*[local-name()='$name']") |
                    ForEach-Object { "$($_.InnerText)".Trim() } |
                    Where-Object { $_ })
        }

        $packageId = @(& $values "PackageId")
        if ($packageId.Count -eq 0) { $packageId = @(& $values "AssemblyName") }
        $resolvedId = if ($packageId.Count -eq 0) { $file.BaseName } else { $packageId[0] }

        # The WHOLE set, never [0]: taking the first element made a multi-targeted project look
        # single-targeted, which is exactly how the net10.0 removal passed every gate.
        $tfmValues = @(& $values "TargetFrameworks")
        if ($tfmValues.Count -eq 0) { $tfmValues = @(& $values "TargetFramework") }
        $tfms = @($tfmValues |
                ForEach-Object { $_ -split ";" } |
                ForEach-Object { $_.Trim() } |
                Where-Object { $_ } |
                Sort-Object -Unique)

        $found += [pscustomobject]@{
            Path            = $file.FullName
            PackageId       = "$resolvedId".Trim()
            TargetFramework = ($tfms -join ";")
        }
    }
    return , @($found | Sort-Object -Property PackageId)
}

# The newest release tag reachable from HEAD, the same rule scripts/check-api-baselines.sh uses: a
# tag on a branch this one does not contain is not a reference for what consumers have.
function Get-LastReleaseTag([string]$root) {
    $tag = git -C $root describe --tags --abbrev=0 --match "v[0-9]*" 2>$null
    if ($LASTEXITCODE -ne 0) { return "" }
    return "$tag".Trim()
}

# What the last release actually SHIPPED, per package, read out of the published .nupkg's
# lib/<tfm>/ folders - the package is what a consumer restores; a csproj is a declaration.
# Never throws: a feed hiccup, a 404 or an unreadable archive degrades to "unmeasurable".
function Get-ReleasedLibTfms([string]$tag, [string[]]$packageIds) {
    if ($env:PICOHEX_RELEASE_NO_FEED -eq "1") {
        return [pscustomobject]@{ State = "unmeasurable"; Shipped = @{}; Reasons = @("feed lookup disabled (PICOHEX_RELEASE_NO_FEED=1)") }
    }
    $version = "$tag" -replace "^v", ""
    $shipped = @{}
    $reasons = @()
    foreach ($packageId in $packageIds) {
        $lower = "$packageId".ToLowerInvariant()
        $url = "https://api.nuget.org/v3-flatcontainer/$lower/$version/$lower.$version.nupkg"
        $archive = Join-Path ([System.IO.Path]::GetTempPath()) "$lower.$version.$([guid]::NewGuid().ToString('N')).nupkg"
        try {
            Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing -TimeoutSec 30 -ErrorAction Stop | Out-Null
        }
        catch {
            $reasons += "${packageId}: $($_.Exception.Message)"
            continue
        }
        try {
            Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction SilentlyContinue
            $zip = [System.IO.Compression.ZipFile]::OpenRead($archive)
            try {
                $tfms = @($zip.Entries |
                        ForEach-Object { $_.FullName } |
                        Where-Object { $_ -like "lib/*/*" -or $_ -like "lib/*/*/*" } |
                        ForEach-Object { ($_ -split "/")[1] } |
                        Where-Object { $_ } |
                        Sort-Object -Unique)
            }
            finally { $zip.Dispose() }
            if ($tfms.Count -eq 0) { $reasons += "${packageId}: no lib/<tfm>/ in the package" }
            else { $shipped[$packageId] = $tfms }
        }
        catch { $reasons += "${packageId}: $($_.Exception.Message)" }
        finally { Remove-Item $archive -Force -ErrorAction SilentlyContinue }
    }
    if ($reasons.Count -gt 0) {
        return [pscustomobject]@{ State = "unmeasurable"; Shipped = $shipped; Reasons = $reasons }
    }

    # What `absent` means, and what it deliberately does not: it is returned only when NOT A SINGLE
    # package could be fetched (nothing shipped under these ids at that tag). A repository whose
    # packages ALL carry no lib/<tfm>/ - e.g. a release consisting solely of analyzer/generator
    # packages that ship under analyzers/ instead - lands in $reasons and therefore reports
    # `unmeasurable`, not `absent`. That is intentional: "we looked and the packages have no runtime
    # assets" is a different statement from "there was nothing to look at", and only the second one is
    # a clean absence. PicoInfra is not in that state today (its generators are bundled, not packed
    # standalone), but the distinction is the point of the three states.
    if ($shipped.Count -eq 0) { return [pscustomobject]@{ State = "absent"; Shipped = @{}; Reasons = @() } }
    return [pscustomobject]@{ State = "measured"; Shipped = $shipped; Reasons = @() }
}

function Compare-TfmsSince([string]$tag, [object[]]$projects) {
    $ids = @($projects | ForEach-Object { $_.PackageId })
    $released = Get-ReleasedLibTfms $tag $ids
    if ($released.State -ne "measured") { return $released }

    $moved = @()
    $compared = 0
    $uncompared = @()
    foreach ($project in $projects) {
        # A package that did not exist at $tag cannot be compared - but "could not compare" must never
        # be reported as "did not change". Silently skipping it is how a wholesale package rename (or an
        # ID refactor) would make every entry `continue`, leave $moved empty, and produce a confident
        # `unchanged`: a false all-clear, which is the worst failure this guard can have because it is
        # not an error, it is reassurance. So count what was actually compared and answer accordingly.
        if (-not $released.Shipped.ContainsKey($project.PackageId)) {
            $uncompared += $project.PackageId
            continue
        }
        $compared++
        $was = @($released.Shipped[$project.PackageId] | Sort-Object)
        $now = @("$($project.TargetFramework)" -split ";" | Where-Object { $_ } | Sort-Object -Unique)
        if (($was -join ",") -ne ($now -join ",")) {
            $moved += [pscustomobject]@{
                PackageId  = $project.PackageId
                Transition = "$($was -join ', ') -> $($now -join ', ')"
            }
        }
    }

    $coverage = "$compared/$($projects.Count)"
    if ($compared -eq 0 -and $released.Shipped.Count -gt 0) {
        # Every package id is new. The two sets are not comparable, so there is no answer - and a
        # missing answer must not read as "nothing moved".
        return [pscustomobject]@{
            State   = "unmeasurable"
            Shipped = $released.Shipped
            Reasons = @("no package id in this release existed at ${tag} (renamed? the two sets are not comparable)")
            Moved   = @()
            Summary = ""
        }
    }

    if ($moved.Count -eq 0) {
        if ($compared -lt $projects.Count) {
            # Partial coverage: what we could look at did not move, but some packages were never
            # compared. `unchanged` would be a claim about all of them, so it is not available.
            return [pscustomobject]@{
                State   = "unmeasurable"
                Shipped = $released.Shipped
                Reasons = @("only $coverage packages could be compared against ${tag}; not compared: $($uncompared -join ', ')")
                Moved   = @()
                Summary = ""
            }
        }
        return [pscustomobject]@{ State = "unchanged"; Shipped = $released.Shipped; Reasons = @(); Moved = @(); Summary = ""; Coverage = $coverage }
    }
    # Grouped by the transition itself, not listed package by package: twenty packages that all went
    # net10.0;net11.0 -> net11.0 are ONE fact, and printing twenty lines of it buries the warning the
    # lines exist to deliver.
    $groups = @($moved | Group-Object -Property Transition | Sort-Object -Property Name)
    $summary = ($groups | ForEach-Object {
            $sample = @($_.Group | ForEach-Object { $_.PackageId })
            $names = ($sample | Select-Object -First 3) -join ", "
            if ($sample.Count -gt 3) { $names = "$names and $($sample.Count - 3) more" }
            "$($_.Name) [$($sample.Count)]: $names"
        }) -join "; "
    return [pscustomobject]@{
        State    = "changed"
        Shipped  = $released.Shipped
        Reasons  = @()
        Moved    = $moved
        Summary  = $summary
        Coverage = $coverage
        Uncompared = $uncompared
    }
}

# --- Preconditions -----------------------------------------------------------

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
Push-Location $repoRoot
try {
    if (-not ($Version -match '^\d+\.\d+\.\d+$')) {
        Fail "Version must be numeric (e.g. 2026.8.9), got '$Version'"
    }

    $tag = "v$Version"
    if (git tag -l $tag) {
        Fail "Tag '$tag' already exists"
    }

    $dirty = git status --porcelain
    if ($dirty) {
        Fail "Working tree is not clean:`n$dirty`nCommit or stash changes before releasing."
    }

    # --- Target frameworks vs what consumers have today -------------------------
    #
    # Runs BEFORE the tests and the pack: the point is to be seen while aborting is still cheap.
    $guardProjects = Get-PackableProjects $repoRoot
    $lastTag = Get-LastReleaseTag $repoRoot
    $tfmChange = "not compared"
    $tfmMoved = @()
    $tfmReasons = @()
    $tfmSummary = ""
    if ($lastTag) {
        $tfmResult = Compare-TfmsSince $lastTag $guardProjects
        switch ("$($tfmResult.State)") {
            "changed" {
                $tfmChange = "changed"
                $tfmMoved = @($tfmResult.Moved)
                $tfmSummary = "$($tfmResult.Summary)"
            }
            "unchanged" { $tfmChange = "unchanged" }
            "absent" { $tfmChange = "absent" }
            default { $tfmChange = "UNMEASURABLE"; $tfmReasons = @($tfmResult.Reasons) }
        }
    }

    Write-Host "=== Target frameworks ===" -ForegroundColor Cyan
    $tfmsNow = @($guardProjects | ForEach-Object { "$($_.TargetFramework)" -split ";" } | Where-Object { $_ } | Sort-Object -Unique) -join ", "
    Write-Host "   packages     : $($guardProjects.Count)"
    Write-Host "   tfms         : $tfmsNow"
    if (-not $lastTag) { Write-Host "   tfms changed : (no release tag reachable from HEAD)" }
    elseif ($tfmChange -eq "UNMEASURABLE") {
        Write-Host "   tfms changed : UNMEASURABLE" -ForegroundColor Yellow
    }
    elseif ($tfmChange -eq "absent") {
        Write-Host "   tfms changed : absent (no package of $lastTag on nuget.org)"
    }
    elseif ($tfmChange -eq "changed") {
        Write-Host "   tfms changed : changed (vs ${lastTag}): $tfmSummary" -ForegroundColor Yellow
    }
    else { Write-Host "   tfms changed : $tfmChange (vs $lastTag)" }

    # Multi-targeting is measured, not hidden - but a project that gains or loses a framework is the
    # one thing no other gate in this repository can see, so it is said out loud.
    foreach ($project in $guardProjects) {
        $count = @(@("$($project.TargetFramework)" -split ";") | Where-Object { $_ }).Count
        if ($count -gt 1) {
            Write-Host "   note         : $($project.PackageId) multi-targets ($($project.TargetFramework))" -ForegroundColor DarkGray
        }
    }

    if ($tfmChange -eq "changed") {
        Write-Host "   WARNING: the target frameworks moved since ${lastTag} (see 'tfms changed')." -ForegroundColor Yellow
        Write-Host "     That is an x-bump class change: a consumer restoring a dropped framework gets an" -ForegroundColor Yellow
        Write-Host "     incompatibility from dotnet, not a warning from us. PicoInfra is the upstream of six" -ForegroundColor Yellow
        Write-Host "     repositories, so this reaches all of them. The version you passed ('$Version') is your" -ForegroundColor Yellow
        Write-Host "     decision - this script will not change it - but if you are dropping or adding a" -ForegroundColor Yellow
        Write-Host "     framework, the commit must carry a line starting with 'tfms-change:' describing it." -ForegroundColor Yellow
    }
    elseif ($tfmChange -eq "UNMEASURABLE") {
        Write-Host "   WARNING: the frameworks could not be compared against ${lastTag}:" -ForegroundColor Yellow
        foreach ($reason in $tfmReasons) { Write-Host "     $reason" -ForegroundColor Yellow }
        Write-Host "     Treat a framework change as UNANNOUNCED and check the csproj diff by hand." -ForegroundColor Yellow
    }

    # --- Tests ------------------------------------------------------------------

    if (-not $SkipTests) {
        Write-Host "=== Running tests ===" -ForegroundColor Cyan
        $testProjects = @(
            "PicoDI/tests/PicoDI.Test/PicoDI.Test.csproj",
            "PicoCfg/tests/PicoCfg.Tests/PicoCfg.Tests.csproj",
            "PicoCfg/tests/PicoCfg.Gen.Tests/PicoCfg.Gen.Tests.csproj",
            "PicoCfg/tests/PicoCfg.DI.Tests/PicoCfg.DI.Tests.csproj",
            "PicoCfg/tests/PicoCfg.Json.Tests/PicoCfg.Json.Tests.csproj",
            "PicoCfg/tests/PicoCfg.Yaml.Tests/PicoCfg.Yaml.Tests.csproj",
            "PicoCfg/tests/PicoCfg.Ini.Tests/PicoCfg.Ini.Tests.csproj",
            "PicoCfg/tests/PicoCfg.Toml.Tests/PicoCfg.Toml.Tests.csproj",
            "PicoLog/tests/PicoLog.Tests/PicoLog.Tests.csproj",
            "PicoLog/tests/PicoLog.Json.Tests/PicoLog.Json.Tests.csproj",
            "PicoAop/tests/PicoAop.Tests/PicoAop.Tests.csproj",
            "PicoMediator/tests/PicoMediator.Tests/PicoMediator.Tests.csproj",
            "PicoSchedule/tests/PicoSchedule.Tests/PicoSchedule.Tests.csproj"
        )
        foreach ($project in $testProjects) {
            Write-Host "  -> $project" -ForegroundColor DarkGray
            dotnet test --project $project --configuration Release
            if ($LASTEXITCODE -ne 0) { Fail "Tests failed: $project" }
        }
    }

    # --- Pack (mirrors release.yml phase ordering) --------------------------------

    $nupkgDir = Join-Path $repoRoot "artifacts/nupkg"
    Remove-Item -Path $nupkgDir -Recurse -Force -ErrorAction SilentlyContinue
    New-Item -ItemType Directory -Path $nupkgDir | Out-Null

    $packCommon = @(
        "--configuration", "Release",
        "--output", $nupkgDir,
        "-p:Version=$Version"
    )

    function Pack([string]$project, [bool]$useProjectReferences, [bool]$stagedSource = $false) {
        $args = @($packCommon + @("-p:UseProjectReferences=$useProjectReferences"))
        if ($stagedSource) {
            $args += "-p:RestoreAdditionalProjectSources=$nupkgDir"
        }
        Write-Host "  -> pack $project" -ForegroundColor DarkGray
        dotnet pack $project @args
        if ($LASTEXITCODE -ne 0) { Fail "Pack failed: $project" }
    }

    Write-Host "=== Phase 1: Abstractions (bundled generators, project references) ===" -ForegroundColor Cyan
    Pack "PicoSchedule/src/PicoSchedule/PicoSchedule.csproj" $true   # standalone, zero dependencies
    Pack "PicoDI/src/PicoDI.Abs/PicoDI.Abs.csproj" $true
    Pack "PicoAop/src/PicoAop.Abs/PicoAop.Abs.csproj" $true $true
    Pack "PicoMediator/src/PicoMediator.Abs/PicoMediator.Abs.csproj" $true
    Pack "PicoCfg/src/PicoCfg.Abs/PicoCfg.Abs.csproj" $true
    Pack "PicoLog/src/PicoLog.Abs/PicoLog.Abs.csproj" $true

    Write-Host "=== Phase 2: Consumer libraries (NuGet dependencies on Phase 1) ===" -ForegroundColor Cyan
    Pack "PicoAop/src/PicoAop.DI/PicoAop.DI.csproj" $false $true
    Pack "PicoMediator/src/PicoMediator/PicoMediator.csproj" $false $true
    Pack "PicoMediator/src/PicoMediator.DI/PicoMediator.DI.csproj" $false $true
    Pack "PicoDI/src/PicoDI/PicoDI.csproj" $false $true
    Pack "PicoCfg/src/PicoCfg/PicoCfg.csproj" $false $true
    Pack "PicoCfg/src/PicoCfg.DI/PicoCfg.DI.csproj" $false $true

    Write-Host "=== Phase 3: SerDe + remaining consumers ===" -ForegroundColor Cyan
    Pack "PicoCfg/src/PicoCfg.Json/PicoCfg.Json.csproj" $false $true
    Pack "PicoCfg/src/PicoCfg.Yaml/PicoCfg.Yaml.csproj" $false $true
    Pack "PicoCfg/src/PicoCfg.Ini/PicoCfg.Ini.csproj" $false $true
    Pack "PicoCfg/src/PicoCfg.Toml/PicoCfg.Toml.csproj" $false $true
    Pack "PicoLog/src/PicoLog/PicoLog.csproj" $false $true
    Pack "PicoLog/src/PicoLog.DI/PicoLog.DI.csproj" $false $true
    Pack "PicoLog/src/PicoLog.Json/PicoLog.Json.csproj" $false $true
    Pack "PicoAop/src/PicoAop/PicoAop.csproj" $false $true

    $packed = @(Get-ChildItem $nupkgDir -Filter "*.nupkg")
    if ($packed.Count -eq 0) { Fail "No packages were produced" }
    Write-Host "=== Local feed ready: $nupkgDir ($($packed.Count) packages, version $Version) ===" -ForegroundColor Green

    # --- Tag + push ----------------------------------------------------------------

    git tag -a $tag -m "PicoInfra $Version - packed locally + published via release.yml"
    if ($LASTEXITCODE -ne 0) { Fail "git tag failed" }

    if (-not $NoPush) {
        git push origin main
        if ($LASTEXITCODE -ne 0) { Fail "git push main failed" }
        git push origin $tag
        if ($LASTEXITCODE -ne 0) { Fail "git push tag failed" }
    }
    else {
        Write-Host "Tag '$tag' created locally. Push when ready: git push origin main $tag" -ForegroundColor Yellow
    }

    Write-Host "=== Release $Version complete ===" -ForegroundColor Green
}
finally {
    Pop-Location
}
