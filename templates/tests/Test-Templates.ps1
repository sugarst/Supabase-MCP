# Consume only the packed artifact. No platform project references or repository-scoped NuGet cache.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Feed,
    [Parameter(Mandatory)][string]$HostLock
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$Feed = (Resolve-Path -LiteralPath $Feed).Path
Import-Module "$PSScriptRoot/McpPackages.psm1" -Force -Scope Local
$release = Get-McpRelease
$expected = (Get-Content -LiteralPath $HostLock -Raw | ConvertFrom-Json -AsHashtable).dependencies.'net10.0'
$package = Join-Path $Feed "GenericMcp.Business.Templates.$($release.business).nupkg"
$box = [IO.Directory]::CreateTempSubdirectory('mcp-templates-').FullName
$prior = @{}
foreach ($key in 'DOTNET_CLI_HOME','MCP_BUSINESS_FEED','MCP_CATALOG_OUTPUT','NUGET_PACKAGES','MCP_FIXTURE_SCORE_FIVE') {
    $prior[$key] = [Environment]::GetEnvironmentVariable($key)
}

function Test-ResolvedPackages([string]$Path, [string]$Hosting) {
    $actual = (Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable).dependencies.'net10.0'
    $names = @($expected.Keys | Where-Object { $_ -match '^ModelContextProtocol(\.|$)' })
    if ($names.Count -lt 3 -or (Compare-Object $names @($actual.Keys | Where-Object { $_ -match '^ModelContextProtocol(\.|$)' }))) {
        throw "Different MCP package set in $Path"
    }
    foreach ($name in $names) {
        if ($actual[$name].resolved -cne $expected[$name].resolved -or
            $actual[$name].contentHash -cne $expected[$name].contentHash) {
            throw "$name differs from the generic host in $Path"
        }
    }
    if ($actual['GenericMcp.Business.Hosting'].resolved -cne $Hosting) { throw "Wrong Hosting version in $Path" }
    foreach ($name in $actual.Keys | Where-Object { $_ -like 'GenericMcp.*' -and $actual[$_].type -ne 'Project' }) {
        $archive = Join-Path $Feed "$name.$($actual[$name].resolved).nupkg"
        $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash
        if ([Convert]::ToBase64String([Convert]::FromHexString($hash)) -cne $actual[$name].contentHash) {
            throw "$name differs from the supplied feed"
        }
    }
}

function Test-Rule([string]$Project, $Profile, [bool]$Dual) {
    # Synthetic baseline only. Real tasks and expected snapshots are supplied by an independent approver.
    $binding = $Profile.tools[-1]
    $service = $Profile.service
    $file = if ($Dual) { "$($Project)_$($binding.name).Domain/Policy.cs" } else { "$Project.Domain/Policy.cs" }
    git init -q
    git config user.name 'Template fixture'
    git config user.email 'template@example.invalid'
    git config core.autocrlf false
    git add -- .
    git commit -qm baseline
    $task = @{
        specVersion = '1.2'
        taskId = 'template-test'
        changeClass = 'R'
        base = (git rev-parse HEAD)
        service = $service
        tool = "$($service)__$($binding.name)"
        snapshot = (Get-FileHash "$env:MCP_CATALOG_OUTPUT/$service.json").Hash.ToLowerInvariant()
        allowedFiles = @($file)
        capabilities = @(@{ target=$binding.target; from=$binding.from; to='id'; maxCalls=1 })
    }
    $task | ConvertTo-Json -Depth 6 | Set-Content "$box/task.json" -Encoding utf8NoBOM
    (Get-Content $file -Raw).Replace('score >= 5','score >= 6').Replace(
        'actual == expected','expected == actual').Replace('available >= required','required <= available') | Set-Content $file
    git commit -qam 'Change only the approved domain rule'
    $vector = $env:MCP_FIXTURE_SCORE_FIVE | ConvertFrom-Json -AsHashtable
    $vector[$binding.name] = $binding.results[1]
    $env:MCP_FIXTURE_SCORE_FIVE = $vector | ConvertTo-Json -Compress
    $result = & "$box/tools/mcpbiz" verify --task "$box/task.json" --format json
    Write-Output $result
    if (($result | ConvertFrom-Json).status -cne 'PASS') { throw "Rule verification failed for $Project" }
}

