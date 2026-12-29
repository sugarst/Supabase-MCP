# Start outside the platform checkout. Only the approved feed and consumer sources enter the box.
param([Parameter(Mandatory)][string]$Feed, [Parameter(Mandatory)][string]$Box)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$env:MCP_BUSINESS_FEED=(Resolve-Path $Feed).Path
$Box=(New-Item -ItemType Directory $Box).FullName
$env:DOTNET_CLI_HOME=$Box
$env:NUGET_PACKAGES="$Box/cache"
$env:MCP_CATALOG_OUTPUT="$Box/evidence"
Copy-Item "$PSScriptRoot/../../global.json" $Box
Push-Location $Box
try {
    dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.4.nupkg"
    dotnet new mcpbiz-dual -n Partner --service partner --tool1 order_seen --key1 orderId --target1 get_orders `
        --tool2 stock_seen --key2 itemId --target2 get_stock_items --field1 visibility --field2 visibility --local-dev false --no-update-check -o consumer
    Set-Location consumer
    git init -q
    git config user.name 'Partner fixture'
    git config user.email 'partner@example.invalid'
    # Only replace synthetic handlers, rules and tests in the newly generated fixture.
    Copy-Item "$PSScriptRoot/partner/Program.cs" Partner.Host/Program.cs
    Copy-Item "$PSScriptRoot/partner/Visibility.cs" Partner.Host/ReadHandler.cs
    Copy-Item "$PSScriptRoot/partner/CatalogTests.cs" Partner.Tests/CatalogTests.cs
    Copy-Item "$PSScriptRoot/partner/CapabilityTests.cs" Partner.Tests/CapabilityTests.cs
    Remove-Item -LiteralPath 'Partner.Tests/PolicyTests.cs','Partner.Tests/RegisterFixture.cs','Partner.Tests/FixtureWire.cs'
    'namespace Partner_order_seen.Domain; public static class OrderPolicy { public static string Select() => "order_visible"; }' |
        Set-Content Partner_order_seen.Domain/Policy.cs
    'namespace Partner_stock_seen.Domain; public static class StockPolicy { public static string Select() => "stock_visible"; }' |
        Set-Content Partner_stock_seen.Domain/Policy.cs
    $spec=Get-Content spec.lock.json -Raw | ConvertFrom-Json
    $spec.contract='visibility.v1'
    $spec | ConvertTo-Json | Set-Content spec.lock.json
    $cap = Get-Content capabilities.lock.json -Raw | ConvertFrom-Json
    foreach ($tool in $cap.tools) {
        $tool.columns=@{id='uuid'}
        $tool.results=@($tool.name.Replace('_seen','_visible'),'not_visible')
    }
    $cap | ConvertTo-Json -Depth 8 | Set-Content capabilities.lock.json
    $approved=(Get-FileHash capabilities.lock.json).Hash
    $budget=(Get-Content SPEC.md -Raw).Split('## B15')[-1]
    "# Partner visibility v1`n`n仅查本人可见的行，分别返回 order_visible 或 stock_visible。不可见返回 not_visible，禁止返回原始行。`n`n## B15$budget" | Set-Content SPEC.md
    dotnet restore
    dotnet restore --locked-mode
    git add -- .
    git commit -qm 'Register two visibility tools'
    dotnet test -c Release --no-restore -warnaserror
    dotnet publish Partner.Host -c Release --no-restore -o "$Box/publish" -p:UseAppHost=false "-p:ApprovedCapabilitySha256=$approved"
    if ((git status --porcelain) -or !(Test-Path "$Box/evidence/partner.json")) { throw 'Missing evidence or untracked change' }
    git rev-parse HEAD
} finally { Pop-Location }
