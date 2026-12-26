# Start outside the platform checkout. Only the approved feed and consumer sources enter the box.
param([Parameter(Mandatory)][string]$Feed, [Parameter(Mandatory)][string]$Box)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$env:MCP_BUSINESS_FEED=(Resolve-Path $Feed).Path
$Box=(New-Item -ItemType Directory $Box).FullName
$env:DOTNET_CLI_HOME=$Box
$env:NUGET_PACKAGES="$Box/cache"
$env:MCP_CATALOG_OUTPUT="$Box/evidence"
Push-Location $Box
try {
    dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.2.nupkg"
    dotnet new genericmcp-business -n Partner --service partner -o consumer
    Set-Location consumer
    git init -q
    git config user.name 'Partner fixture'
    git config user.email 'partner@example.invalid'
    # Provision an approved new service, never as an R change to a registered service.
    Copy-Item "$PSScriptRoot/partner/Program.cs" Partner.Host/Program.cs
    Copy-Item "$PSScriptRoot/partner/CatalogTests.cs" Partner.Tests/CatalogTests.cs
    Copy-Item "$PSScriptRoot/partner/Visibility.cs" Partner.Host/CheckStock.cs
    Copy-Item "$PSScriptRoot/partner/VisibilityPolicy.cs" Partner.Domain/StockPolicy.cs
    Copy-Item "$PSScriptRoot/partner/CapabilityTests.cs" Partner.Tests/CapabilityTests.cs
    Copy-Item "$PSScriptRoot/partner/capabilities.lock.json" capabilities.lock.json
    '{"specVersion":"1.0","sdk":"1.0.0-preview.1","hosting":"1.0.0-preview.2","contract":"visibility.v1","mode":"registration"}' | Set-Content spec.lock.json
    $budget=(Get-Content SPEC.md -Raw).Split('## B15')[-1]
    "# Partner visibility v1`n`n登记试点，禁用单工具 R 任务。按 capabilities.lock.json 仅查本人可见的行，分别返回 order_visible 或 stock_visible。不可见返回 not_visible，禁止返回原始行。验证须通过 dotnet test 和平台目录复验。`n`n## B15$budget" | Set-Content SPEC.md
    (Get-Content Directory.Packages.props -Raw).Replace('<PackageVersion Include="GenericMcp.Business.Sdk"',
       '<PackageVersion Include="GenericMcp.Business.Hosting" Version="[1.0.0-preview.2]" /><PackageVersion Include="GenericMcp.Business.Sdk"') | Set-Content Directory.Packages.props
    (Get-Content Partner.Host/Partner.Host.csproj -Raw).Replace('<PackageReference Include="GenericMcp.Business.Sdk"',
       '<PackageReference Include="GenericMcp.Business.Hosting" /><PackageReference Include="GenericMcp.Business.Sdk"') | Set-Content Partner.Host/Partner.Host.csproj
    dotnet restore
    dotnet restore --locked-mode
    git add -- .
    git commit -qm 'Register two visibility tools'
    dotnet test -c Release --no-restore -warnaserror
    dotnet publish Partner.Host -c Release --no-restore -o "$Box/publish" -p:UseAppHost=false
    if ((git status --porcelain) -or !(Test-Path "$Box/evidence/partner.json")) { throw 'Missing evidence or untracked change' }
    git rev-parse HEAD
} finally { Pop-Location }
