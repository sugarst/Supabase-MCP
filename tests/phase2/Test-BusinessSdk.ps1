# A third consumer built solely from the packed template and NuGet feed.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$box = (New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ("mcp-template-"+[guid]::NewGuid()))).FullName
$feed = "$root/artifacts/phase2/feed"
$prior = @{}
foreach ($key in 'DOTNET_CLI_HOME','MCP_BUSINESS_FEED','MCP_CATALOG_OUTPUT','NUGET_PACKAGES') {
    $prior[$key] = [Environment]::GetEnvironmentVariable($key)
}
Push-Location $box
try {
    $env:DOTNET_CLI_HOME = $box
    $env:MCP_BUSINESS_FEED = $feed
    $env:NUGET_PACKAGES = "$box/cache"
    $env:MCP_CATALOG_OUTPUT = "$box/observed"
    dotnet new install "$feed/GenericMcp.Business.Templates.1.0.0-preview.1.nupkg"
    dotnet new genericmcp-business -n Warehouse --service warehouse -o consumer
    dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.1 --tool-path "$box/bin" --source $feed
    Set-Location consumer
    dotnet restore
    dotnet test -c Release --no-restore -warnaserror
    git init -q
    git config user.name "SDK Fixture"
    git config user.email "fixture@example.invalid"
    git add -- .
    git commit -qm baseline
    $file='Warehouse.Domain/StockPolicy.cs'
    $original=Get-Content $file -Raw
    $task=@{
        taskId='FIX-01'; changeClass='R'; specVersion='1.0'; service='warehouse'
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
    $original.Replace('available >= required','required <= available') | Set-Content $file
    git commit -qam equivalent
    Test-TaskResult 0 'verified'
    $task.capabilities[0].maxCalls=2
    Test-TaskResult 3 'AI007'
    $task.capabilities[0].maxCalls=1
    $original.Replace('available >= required','System.IO.File.Exists("unauthorized")') | Set-Content $file
    git commit -qam external
    Test-TaskResult 2 'AI003'
    $original.Replace('available >= required','available > required') | Set-Content $file
    git commit -qam drift
    Test-TaskResult 2 'AI006|AI004'
    Add-Content 'Warehouse.Host/Program.cs' '// forbidden'
    git commit -qam boundary
    Test-TaskResult 2 'AI001'
    Write-Output "PASS third consumer and negative controls"
} finally {
    Pop-Location
    foreach ($key in $prior.Keys) { [Environment]::SetEnvironmentVariable($key,$prior[$key]) }
}
