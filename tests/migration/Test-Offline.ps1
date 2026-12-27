#requires -Version 7.4
# Run already-built binaries against copied SDK evidence. No installer or legacy renderer.
param([string]$Evidence=$env:MCP_CATALOG_OUTPUT)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$inputDir=(Resolve-Path $Evidence).Path
$previous=$env:PATH,$env:MCP_CATALOG_OUTPUT,$env:MCP_CATALOG_IMAGES
$box=[IO.Directory]::CreateTempSubdirectory('mcp-offline-')
Push-Location $root
try {
    $tools=foreach ($exe in 'dotnet','git','kubectl') {
        (Get-Command $exe -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
    if ($IsWindows) {
        $env:PATH=(@($tools | ForEach-Object { Split-Path $_ })+"$env:SystemRoot\System32") -join ';'
    } else {
        $bin=$box.CreateSubdirectory('bin').FullName
        foreach ($tool in $tools) {
            $null=[IO.File]::CreateSymbolicLink("$bin/$(Split-Path $tool -Leaf)",$tool)
        }
        $env:PATH=$bin
    }
    if (Get-Command node,npm,python,python3,py -CommandType Application -ErrorAction SilentlyContinue) {
        throw 'Unexpected runtime on restricted PATH'
    }
    $out=$box.CreateSubdirectory('evidence').FullName
    $env:MCP_CATALOG_OUTPUT=$out
    $env:MCP_CATALOG_IMAGES=$null
    foreach ($key in 'generic','generic-extended','inventory','stock','order','delegation','discovery','partner') {
        Copy-Item -LiteralPath "$inputDir/$key.json" -Destination $out
    }
    $cat='tools/GenericMcp.Catalog/bin/Release/net10.0/GenericMcp.Catalog.dll'
    $integration='tests/GenericMcp.Integration.Runner/bin/Release/net10.0/GenericMcp.Integration.Runner.dll'
    $runner='tests/GenericMcp.K3s.Runner/bin/Release/net10.0/GenericMcp.K3s.Runner.dll'
    $preflight=dotnet $integration containers | ConvertFrom-Json
    if (!$preflight.offlineOnly -or $preflight.p0.cacheVerified -or $preflight.phase1[-1].action -ne 'cleanup') {
        throw 'Invalid container preflight'
    }
    $null=dotnet $cat check $out
    dotnet $cat release "$out/read-only"
    dotnet $cat baseline
    dotnet $cat check-overlays
    dotnet $cat business
    dotnet $cat business --inventory-only
    dotnet $cat business --partners
    $review=dotnet $cat rehearse "$out/review"
    dotnet $integration rehearse $review
    $realm='["synthetic-a","synthetic-b"]' | dotnet $runner realm | ConvertFrom-Json
    if ($realm.realm -ne 'mcp') { throw 'Unexpected realm' }
    Write-Output 'PASS offline container preflight, catalog, rehearsal, ledger and realm without Python or Node on PATH'
} finally {
    $env:PATH,$env:MCP_CATALOG_OUTPUT,$env:MCP_CATALOG_IMAGES=$previous
    Pop-Location
    if ($box.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $box.Name -like 'mcp-offline-*') {
        $box.Delete($true)
    }
}
