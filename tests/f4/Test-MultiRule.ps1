# Test the installed verifier against committed consumer code, including an over-broad approved task.
param([Parameter(Mandatory)][string]$Feed, [Parameter(Mandatory)][string]$Source,
      [Parameter(Mandatory)][string]$Box)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$Box=(New-Item -ItemType Directory $Box).FullName
$env:MCP_BUSINESS_FEED=(Resolve-Path $Feed).Path
Copy-Item "$PSScriptRoot/../../global.json" $Box
$env:DOTNET_CLI_HOME=$Box
$env:NUGET_PACKAGES="$Box/cache"
$env:MCP_CATALOG_OUTPUT="$Box/baseline"
& "$PSScriptRoot/New-MultiRuleSample.ps1" -Source $Source -Destination "$Box/consumer"
Push-Location "$Box/consumer"
try {
    dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.3 --tool-path "$Box/tools" --source $env:MCP_BUSINESS_FEED
    git init -q
    git config user.name 'Dual fixture'
    git config user.email 'dual@example.invalid'
    git config core.autocrlf false
    dotnet restore
    git add -- .
    git commit -qm 'Approved dual baseline'
    $env:EXPECTED_STOCK_AT_TWO='stock_visible'
    dotnet test -c Release --no-restore -warnaserror
    $rule='Partner_stock_seen.Domain/Policy.cs'
    $peer='Partner_order_seen.Domain/Policy.cs'
    $task=@{specVersion='1.2';taskId='TEST-1';changeClass='R';base=(git rev-parse HEAD);service='partner'
        tool='partner__stock_seen';snapshot=(Get-FileHash "$Box/baseline/partner.json").Hash.ToLowerInvariant()
        allowedFiles=@($rule);capabilities=@(@{target='get_stock_items';from='itemId';to='id';maxCalls=1})}
    function Test-RuleDecision([hashtable]$Overrides, [int]$Expected, [string]$Reason) {
        $inputTask=$task.Clone()
        foreach ($key in $Overrides.Keys) { $inputTask[$key]=$Overrides[$key] }
        $inputTask | ConvertTo-Json -Depth 6 | Set-Content "$Box/task.json" -Encoding utf8NoBOM
        $PSNativeCommandUseErrorActionPreference=$false
        $output=& "$Box/tools/mcpbiz" verify --task "$Box/task.json" --format json
        $code=$LASTEXITCODE
        $PSNativeCommandUseErrorActionPreference=$true
        $report=$output | ConvertFrom-Json
        # Unsupported task versions are blocked before reading the candidate repository.
        $expectedCommit = if ($Expected -ne 3) { git rev-parse HEAD }
        if ($code -ne $Expected -or $report.code -ne $Expected -or $report.reason -notmatch $Reason -or
            $report.taskHash -ne (Get-FileHash "$Box/task.json").Hash -or $report.commit -ne $expectedCommit) {
            throw "Unexpected decision $output"
        }
        Write-Output "PASS $Reason"
    }
    $env:EXPECTED_STOCK_AT_TWO='replenish'
    (Get-Content $rule -Raw).Replace('>= 2','>= 3') | Set-Content $rule
    git commit -qam 'Raise replenishment threshold'
    Test-RuleDecision @{} 0 'verified'
    Test-RuleDecision @{allowedFiles=@($rule,$peer)} 2 'AI001'
    Test-RuleDecision @{tool='partner__order_seen'} 2 'AI006'
    Test-RuleDecision @{tool='partner__unknown'} 2 'AI006'
    Test-RuleDecision @{specVersion='1.0'} 3 'AI007'
    Test-RuleDecision @{specVersion='1.1'} 3 'AI007'
    Test-RuleDecision @{snapshot=('0'*64)} 2 'AI004'
    Add-Content $peer '// sibling'
    git commit -qam 'Edit sibling'
    Test-RuleDecision @{} 2 'AI001'
    Test-RuleDecision @{allowedFiles=@($rule,$peer)} 2 'AI001'
    # Prove selection works in either direction. This is an equivalent-source CLI check only.
    git switch --detach --quiet $task.base
    $env:EXPECTED_STOCK_AT_TWO='stock_visible'
    (Get-Content $peer -Raw).Replace('=> "order_visible";','=> string.Concat("order_", "visible");') | Set-Content $peer
    git commit -qam 'Select the first tool'
    Test-RuleDecision @{tool='partner__order_seen';allowedFiles=@($peer)
        capabilities=@(@{target='get_orders';from='orderId';to='id';maxCalls=1})} 0 'verified'
    # Even a frozen base with a wrong sibling mapping must fail the live SDK check.
    git switch --detach --quiet $task.base
    (Get-Content capabilities.lock.json -Raw).Replace('get_orders','get_unrelated') | Set-Content capabilities.lock.json
    git commit -qam 'Misconfigured sibling in synthetic baseline'
    $wrongBase=git rev-parse HEAD
    $env:EXPECTED_STOCK_AT_TWO='replenish'
    (Get-Content $rule -Raw).Replace('>= 2','>= 3') | Set-Content $rule
    git commit -qam 'Change only the second tool'
    Test-RuleDecision @{base=$wrongBase} 2 'AI004: SDK binding differs for order_seen'
} finally { Pop-Location }
