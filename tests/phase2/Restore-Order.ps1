# PowerShell 7. Run after pack, from the repository root. Never update tracked third party hashes.
param([ValidateSet('OrderMcp','InventoryMcp')] [string]$Solution = 'OrderMcp')
$ErrorActionPreference = 'Stop'
$package=Get-Item artifacts/phase2/feed/GenericMcp.Core.0.4.0.nupkg
$hash=(Get-FileHash -LiteralPath $package.FullName -Algorithm SHA512).Hash
$cache=Join-Path $package.Directory.Parent.FullName ("packages/"+$hash.Substring(0,16))
foreach ($project in "$Solution.Host","$Solution.Tests") {
    $dir = Join-Path "samples/$Solution" $project
    $lock = Get-Content -Raw -LiteralPath "$dir/packages.lock.json" | ConvertFrom-Json -AsHashtable
    $core = $lock.dependencies.'net10.0'.'GenericMcp.Core'
    if ($core.resolved -ne '0.4.0') { throw 'Review Core version and dependency graph before changing the candidate.' }
    $core.contentHash = [Convert]::ToBase64String([Convert]::FromHexString($hash))
    $null = New-Item -ItemType Directory -Force "$dir/obj"
    $lock | ConvertTo-Json -Depth 50 | Set-Content -Encoding utf8NoBOM "$dir/obj/phase2.lock.json"
}
dotnet restore "samples/$Solution/$Solution.slnx" --locked-mode --packages $cache -p:NuGetLockFilePath=obj/phase2.lock.json
if ($LASTEXITCODE) { throw "$Solution restore failed" }
