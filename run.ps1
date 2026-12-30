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
      5. package   Fuaran.Route packed to artifacts/pack/ and its dependencies held to FSharp.Core alone.
      6. tests     The Expecto suite: the corpus, drawn surfaces, the differential and the claims ladder.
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

Invoke-Stage 'package' $SkipTests {
    $out = Join-Path 'artifacts' 'pack'
    if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Recurse -Force }
    dotnet pack src/Fuaran.Route/Fuaran.Route.fsproj -c Debug -o $out @buildArgs
    if ($global:LASTEXITCODE -ne 0) { return }
    $package = @(Get-ChildItem -LiteralPath $out -Filter 'Fuaran.Route.*.nupkg')
    if ($package.Count -ne 1) { throw "expected one package in $out, found $($package.Count)" }
    $zip = [System.IO.Compression.ZipFile]::OpenRead($package[0].FullName)
    try {
        $reader = [System.IO.StreamReader]::new($zip.GetEntry('Fuaran.Route.nuspec').Open())
        $nuspec = [xml] $reader.ReadToEnd()
    }
    finally { $zip.Dispose() }
    $dependencies = @($nuspec.GetElementsByTagName('dependency') | ForEach-Object { $_.GetAttribute('id') })
    Write-Host "the package depends on: $($dependencies -join ', ')"
    if ("$dependencies" -ne 'FSharp.Core') {
        Write-Host 'Fuaran.Route depends on FSharp.Core and on nothing else' -ForegroundColor Red
        $global:LASTEXITCODE = 1
    }
}

Invoke-Stage 'tests' $SkipTests {
    if ($SkipBuild) { dotnet build tests/Fuaran.Route.Tests/Fuaran.Route.Tests.fsproj @buildArgs }
    if ($global:LASTEXITCODE -eq 0) { dotnet run --project tests/Fuaran.Route.Tests --no-build -- --summary }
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
