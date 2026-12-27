#requires -Version 7.4
param([string]$Evidence=$env:MCP_CATALOG_OUTPUT)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$box=[IO.Directory]::CreateTempSubdirectory('mcp-compile-')
$work=$box.FullName
$inputs=$box.CreateSubdirectory('inputs').FullName
$projection=$box.CreateSubdirectory('projection').FullName
$oldImages=$env:MCP_CATALOG_IMAGES
$oldEvidence=$env:MCP_CATALOG_OUTPUT
$env:MCP_CATALOG_IMAGES=$null
$registry="$work/registration.json"
$compiler='tools/GenericMcp.Catalog/bin/Release/net10.0/GenericMcp.Catalog.dll'
function Get-Sha([string]$File) { (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant() }
function Invoke-Candidate([string]$Name,[switch]$Reject,[string]$Sha=(Get-Sha $registry)) {
    $PSNativeCommandUseErrorActionPreference=$false
    dotnet $compiler compile $registry $Sha $inputs "$work/$Name"
    if ($Reject) {
        if (!$LASTEXITCODE -or (Test-Path "$work/$Name")) { throw "Accepted invalid candidate $Name" }
    } elseif ($LASTEXITCODE) { throw "Compilation failed $Name" }
}
function Assert-Rejected([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw 'Unexpected projection acceptance'
}
Push-Location "$PSScriptRoot/../.."
try {
    Copy-Item -LiteralPath "$Evidence/discovery.json" -Destination $inputs
    $pins=@{'discovery.json'=(Get-Sha "$inputs/discovery.json")}
    $reg=@{snapshots=$pins;isolation=@{};registration=@{contracts=@();releases=@(@{revision=1;services=@()})
        data=@{resources=@();profile=@{releaseId='empty';tables=@{};views=@{}}}}}
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate empty
    if ((Get-Content "$work/empty/r1/contracts.json" -Raw | ConvertFrom-Json -AsHashtable).Count -ne 3) { throw 'Unexpected empty profile' }
    Invoke-Candidate wrongApproval -Reject -Sha ('0'*64)
    Copy-Item -LiteralPath "$Evidence/stock.json" -Destination $inputs
    (Get-Content "$Evidence/inventory.json" -Raw).Replace('"inventory"','"orchid"').Replace('"inventory.check"','"orchid.check"') |
        Set-Content "$inputs/orchid.json"
    $pins['stock.json']=Get-Sha "$inputs/stock.json"
    $pins['orchid.json']=Get-Sha "$inputs/orchid.json"
    $reg.isolation.orchid='read-v1'
    $reg.registration=(Get-Content catalog/business/inventory-only.json -Raw).Replace('"inventory"','"orchid"').Replace('"inventory.check"','"orchid.check"') | ConvertFrom-Json -AsHashtable
    $reg.registration.data.profile=Get-Content catalog/stock-items.example.json -Raw | ConvertFrom-Json -AsHashtable
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    $images=@{}
    foreach ($key in 'generic','gateway','delegation','postgrest','psql','edge','orchid') {
        $images[$key]='sha256:'+('1'*64)
    }
    $env:MCP_CATALOG_IMAGES="$work/locks.json"
    $env:MCP_CATALOG_OUTPUT=$inputs
    $images | ConvertTo-Json | Set-Content $env:MCP_CATALOG_IMAGES
    Invoke-Candidate newService
    $prior="$work/newService/r1"
    @{profile='registered';registry=$registry;registrySha256=(Get-Sha $registry);directory="$work/newService/r2";revision=2
        previous=@{directory=$prior;manifestSha256=(Get-Sha "$prior/manifest.json")};environment='offline';visibility=@{}} |
        ConvertTo-Json | Set-Content "$work/request.json"
    $plan=dotnet $compiler plan "$work/request.json" | ConvertFrom-Json
    if (!$plan.planSha256) { throw 'Missing registered plan' }
    $contracts=Get-Content "$work/newService/r2/contracts.json" -Raw | ConvertFrom-Json -AsHashtable
    if ($contracts.Count -ne 8 -or !$contracts.Contains('orchid__check_stock')) { throw 'Incorrect service registration' }
    Add-Content "$inputs/orchid.json" ' '
    Invoke-Candidate drift -Reject
    $pins['orchid.json']=Get-Sha "$inputs/orchid.json"
    $reg.registration.contracts+=$reg.registration.contracts[0]
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate duplicate -Reject

    $catalog="$work/newService/r2/generic.json"
    $files=@{}
    foreach ($item in Get-ChildItem samples/InventoryMcp/Generated/*.cs) {
        Copy-Item -LiteralPath $item.FullName -Destination $projection
        $files[$item.Name]=Get-Sha $item.FullName
    }
    @{releaseId=$reg.registration.data.profile.releaseId;catalogSha256=(Get-Sha $catalog);files=$files} |
        ConvertTo-Json | Set-Content "$projection/projection.json"
    $argsMap=@{Source=$projection;Catalog=$catalog;ApprovedSha256=(Get-Sha "$projection/projection.json")}
    $publish='./tools/GenericMcp.Generator/Publish-Projection.ps1'
    & $publish @argsMap -Destination "$work/out"
    if (!(Test-Path "$work/out/GenericMcp.Host.dll")) { throw 'Missing host' }
    # A valid digest is insufficient when the generated source describes a different projection.
    $bad="$work/narrow.json"
    $profile=Get-Content $catalog -Raw | ConvertFrom-Json -AsHashtable
    $profile.tables.stock_items.columns=@('id','sku')
    $profile | ConvertTo-Json -Depth 20 | Set-Content $bad
    $original=Get-Content "$projection/projection.json" -Raw
    $wrong=$original | ConvertFrom-Json -AsHashtable
    $wrong.catalogSha256=Get-Sha $bad
    $wrong | ConvertTo-Json | Set-Content "$projection/projection.json"
    $badSha=Get-Sha "$projection/projection.json"
    Assert-Rejected { & $publish -Source $projection -Catalog $bad -ApprovedSha256 $badSha -Destination "$work/narrow" }
    if (Test-Path "$work/narrow") { throw 'Rejected projection was published' }
    [IO.File]::WriteAllText("$projection/projection.json",$original)
    Add-Content "$projection/StockItemsRow.cs" ' '
    Assert-Rejected { & $publish @argsMap -Destination "$work/tamper" }
    Set-Content "$projection/Unexpected.cs" ' '
    Assert-Rejected { & $publish @argsMap -Destination "$work/extra" }
    # Exercise the actual rendered archive, including the gateway and per-tool credentials.
    $lab=$box.CreateSubdirectory('lab').FullName
    $reg.registration=Get-Content catalog/business/services.json -Raw | ConvertFrom-Json -AsHashtable
    $reg.registration.contracts=@($reg.registration.contracts[0])
    $reg.registration.releases=@($reg.registration.releases[0])
    $reg.registration.data.resources=@($reg.registration.data.resources[0])
    $reg.registration.data.profile=Get-Content catalog/combined.example.json -Raw | ConvertFrom-Json -AsHashtable
    $reg.registration.data.profile.tables.Remove('stock_items')
    $reg.isolation=@{order='read-v1'}
    $reg.snapshots=@{}
    foreach ($id in 'discovery','generic','order') {
        Copy-Item -LiteralPath "$Evidence/$id.json" -Destination $lab
        $reg.snapshots["$id.json"]=Get-Sha "$lab/$id.json"
    }
    $inputs=$lab
    $images.Remove('orchid')
    $images['order']='sha256:'+('1'*64)
    $images | ConvertTo-Json | Set-Content $env:MCP_CATALOG_IMAGES
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate labBundle
    $archive="$work/labBundle/r1"
    $approved=Get-Sha "$archive/manifest.json"
    $refs=@{}
    foreach ($name in 'db','auth','kc','adapter','edge','postgrest','router','generic','order','delegation') {
        $refs[$name]="registry.example.invalid/lab/$name@sha256:"+('1'*64)
    }
    $refs | ConvertTo-Json | Set-Content "$lab/images.json"
    $runner='tests/GenericMcp.K3s.Runner/bin/Release/net10.0/GenericMcp.K3s.Runner.dll'
    foreach ($mode in 'm0','m1','m2','m3','m4') {
        $trace=dotnet $runner simulate $mode $lab $archive --approved $approved | ConvertFrom-Json
        if (!$trace.cleaned -or !$trace.offlineOnly -or $trace.profile -ne $mode -or $trace.planSha256 -cnotmatch '^[a-f0-9]{64}$') { throw "Bad simulation $mode" }
        Write-Output "PASS $mode rendered deployment simulation"
    }
    # The final M4 simulation and preflight use different disposable namespace names.
    # Use inert placeholders to test input binding only, without a cluster or kubeconfig.
    $resources=@{}
    foreach ($step in $trace.steps) {
        if ($step.action -in 'certificate','configuration','foundation','guard','fixture') {
            $resources["$($step.action)/$($step.target)"]=@{input=$step.sha256;objects=@(
                @{apiVersion='v1';kind='ConfigMap';metadata=@{name="placeholder-$($resources.Count)"}}
            )}
        }
    }
    $rsa=[Security.Cryptography.RSA]::Create(3072)
    try { $pub=$rsa.ExportParameters($false) } finally { $rsa.Dispose() }
    function ConvertTo-Base64Url([byte[]]$Bytes) {
        [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')
    }
    $spec=@{profile='m4';archive=$approved;images=$refs;planSha256=$trace.planSha256
        server='https://test.invalid';configSha256='1'*64;resources=$resources
        publicJwks=@{keys=@(@{kid='lab-1';kty='RSA';n=(ConvertTo-Base64Url $pub.Modulus);e=(ConvertTo-Base64Url $pub.Exponent)})}}
    $path="$work/lab.json"
    $spec | ConvertTo-Json -Depth 15 | Set-Content $path
    $options=@('verify-lab','m4',$lab,$archive,'--approved',$approved,'--lab',$path,'--lab-sha256')
    $result=dotnet $runner @options (Get-Sha $path) | ConvertFrom-Json
    if (!$result.offlineOnly -or $result.planSha256 -cne $trace.planSha256) { throw 'Lab preflight mismatch' }
    $spec.planSha256='0'*64
    $spec | ConvertTo-Json -Depth 15 | Set-Content $path
    $PSNativeCommandUseErrorActionPreference=$false
    $errorText=dotnet $runner @options (Get-Sha $path) 2>&1
    if ($LASTEXITCODE -ne 1 -or "$errorText" -notmatch 'unapproved lab plan') { throw 'Plan drift check failed' }
    $PSNativeCommandUseErrorActionPreference=$true
    Write-Output 'PASS offline M4 lab preflight and plan drift rejection'
    Write-Output 'PASS empty, custom registration, pins, duplicate rejection, approved publish and tamper checks'
} finally {
    $env:MCP_CATALOG_IMAGES=$oldImages
    $env:MCP_CATALOG_OUTPUT=$oldEvidence
    Pop-Location
    if ($box.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $box.Name -like 'mcp-compile-*') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
