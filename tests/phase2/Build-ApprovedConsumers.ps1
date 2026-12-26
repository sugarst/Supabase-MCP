# Use reviewed, fixed first-party nupkg and lock bytes. No pack, platform solution or platform source imports.
param([Parameter(Mandatory)][string]$Destination,
      [Parameter(Mandatory)][string]$Feed,
      [Parameter(Mandatory)][string]$Consumers,
      [Parameter(Mandatory)][string]$Locks)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$feedPath=(Resolve-Path $Feed).Path
$sources=(Resolve-Path $Consumers).Path
$lockRoot=(Resolve-Path $Locks).Path
$root=(New-Item -ItemType Directory $Destination).FullName
$prevFeed=$env:MCP_BUSINESS_FEED
$prevOutput=$env:MCP_CATALOG_OUTPUT
function Get-PackageEvidence {
    $map=[ordered]@{}
    foreach ($file in Get-ChildItem "$feedPath/*.nupkg" | Sort-Object Name) {
        $map[$file.Name]=(Get-FileHash $file.FullName).Hash.ToLowerInvariant()
    }
    return ($map | ConvertTo-Json -Compress)
}
$before=Get-PackageEvidence
try {
    $env:MCP_BUSINESS_FEED=$feedPath
    foreach ($name in 'InventoryMcp','OrderMcp') {
        $source="$sources/$name"
        $repo=(New-Item -ItemType Directory "$root/$name").FullName
        Copy-Item "$source/*.props","$source/*.targets","$source/*.slnx","$source/NuGet.Config" $repo
        foreach ($p in "$name.Domain","$name.Host","$name.Tests") {
            New-Item -ItemType Directory "$repo/$p" | Out-Null
            Copy-Item "$source/$p/*.cs","$source/$p/*.csproj","$source/$p/*.json" "$repo/$p"
            Copy-Item "$lockRoot/$name/$p/packages.lock.json" "$repo/$p/packages.lock.json"
        }
        Push-Location $repo
        try {
            git init -q
            git config user.name 'MCP acceptance'
            git config user.email 'acceptance@example.invalid'
            git config core.autocrlf false
            "bin/`nobj/`nTestResults/" | Set-Content .gitignore -Encoding utf8NoBOM
            git add -- .
            git commit -qm "Approved locked $name consumer"
            $revisions=if ($name -eq 'OrderMcp') { 'a','b' } else { 'inventory' }
            foreach ($version in $revisions) {
                if ($version -eq 'b') {
                    $file='OrderMcp.Domain/OrderPolicy.cs'
                    $policy=[IO.File]::ReadAllText("$repo/$file")
                    [IO.File]::WriteAllText("$repo/$file",$policy.Replace('actual == expected;', 'expected == actual;'))
                    git commit -qm 'Change only comparison order in domain rules' -- $file
                    if ((git diff --name-only HEAD~1 HEAD) -ne $file) { throw 'Rule scope' }
                }
                $env:MCP_CATALOG_OUTPUT="$root/evidence-$version"
                dotnet restore "$name.slnx" --locked-mode --packages "$root/cache-$name"
                dotnet test "$name.slnx" -c Release --no-restore -warnaserror
                dotnet publish "$name.Host" -c Release --no-restore -p:UseAppHost=false -p:DebugType=None -p:IncludeSourceRevisionInInformationalVersion=false -o "$root/$version"
                if (git status --porcelain) { throw 'Consumer source drift' }
                git rev-parse HEAD | Set-Content "$root/$version.commit" -Encoding ascii
            }
        } finally { Pop-Location }
    }
    if ($before -cne (Get-PackageEvidence)) { throw 'Feed changed' }
    $before | Set-Content "$root/packages.json" -Encoding utf8NoBOM
    $left=Get-ChildItem "$root/a" -File | Sort-Object Name
    $right=Get-ChildItem "$root/b" -File | Sort-Object Name
    if (Compare-Object $left.Name $right.Name) { throw 'Different artifacts' }
    $delta=@($left | Where-Object {
        (Get-FileHash $_.FullName).Hash -ne (Get-FileHash "$root/b/$($_.Name)").Hash
    })
    if ($delta.Count -ne 1 -or $delta[0].Name -ne 'OrderMcp.Domain.dll') {
        throw "Unexpected delta $($delta.Name)"
    }
    if ((Get-FileHash "$root/evidence-a/order.json").Hash -ne (Get-FileHash "$root/evidence-b/order.json").Hash) {
        throw 'Order contract drift'
    }
    Write-Output 'PASS separate commits, fixed feed and locks, only OrderMcp.Domain.dll changed'
} finally {
    $env:MCP_BUSINESS_FEED=$prevFeed
    $env:MCP_CATALOG_OUTPUT=$prevOutput
}
