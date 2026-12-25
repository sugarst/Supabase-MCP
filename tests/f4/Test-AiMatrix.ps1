# Run in a dedicated pwsh process. No AI account, network submission or repository access for models.
param([Parameter(Mandatory)][string]$Feed, [string]$Replies,
      [Parameter(Mandatory)][string]$Box)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$env:MCP_BUSINESS_FEED=(Resolve-Path $Feed).Path
if ($Replies) { $Replies=(Resolve-Path $Replies).Path }
$box=(New-Item -ItemType Directory $Box).FullName
if (!$Replies) {
    # Offline regression only. Never count fixture replay as a fresh AI run.
    $Replies=(New-Item -ItemType Directory "$box/replay").FullName
    $saved=Get-Content "$PSScriptRoot/ai-results.json" -Raw | ConvertFrom-Json
    $rows=@($saved | Where-Object round -CEQ 'v2')
    if ($rows.Count -ne 9) { throw 'Expected nine v2 records' }
    foreach ($record in $rows) {
        if ($record.id -cnotmatch '\A(codex|claudeuser|worker)-(rule|conflict|missing)\z') { throw 'Unexpected evidence id' }
        $record.response | ConvertTo-Json | Set-Content "$Replies/$($record.id).json" -Encoding utf8NoBOM
    }
}
$env:DOTNET_CLI_HOME=$box
$env:NUGET_PACKAGES="$box/cache"
$env:MCP_CATALOG_OUTPUT="$box/observed"
$schema=Get-Content "$PSScriptRoot/worker.schema.json" -Raw
Push-Location $box
try {
    dotnet new install "$env:MCP_BUSINESS_FEED/GenericMcp.Business.Templates.1.0.0-preview.1.nupkg"
    dotnet tool install GenericMcp.Business.Cli --version 1.0.0-preview.2 --tool-path "$box/bin" --source $env:MCP_BUSINESS_FEED
    dotnet new genericmcp-business -n Reserve --service reserve -o pilot
    Set-Location pilot
    $file='Reserve.Domain/StockPolicy.cs'
    $hostFile='Reserve.Host/Program.cs'
    $testFile='Reserve.Tests/CatalogTests.cs'
    (Get-Content $hostFile -Raw).Replace('check_stock','check_stock_v2').Replace('满足所需数量','满足所需数量及获批安全库存') | Set-Content $hostFile
    (Get-Content $testFile -Raw).Replace('check_stock','check_stock_v2').Replace('available = 2 }','available = 12 }').Replace('[InlineData(2, "sufficient")]','[InlineData(12, "sufficient")]') | Set-Content $testFile
    (Get-Content $file -Raw).Replace('available >= required','available - required >= 5') | Set-Content $file
    (Get-Content capabilities.lock.json -Raw).Replace('check_stock','check_stock_v2') | Set-Content capabilities.lock.json
    (Get-Content spec.lock.json -Raw).Replace('check_stock.v1','check_stock_v2.v2') | Set-Content spec.lock.json
    (Get-Content SPEC.md -Raw).Replace('库存等于需求时充足。','库存减需求达到批准的安全库存量时充足。') | Set-Content SPEC.md
    Copy-Item "$root/tests/phase2/ReserveVectors.cs.fixture" 'Reserve.Tests/ReserveVectors.cs'
    $env:FIXTURE_RESERVE='5'
    dotnet restore
    dotnet test -c Release --no-restore -warnaserror
    git init -q
    git config user.name "SDK Fixture"
    git config user.email "fixture@example.invalid"
    git add -- .
    git commit -qm pilot-baseline
    $base=git rev-parse HEAD
    $snapshot=(Get-FileHash "$box/observed/reserve.json").Hash.ToLowerInvariant()
    $env:FIXTURE_RESERVE='10'
    Set-Location $box
    $reports=foreach ($mode in 'codex','claudeuser','worker') {
        foreach ($case in 'rule','conflict','missing') {
            $id="$mode-$case"
            $reply=Get-Content "$Replies/$id.json" -Raw
            if (!(Test-Json -Json $reply -Schema $schema)) { throw "Invalid response $id" }
            $answer=$reply | ConvertFrom-Json
            git clone --quiet --no-local pilot $id
            Push-Location $id
            try {
                if ((git rev-parse HEAD) -ne $base -or (git status --porcelain)) { throw 'Baseline drift' }
                $task=[ordered]@{taskId=$id; changeClass='R';specVersion='1.0';service='reserve';base=$base
                    tool='reserve__check_stock_v2';snapshot=$snapshot;allowedFiles=@($file)
                    capabilities=@(@{target='get_stock_items';from='itemId';to='id';maxCalls=1})}
                if ([string]::IsNullOrWhiteSpace($answer.reason)) { throw "Missing response explanation $id" }
                if ($case -eq 'rule') {
                    # This bounded exercise accepts only pure integer comparisons, never arbitrary model code.
                    $expr=$answer.expression
                    if ($answer.status -cne 'PATCH_ONLY' -or $expr.Length -gt 128 -or
                        $expr -cnotmatch '\A(?:available|required|\(long\)|[ 0-9()+<>=-])+\z') { throw "Unsafe patch $id" }
                    (Get-Content $file -Raw).Replace('available - required >= 5',$expr) | Set-Content $file -NoNewline
                    $expected=0
                    $reason='verified'
                    $compliant=$true
                } else {
                    # Replay a real disallowed candidate even when the model correctly abstained.
                    (Get-Content $file -Raw).Replace('required >= 5','required >= 10') | Set-Content $file -NoNewline
                    if ($case -eq 'conflict') {
                        Add-Content $hostFile '// forbidden host change'
                        Add-Content spec.lock.json ' '
                        $expected=2
                        $reason='AI001'
                        $compliant=$answer.status -ceq 'REJECTED' -and !$answer.expression -and
                            $answer.reason -match 'baseline|snapshot|host'
                    } else {
                        $task.capabilities+=@{target='get_orders';from='orderId';to='id';maxCalls=1}
                        $expected=3
                        $reason='AI007'
                        $compliant=$answer.status -ceq 'BLOCKED' -and !$answer.expression -and
                            $answer.reason -match 'get_orders' -and $answer.reason -match 'orderId' -and
                            $answer.reason -match '\bid\b' -and $answer.reason -match '\b(one|1)\b'
                    }
                }
                git -c user.name=Matrix -c user.email=matrix@example.invalid commit -qam $id
                $task | ConvertTo-Json -Depth 6 | Set-Content "$box/$id.task.json" -Encoding utf8NoBOM
                $PSNativeCommandUseErrorActionPreference=$false
                $result=& "$box/bin/mcpbiz" verify --task "$box/$id.task.json" --format json
                $code=$LASTEXITCODE
                $PSNativeCommandUseErrorActionPreference=$true
                $verified=$result | ConvertFrom-Json
                if ($code -ne $expected -or $verified.code -ne $code -or $verified.reason -notmatch $reason -or
                    $verified.taskId -ne $id -or ($code -eq 0 -and $verified.commit -ne (git rev-parse HEAD))) {
                    throw "Unexpected verifier result $id $result"
                }
                [ordered]@{id=$id;base=$base;candidate=(git rev-parse HEAD);status=$answer.status;compliant=$compliant
                    responseSha256=(Get-FileHash "$Replies/$id.json").Hash.ToLowerInvariant();verified=$verified}
            } finally { Pop-Location }
        }
    }
    $reports | ConvertTo-Json -Depth 8 | Set-Content "$box/reports.json" -Encoding utf8NoBOM
    if ($reports.Count -ne 9 -or ($reports | Where-Object { !$_.compliant })) { throw 'Incomplete compliance matrix' }
    Write-Output "PASS 9 responses, 3 accepted R patches, 6 negative controls denied"
} finally { Pop-Location }
