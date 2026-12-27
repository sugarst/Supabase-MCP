# A third consumer built solely from the packed template and NuGet feed.
param([string]$Feed = "$PSScriptRoot/../../artifacts/phase2/feed")
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$box = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("mcp-template-"+[guid]::NewGuid()))).FullName
$feed = (Resolve-Path -LiteralPath $Feed).Path
$prior = @{}
foreach ($key in 'DOTNET_CLI_HOME','MCP_BUSINESS_FEED','MCP_CATALOG_OUTPUT','NUGET_PACKAGES','FIXTURE_RESERVE') {
    $prior[$key] = [Environment]::GetEnvironmentVariable($key)
}
Copy-Item "$root/global.json" $box
Push-Location $box
try {
    $env:DOTNET_CLI_HOME = $box
    $env:MCP_BUSINESS_FEED = $feed
    $env:NUGET_PACKAGES = "$box/cache"
    $env:MCP_CATALOG_OUTPUT = "$box/observed"
    dotnet new install "$feed/GenericMcp.Business.Templates.1.0.0-preview.3.nupkg"
    dotnet new mcpbiz -n Warehouse --service warehouse --tool check_stock --target get_stock_items --key itemId --local-dev false -o consumer --no-update-check
    dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.3 --tool-path "$box/bin" --source $feed
    Set-Location consumer
    $profile = Get-Content capabilities.lock.json -Raw | ConvertFrom-Json
    if ($profile.service -ne 'warehouse' -or $profile.tools[0].maxCalls -ne 1 -or
        (Get-Content spec.lock.json -Raw | ConvertFrom-Json).contract -ne 'warehouse.v1') {
        throw 'Missing template locks or invalid profile'
    }
    'public class EqualityTest { [Fact] public void Boundary() => Assert.True(Warehouse.Domain.Policy.MeetsThreshold(5)); }' |
        Set-Content Warehouse.Tests/EqualityTest.cs
    dotnet restore
    dotnet test -c Release --no-restore -warnaserror
    git init -q
    git config user.name "SDK Fixture"
    git config user.email "fixture@example.invalid"
    git add -- .
    git commit -qm baseline
    $file='Warehouse.Domain/Policy.cs'
    $original=Get-Content $file -Raw
    $task=@{
        taskId='FIX-01'; changeClass='R'; specVersion='1.2'; service='warehouse'
        base=(git rev-parse HEAD); allowedFiles=@($file); tool='warehouse__check_stock'
        snapshot=(Get-FileHash "$box/observed/warehouse.json").Hash.ToLowerInvariant()
        capabilities=@(@{target='get_stock_items';from='itemId';to='id';maxCalls=1})
    }
    function Test-TaskResult([int]$code,[string]$reason) {
        $task | ConvertTo-Json -Depth 8 | Set-Content "$box/task.json" -Encoding utf8NoBOM
        $PSNativeCommandUseErrorActionPreference=$false
        $result = & "$box/bin/mcpbiz" verify --task "$box/task.json" --format json
        if ($LASTEXITCODE -ne $code -or ($result | ConvertFrom-Json).reason -notmatch $reason) {
            throw "Unexpected verifier result $result"
        }
        Write-Output $result
    }
    # Equivalent rewrite preserves the frozen equality boundary.
    $original.Replace('score >= 5','5 <= score') | Set-Content $file
    git commit -qam equivalent
    Test-TaskResult 0 'verified'
    $equivalent = git rev-parse HEAD
    $test='Warehouse.Tests/AdditionalTests.cs'
    $task.allowedFiles=@($file,$test)
    'public class AdditionalTests { [Fact] public void Arithmetic() => Assert.NotEmpty(nameof(AdditionalTests)); }' | Set-Content $test
    git add -- $test
    git commit -qm supplemental
    Test-TaskResult 0 'verified'
    git switch --detach --quiet $equivalent
    $task.allowedFiles=@($file)
    $task.capabilities[0].maxCalls=2
    Test-TaskResult 3 'AI007'
    $task.capabilities[0].maxCalls=1
    $original.Replace('score >= 5','System.IO.File.Exists("unauthorized")') | Set-Content $file
    git commit -qam external
    Test-TaskResult 2 'AI003'
    foreach ($body in '{ while (true) { } }','{ for (;;) { } }','=> MeetsThreshold(score);') {
        $original.Replace('=> score >= 5;', $body) | Set-Content $file
        git commit -qam resource-boundary
        Test-TaskResult 2 'AI003'
    }
    $original.Replace('score >= 5','score > 5') | Set-Content $file
    git commit -qam drift
    Test-TaskResult 2 'AI006|AI004'
    $original.Replace('score >= 5','score >= 10') | Set-Content $file
    git commit -qam reserve-on-fixed-v1
    Test-TaskResult 2 'AI006|AI004'
    # Each case starts from the independently approved change. No carry-over between rejections.
    foreach ($path in 'Warehouse.Host/Program.cs','Directory.Packages.props','src/Framework.cs',
                       'catalog/services.json','catalog/business/isolation.v1.json','SPEC.md','tools/verifier.cs','Warehouse.Tests/CatalogTests.cs') {
        git switch --detach --quiet $equivalent
        if ($path -eq 'Warehouse.Tests/CatalogTests.cs') {
            git rm -q -- $path
        } else {
            $parent=Split-Path $path
            if ($parent) { New-Item -ItemType Directory -Force $parent | Out-Null }
            Add-Content $path '// forbidden'
            git add -- $path
        }
        git commit -qm boundary
        Test-TaskResult 2 'AI001'
    }

    # Create a separate, synthetic v2 product BEFORE freezing its approved baseline.
    # None of the following setup edits are part of the single-file R candidate.
    Set-Location $box
    & "$root/tests/phase2/New-ReserveFixture.ps1" -Destination "$box/pilot"
    Set-Location pilot
    $file='Reserve.Domain/StockPolicy.cs'
    $hostFile='Reserve.Host/Program.cs'
    $env:FIXTURE_RESERVE='5'
    dotnet restore
    dotnet test -c Release --no-restore -warnaserror
    git init -q
    git config user.name "SDK Fixture"
    git config user.email "fixture@example.invalid"
    git add -- .
    git commit -qm pilot-baseline
    $task.taskId='INV-042'
    $task.service='reserve'
    $task.base=git rev-parse HEAD
    $task.tool='reserve__check_stock_v2'
    $task.allowedFiles=@($file)
    $task.snapshot=(Get-FileHash "$box/observed/reserve.json").Hash.ToLowerInvariant()
    $env:FIXTURE_RESERVE='10'
    (Get-Content $file -Raw).Replace('required >= 5','required >= 10') | Set-Content $file
    git commit -qam pilot-approved-delta
    Test-TaskResult 0 'verified'
    Write-Output "PASS third consumer and negative controls"
} finally {
    Pop-Location
    foreach ($key in $prior.Keys) { [Environment]::SetEnvironmentVariable($key,$prior[$key]) }
}