function Test-BoundConsumer([string]$Project, [string]$Column) {
    # The approval fixture is external to the generated repository. Only initial binding
    # can supply reviewed host adapters, facts, rules and tests. No references to platform projects.
    $source = (Resolve-Path "$PSScriptRoot/../../samples/$Project").Path
    $approved = (Get-FileHash "$source/capabilities.lock.json").Hash
    $contract = Get-Content "$source/capabilities.lock.json" -Raw | ConvertFrom-Json
    $binding = $contract.tools[0]
    dotnet new mcpbiz -n $Project --service $contract.service --tool $binding.name --key $binding.from --target $binding.target --field $Column --local-dev false --no-update-check
    Push-Location "$box/$Project"
    try {
        Copy-Item "$source/capabilities.lock.json" .
        # Only fresh template stubs inside this disposable checkout are replaced.
        Remove-Item -LiteralPath "$Project.Host/ReadHandler.cs","$Project.Tests/FixtureWire.cs","$Project.Tests/RegisterFixture.cs","$Project.Tests/PolicyTests.cs","$Project.Tests/CapabilityTests.cs"
        Copy-Item "$source/$Project.Host/*.cs" "$Project.Host"
        Copy-Item "$source/$Project.Tests/*.cs" "$Project.Tests"
        Copy-Item (Get-ChildItem "$source/$Project.Domain/*.cs" -File).FullName "$Project.Domain/Policy.cs"
        $budget = (Get-Content SPEC.md -Raw).Split('## B15')[-1]
        "# $Project approved single read`n`n$(Get-Content capabilities.lock.json -Raw)`n## B15$budget" | Set-Content SPEC.md
        dotnet restore "$Project.slnx"
        dotnet restore "$Project.slnx" --locked-mode
        dotnet test "$Project.slnx" -c Release --no-restore -warnaserror
        dotnet publish "$Project.Host" -c Release --no-restore -o publish -p:UseAppHost=false "-p:ApprovedCapabilitySha256=$approved"
        Assert-McpConsumer $Project
        $env:MCP_FIXTURE_SCORE_FIVE = '{}'
        Test-Rule $Project $contract $false
        if ((Get-FileHash capabilities.lock.json).Hash -cne $approved) { throw 'Consumed projection changed' }
        Write-Output "PASS $Project typed parameters, immutable facts, isolated rule update"
    } finally { Pop-Location }
}

function Test-Consumer([string]$Project, [string]$Service, [int]$Count, [bool]$Dev, [bool]$Docker, [bool]$Workflow) {
    Push-Location $Project
    try {
        $solution = "$Project.slnx"
        $files = Get-ChildItem -Recurse -File -Force
        if (@($files | Where-Object Extension -eq '.slnx').Count -ne 1 -or
            ($files | Where-Object { $_.Extension -eq '.sln' -or $_.Name -eq 'packages.lock.json' })) {
            throw 'Unexpected solution or prebuilt package lock'
        }
        foreach ($required in $solution,'SPEC.md','AGENTS.md','spec.lock.json','capabilities.lock.json',
                               'task.schema.json','result.schema.json','.gitignore','NuGet.Config') {
            if (!(Test-Path -LiteralPath $required)) { throw "Missing $required" }
        }
        if (($files | Select-String 'BizSeed|serviceSeed|(?:first|second)(?:Key|Target|Tool)Seed|InventoryMcp|check_stock|ToolSeed')) {
            throw "Residual placeholders in $Project"
        }
        if ((Test-Path development) -ne $Dev -or (Test-Path Dockerfile) -ne $Docker -or
            (Test-Path .dockerignore) -ne $Docker -or (Test-Path .github/workflows/build.yml) -ne $Workflow) {
            throw "Unexpected optional files in $Project"
        }
        $projects = ([xml](Get-Content $solution -Raw)).Solution.Project
        if ($projects.Count -ne (2 + $Count + [int]$Dev)) { throw "Project count mismatch in $solution" }
        foreach ($item in $projects) {
            if (!(Test-Path -LiteralPath $item.Path)) { throw "Missing project $($item.Path)" }
        }
        $profile = Get-Content capabilities.lock.json -Raw | ConvertFrom-Json
        if ($profile.service -cne $Service -or $profile.tools.Count -ne $Count) { throw 'Unexpected bindings' }
        $vector = @{}
        foreach ($binding in $profile.tools) { $vector[$binding.name] = $binding.results[0] }
        $env:MCP_FIXTURE_SCORE_FIVE = $vector | ConvertTo-Json -Compress
        dotnet restore $solution
        dotnet restore $solution --locked-mode
        $hosting = $release.business
        foreach ($entry in $projects | Where-Object Path -NotLike '*.Domain.csproj') {
            Test-ResolvedPackages (Join-Path (Split-Path $entry.Path) 'packages.lock.json') $hosting
        }
        dotnet build $solution -c Release --no-restore -warnaserror
        dotnet test $solution -c Release --no-build --no-restore
        $digest = (Get-FileHash capabilities.lock.json).Hash
        $PSNativeCommandUseErrorActionPreference = $false
        $refused = dotnet msbuild "$Project.Host/$Project.Host.csproj" -target:ApproveBusinessProjection -p:ApprovedCapabilitySha256=invalid 2>&1
        $exit = $LASTEXITCODE
        $PSNativeCommandUseErrorActionPreference = $true
        if (!$exit -or !($refused -match 'BLOCKED')) { throw 'Unapproved publish was accepted' }
        if ($Project -eq 'Minimal') {
            if (!($refused -match 'bind the real capability')) { throw 'Synthetic fixture must not publish' }
            return
        }
        dotnet publish "$Project.Host/$Project.Host.csproj" -c Release --no-restore -o publish -p:UseAppHost=false "-p:ApprovedCapabilitySha256=$digest"
        Assert-McpConsumer $Project
        foreach ($policy in 'McpPackages.psm1','Release.json') {
            if ((Get-FileHash "eng/$policy").Hash -ne (Get-FileHash "$PSScriptRoot/$policy").Hash) {
                throw "Modified package policy $policy"
            }
        }
        if (!(Test-Path "publish/$Project.Host.dll") -or
            (Get-ChildItem publish -Recurse | Where-Object Name -Match 'LocalHost|\.Tests\.|fixtures|records\.json|Npgsql|Business.Testing')) {
            throw 'Unexpected production payload'
        }
        if ($Project -ne 'Minimal') { Test-Rule $Project $profile ($Count -eq 2) }
        Write-Output "PASS $Project ($Service)"
    } finally { Pop-Location }
}

