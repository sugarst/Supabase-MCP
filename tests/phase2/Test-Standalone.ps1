# Copy only consumer inputs and candidate packages to an unrelated directory.
# No inherited MSBuild files, project checkout or credentials required.
param([string]$Feed = "$PSScriptRoot/../../artifacts/phase2/feed")
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$box = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("mcp-consumers-"+[guid]::NewGuid()))).FullName
$previous = $env:MCP_BUSINESS_FEED
$previousOutput = $env:MCP_CATALOG_OUTPUT
try {
    $env:MCP_BUSINESS_FEED = "$box/packages"
    $env:MCP_CATALOG_OUTPUT = "$box/evidence"
    New-Item -ItemType Directory -Path $env:MCP_BUSINESS_FEED,$env:MCP_CATALOG_OUTPUT | Out-Null
    Copy-Item "$Feed/*.nupkg" $env:MCP_BUSINESS_FEED
    foreach ($s in 'InventoryMcp','OrderMcp') {
        $source = "$root/samples/$s"
        $dest = "$box/$s"
        New-Item -ItemType Directory -Path $dest | Out-Null
        Copy-Item "$source/*.props","$source/*.targets","$source/*.slnx","$source/NuGet.Config" $dest
        foreach ($name in "$s.Domain","$s.Host","$s.Tests") {
            New-Item -ItemType Directory -Path "$dest/$name" | Out-Null
            Copy-Item "$source/$name/*.cs","$source/$name/*.csproj","$source/$name/*.json" "$dest/$name"
            # CI candidate lock has only the local, first-party package hashes refreshed.
            Copy-Item "$source/$name/obj/phase2.lock.json" "$dest/$name/packages.lock.json"
        }
        Push-Location $dest
        try {
            dotnet restore --locked-mode --packages "$box/cache"
            dotnet test --no-restore -c Release -warnaserror
        } finally { Pop-Location }
    }
    Push-Location $root
    try {
        dotnet run --project tools/GenericMcp.Catalog -c Release --no-restore -- baseline --business-only $env:MCP_CATALOG_OUTPUT
    } finally { Pop-Location }
    Write-Output "Independent consumer evidence: $box"
} finally {
    $env:MCP_BUSINESS_FEED = $previous
    $env:MCP_CATALOG_OUTPUT = $previousOutput
}
