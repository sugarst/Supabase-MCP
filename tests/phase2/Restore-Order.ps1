# PowerShell 7. Run after pack, from the repository root. Never update tracked third party hashes.
param([ValidateSet('OrderMcp','InventoryMcp')] [string]$Solution = 'OrderMcp',
      [string]$Feed = "$PSScriptRoot/../../artifacts/phase2/feed")
$ErrorActionPreference = 'Stop'
# Candidate-only path. Shipped consumers use the immutable feed + --locked-mode directly.
$env:MCP_BUSINESS_FEED = (Resolve-Path $Feed).Path
$hashes = @{}
foreach ($project in "$Solution.Domain","$Solution.Host","$Solution.Tests") {
    $dir = Join-Path "samples/$Solution" $project
    $lock = Get-Content -Raw -LiteralPath "$dir/packages.lock.json" | ConvertFrom-Json -AsHashtable
    foreach ($entry in $lock.dependencies.'net10.0'.GetEnumerator()) {
        if ($entry.Key -notmatch '^GenericMcp\.(Core|Business\.(Contracts|Client|Hosting|Sdk|Testing|Analyzers))$') { continue }
        $name = $entry.Key
        $version = $entry.Value.resolved
        $file = Join-Path $env:MCP_BUSINESS_FEED "$name.$version.nupkg"
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA512).Hash
        $hashes[$name] = $hash
        $entry.Value.contentHash = [Convert]::ToBase64String([Convert]::FromHexString($hash))
    }
    $null = New-Item -ItemType Directory -Force "$dir/obj"
    $lock | ConvertTo-Json -Depth 50 | Set-Content -Encoding utf8NoBOM "$dir/obj/phase2.lock.json"
}
$key = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
    [Text.Encoding]::UTF8.GetBytes(($hashes.Values | Sort-Object) -join ',')))
$cache = Join-Path $env:MCP_BUSINESS_FEED "../packages/$($key.Substring(0,16))"
dotnet restore "samples/$Solution/$Solution.slnx" --locked-mode --packages $cache -p:NuGetLockFilePath=obj/phase2.lock.json
if ($LASTEXITCODE) { throw "$Solution restore failed" }