Copy-Item "$PSScriptRoot/../content/common/global.json" $box
Push-Location $box
try {
    $env:DOTNET_CLI_HOME = $box
    $env:NUGET_PACKAGES = "$box/cache"
    $env:MCP_BUSINESS_FEED = $Feed
    $env:MCP_CATALOG_OUTPUT = "$box/observed"
    Write-Output "Template evidence: $box"
    $zip = [IO.Compression.ZipFile]::OpenRead($package)
    try {
        $paths = $zip.Entries.FullName
        if (@($paths -match '/\.template\.config/template\.json$').Count -ne 3 -or
            @($paths -match '\.slnx$').Count -ne 3 -or
            ($paths -match '/(obj|bin|TestResults|\.git)/|\.sln$|packages\.lock\.json$|\.dll$|\.Local\.json$|\.secret\.yaml$')) {
            throw 'Invalid package layout'
        }
    } finally { $zip.Dispose() }
    dotnet new install $package
    $PSNativeCommandUseErrorActionPreference = $false
    $null = dotnet new genericmcp-business -n Retired --service retired --dry-run --no-update-check 2>&1
    $oldCode = $LASTEXITCODE
    $PSNativeCommandUseErrorActionPreference = $true
    if (!$oldCode) { throw 'Retired template still installed' }
    dotnet tool install GenericMcp.Business.Cli --version $release.business --tool-path "$box/tools" --source $Feed
    dotnet new mcpbiz -n Minimal --service minimal --local-dev false --docker false --no-update-check
    dotnet new mcpbiz -n Approval --service orderaudit --tool check_order --key orderId --target get_orders --field units --positive accepted --negative refused --ci github --no-update-check
    dotnet new mcpbiz-dual -n Pair --service pair --tool1 check_order --key1 orderId --target1 get_orders --field1 units --tool2 rate_item --target2 get_stock_items --field2 available --key2 itemId --no-update-check
    dotnet new mcpbiz-isolated -n Route --logical-service depot --slot 1 --tool order_route --target get_orders --field units --key orderId --no-update-check
    dotnet new mcpbiz-isolated -n Signal --logical-service depot --slot 2 --tool stock_signal --target get_stock_items --field available --key itemId --local-dev false --no-update-check
    dotnet new mcpbiz -n Reject --service bad_service --tool bad__tool --key bad_field --target unapproved --no-update-check
    $bad = Get-Content Reject/capabilities.lock.json -Raw | ConvertFrom-Json
    foreach ($value in $bad.service, $bad.tools[0].name, $bad.tools[0].from, $bad.tools[0].target) {
        if ($value -cne 'InvalidTemplateInput') { throw 'Invalid value was substituted literally' }
    }
    $PSNativeCommandUseErrorActionPreference = $false
    $rejection = dotnet msbuild Reject/Reject.Host/Reject.Host.csproj -target:CheckTemplateInputs 2>&1
    $code = $LASTEXITCODE
    $PSNativeCommandUseErrorActionPreference = $true
    if (!$code -or !($rejection -match 'Invalid MCP parameter')) { throw "Unexpected invalid input result: $rejection" }
    Write-Output 'PASS invalid parameter rejection'
    Test-Consumer Minimal minimal 1 $false $false $false
    # Use the actual generated props with no network access. NU1013 specifically rejects VersionOverride.
    $probe = New-Item -ItemType Directory "$box/override"
    Copy-Item Minimal/Directory.Packages.props $probe.FullName
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include="ModelContextProtocol" VersionOverride="2.5.1" /></ItemGroup></Project>' |
        Set-Content "$probe/Override.csproj"
    $PSNativeCommandUseErrorActionPreference = $false
    $rejection = dotnet restore "$probe/Override.csproj" --source $probe.FullName -v:q 2>&1
    $code = $LASTEXITCODE
    $PSNativeCommandUseErrorActionPreference = $true
    if (!$code -or !($rejection -match 'NU1013')) { throw "Unexpected override result: $rejection" }
    Write-Output 'PASS MCP VersionOverride rejection'
    Test-Consumer Approval orderaudit 1 $true $true $true
    Test-Consumer Pair pair 2 $true $true $false
    Test-Consumer Route depotunit1 1 $true $true $false
    Test-Consumer Signal depotunit2 1 $false $true $false
    Test-BoundConsumer OrderMcp amount
    Test-BoundConsumer InventoryMcp available
} finally {
    Pop-Location
    foreach ($key in $prior.Keys) { [Environment]::SetEnvironmentVariable($key,$prior[$key]) }
}
