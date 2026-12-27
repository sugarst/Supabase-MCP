# Lab-only. Publish two isolated Order consumers. Do not touch any platform project.
param([Parameter(Mandatory)][string]$Destination, [string]$Feed = "$PSScriptRoot/../../artifacts/phase2/feed")
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
if(Test-Path $Destination){throw 'A fresh destination is required.'}
$box=(New-Item -ItemType Directory -Path $Destination).FullName
$before=$env:MCP_CATALOG_OUTPUT
$previous=$env:MCP_BUSINESS_FEED
try {
    $env:MCP_BUSINESS_FEED=(Resolve-Path $Feed).Path
    $sample="$root/samples/OrderMcp"
    $source=(New-Item -ItemType Directory -Path "$box/source").FullName
    Copy-Item "$sample/*.props","$sample/*.targets","$sample/*.slnx","$sample/NuGet.Config" $source
    foreach ($project in 'OrderMcp.Host','OrderMcp.Tests','OrderMcp.Domain') {
        New-Item -ItemType Directory -Path "$source/$project" | Out-Null
        Copy-Item "$sample/$project/*.cs","$sample/$project/*.csproj","$sample/$project/*.json" "$source/$project"
        Copy-Item "$sample/$project/obj/phase2.lock.json" "$source/$project/packages.lock.json"
    }
    dotnet restore "$source/OrderMcp.slnx" --locked-mode --packages "$box/cache"
    foreach($label in 'a','b') {
        if ($label -eq 'b') {
            $path="$source/OrderMcp.Domain/OrderPolicy.cs"
            # Change implementation only. Do not change the approved equality semantics.
            $rule=[IO.File]::ReadAllText($path).Replace('actual == expected;', 'expected == actual;')
            [IO.File]::WriteAllText($path,$rule)
        }
        $env:MCP_CATALOG_OUTPUT="$box/evidence-$label"
        dotnet test "$source/OrderMcp.slnx" -c Release --no-restore -warnaserror
        dotnet publish "$source/OrderMcp.Host" -c Release --no-restore -p:UseAppHost=false -o "$box/$label"
    }
    $delta=Compare-Object (Get-ChildItem "$box/a" -Filter *.dll | Get-FileHash) (Get-ChildItem "$box/b" -Filter *.dll | Get-FileHash) -Property Hash -PassThru
    if ($delta.Count -ne 2 -or ($delta | Where-Object { (Split-Path $_.Path -Leaf) -ne 'OrderMcp.Domain.dll' })) {
        throw 'Expected exactly one different Domain assembly'
    }
    if ((Get-FileHash "$box/evidence-a/order.json").Hash -ne (Get-FileHash "$box/evidence-b/order.json").Hash) {throw 'Contract drift'}
    Write-Output "PASS isolated order A/B: only OrderMcp.Domain.dll changed"
} finally {
    $env:MCP_CATALOG_OUTPUT=$before
    $env:MCP_BUSINESS_FEED=$previous
}
