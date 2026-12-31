#Requires -Version 7.0
<#
.SYNOPSIS
    Check the Fuaran.Route repository: tools, publication boundary, formatting, build, package, tests and proofs.

.DESCRIPTION
    Run `pwsh ./run.ps1`. The stages run in this order, and the first failure stops the run and exits non-zero:

      1. tools     dotnet tool restore (Fantomas).
      2. boundary  gates/check-publication-boundary.ps1 over every tracked file and every commit message.
      3. format    dotnet fantomas --check over src/ and tests/.
      4. build     dotnet build Fuaran.Route.slnx, the extracted oracle included.
      5. package   Every packable project under src/ packed to artifacts/pack/, and the package and framework
                   references of each held to its row of gates/package-dependencies.json, no more and no fewer.
      6. tests     Every project under tests/ is a test suite, and is run: the corpus, drawn surfaces, the
                   differential and the claims ladder.
      7. proofs    proofs/check.ps1: the F* models checked from a cold cache, proofs/oracle/ held byte for byte to a
                   fresh extraction, and the differential and the ladder run against it.

    -SkipTests skips the package stage too. A stage that is skipped is named at the end as not checked.
#>
[CmdletBinding()]
param(
    [switch] $SkipBoundary,
    [switch] $SkipFormat,
    [switch] $SkipBuild,
    [switch] $SkipTests,
    [switch] $SkipProofs,
    # The proof kit as a local file, for a run with no network. Its sha256 is checked all the same.
    [string] $KitAsset
)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$buildArgs = @('--nologo', '-m:1', '-nr:false', '-p:UseSharedCompilation=false')
$skipped = [System.Collections.Generic.List[string]]::new()

# Run one stage and stop on its failure. The verdict is the exit code, which each stage starts from 0.
function Invoke-Stage([string] $Name, [bool] $Skip, [scriptblock] $Body) {
    if ($Skip) {
        $skipped.Add($Name)
        Write-Host "`n=== ${Name}: SKIPPED ===" -ForegroundColor Yellow
        return
    }
    Write-Host "`n=== $Name ===" -ForegroundColor Cyan
    $global:LASTEXITCODE = 0
    & $Body
    if ($global:LASTEXITCODE -ne 0) {
        Write-Host "FAIL - $Name (exit $global:LASTEXITCODE)" -ForegroundColor Red
        exit $global:LASTEXITCODE
    }
    Write-Host "PASS - $Name" -ForegroundColor Green
}

Invoke-Stage 'tools' $false { dotnet tool restore }

Invoke-Stage 'boundary' $SkipBoundary { & (Join-Path $PSScriptRoot 'gates/check-publication-boundary.ps1') }

Invoke-Stage 'format' $SkipFormat { dotnet fantomas --check src tests }

Invoke-Stage 'build' $SkipBuild { dotnet build Fuaran.Route.slnx @buildArgs }

# The projects under a folder, build output left out.
function Get-Project([string] $Folder) {
    @(Get-ChildItem -LiteralPath $Folder -Recurse -File -Filter '*.*proj' |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | Sort-Object FullName)
}

# Every packable project under src/ is packed, and each package's nuspec is held to its row of
# gates/package-dependencies.json: the packages it depends on and the framework references, no more and no fewer.
Invoke-Stage 'package' $SkipTests {
    $table = Get-Content -LiteralPath (Join-Path 'gates' 'package-dependencies.json') -Raw | ConvertFrom-Json
    $rows = @($table.packages)
    $faults = [System.Collections.Generic.List[string]]::new()
    foreach ($repeated in @($rows | Group-Object id | Where-Object Count -gt 1)) {
        $faults.Add("$($repeated.Name) has $($repeated.Count) rows")
    }

    $out = Join-Path 'artifacts' 'pack'
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
    $packable = 0
    foreach ($project in Get-Project 'src') {
        $isPackable = "$(dotnet msbuild $project.FullName -getProperty:IsPackable)".Trim()
        if ($global:LASTEXITCODE -ne 0) { return }
        if ($isPackable -eq 'false') {
            Write-Host "$($project.Name) is not packable, and is not packed"
            continue
        }
        dotnet pack $project.FullName -c Debug -o $out @buildArgs
        if ($global:LASTEXITCODE -ne 0) { return }
        $packable++
    }
    if ($packable -eq 0) { throw 'no packable project under src/' }
    $packages = @(Get-ChildItem -LiteralPath $out -Filter '*.nupkg')
    if ($packages.Count -ne $packable) { throw "expected $packable package(s) in $out, found $($packages.Count)" }

    $packed = foreach ($package in $packages) {
        $zip = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            $entry = @($zip.Entries | Where-Object { $_.FullName -like '*.nuspec' -and $_.FullName -notmatch '/' })
            if ($entry.Count -ne 1) { throw "$($package.Name) has $($entry.Count) nuspec files" }
            $reader = [System.IO.StreamReader]::new($entry[0].Open())
            $nuspec = [xml] $reader.ReadToEnd()
        }
        finally { $zip.Dispose() }
        $id = $nuspec.package.metadata.id
        $id
        $row = $rows | Where-Object id -eq $id | Select-Object -First 1
        if (-not $row) {
            $faults.Add("$id is packed and has no row")
            continue
        }
        foreach ($held in @(
                @{ Name = 'dependencies'; Element = 'dependency'; Key = 'id' }
                @{ Name = 'frameworkReferences'; Element = 'frameworkReference'; Key = 'name' })) {
            if ($null -eq $row.($held.Name)) {
                $faults.Add("the row of $id does not say its $($held.Name)")
                continue
            }
            $declared = @($row.($held.Name) | Sort-Object -Unique) -join ', '
            $found = @($nuspec.GetElementsByTagName($held.Element) | ForEach-Object { $_.GetAttribute($held.Key) } |
                    Sort-Object -Unique) -join ', '
            Write-Host "$id, $($held.Name): $(if ($found) { $found } else { 'none' })"
            if ($found -ne $declared) { $faults.Add("$id has the $($held.Name) '$found', and its row says '$declared'") }
        }
    }
    foreach ($row in $rows | Where-Object { $_.id -notin $packed }) { $faults.Add("$($row.id) has a row and is not packed") }

    if ($faults.Count -gt 0) {
        $faults | ForEach-Object { Write-Host "package-dependencies: $_" -ForegroundColor Red }
        $global:LASTEXITCODE = 1
    }
}

Invoke-Stage 'tests' $SkipTests {
    $suites = Get-Project 'tests'
    if ($suites.Count -eq 0) { throw 'no test project under tests/' }
    foreach ($suite in $suites) {
        if ($SkipBuild) { dotnet build $suite.FullName @buildArgs }
        if ($global:LASTEXITCODE -eq 0) { dotnet run --project $suite.FullName --no-build -- --summary }
        if ($global:LASTEXITCODE -ne 0) { return }
    }
}

Invoke-Stage 'proofs' $SkipProofs {
    $legArgs = @{}
    if ($KitAsset) { $legArgs.KitAsset = $KitAsset }
    & (Join-Path $PSScriptRoot 'proofs/check.ps1') @legArgs
}

if ($skipped.Count -gt 0) {
    Write-Host "`nEvery stage that ran passed. NOT CHECKED by this run: $($skipped -join ', ')." -ForegroundColor Yellow
}
else {
    Write-Host "`nEvery stage passed." -ForegroundColor Green
}
exit 0
