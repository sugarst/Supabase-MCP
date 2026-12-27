#requires -Version 7.4
# Scan tracked paths and current contents. Never print command lines, config or credentials.
param([switch]$RequireComplete)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
Push-Location $root
try {
    $inventory = Import-Csv "$PSScriptRoot/Inventory.csv"
    $tracked = @(git -c core.quotePath=false ls-files)
    $files = [Collections.Generic.HashSet[string]]::new([string[]]$tracked,[StringComparer]::Ordinal)
    $legacy = @{}
    $keep = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($group in $inventory) {
        foreach ($file in $group.Files.Split(' ')) {
            $path = "$($group.Directory)/$file"
            if ($group.Stage -eq 'Keep') { [void]$keep.Add($path) }
            elseif ($group.Stage -in 'P1','P2','P3','P4','P5') { $legacy.Add($path,$group.Stage) }
            else { throw "Unknown stage $($group.Stage)" }
        }
    }
    $pending = @($tracked | Where-Object {
        $legacy.ContainsKey($_) -or $_ -match '\.py$|^tools/GenericMcp\.Catalog/package(-lock)?\.json$'
    })
    $unknown = @($tracked | Where-Object {
        $_ -match '\.(m?js|ts|py)$' -and -not $keep.Contains($_) -and -not $legacy.ContainsKey($_)
    })
    if ($unknown.Count) { throw "Unclassified sources: $($unknown -join ', ')" }
    foreach ($stage in 'P1','P2','P3','P4','P5') {
        $remaining = @($pending | Where-Object { $legacy[$_] -eq $stage })
        Write-Output "$stage remaining sources: $($remaining.Count)"
    }
    $targets = @(
        'tools/scripts/Licenses.cs','tools/scripts/ReviewHistory.cs',
        'deploy/k3s/Provision.cs','deploy/docs/Release.cs','tests/phase1/Replay.cs'
    )
    foreach ($group in $inventory | Where-Object Stage -in 'P3','P4','P5') {
        if ($group.Target -eq 'Retired') {
            if ($group.Directory -ne 'tests/k3s' -or $group.Files -ne 'inspector.mjs probe.mjs soak.mjs') {
                throw 'Unexpected retirement without a replacement'
            }
            continue
        }
        if ($group.Target -eq 'OrderMcp.Tests') {
            $targets += 'samples/OrderMcp/OrderMcp.Tests/OrderMcp.Tests.csproj'
            continue
        }
        $base = if ($group.Target -match '(^|\.)(Tests|Runner)$') { 'tests' } else { 'tools' }
        $name = "GenericMcp.$($group.Target)"
        $targets += "$base/$name/$name.csproj"
    }
    foreach ($target in ($targets | Sort-Object -Unique)) {
        if (!$files.Contains($target) -or !(Test-Path -LiteralPath $target -PathType Leaf)) {
            throw "Untracked or missing migration target: $target"
        }
    }

    # Inventory checks and the restricted-PATH probe name retired runtimes in refusal assertions only.
    # Keep the SDK clients in tests/p1 and tests/phase1 distinct from the retired lab.
    $retiredModules = @($legacy.Keys | Where-Object { $_ -match '^tests/.+\.mjs$' })
    if ($retiredModules.Count -ne 40) { throw 'Review retired test modules in Inventory.csv' }
    $modulePattern = ($retiredModules | ForEach-Object {
        $name = Split-Path $_ -Leaf
        if ($name -in 'load.mjs','client.mjs') { '(?<![\w.-])' + [regex]::Escape($_.Substring('tests/'.Length)).Replace('/', '[/\\]') }
        else { '(?<![\w.-])' + [regex]::Escape($name) }
    }) -join '|'
    $references = foreach ($file in $tracked) {
        if ($file -in 'tests/migration/Test-Retirement.ps1','tests/migration/Test-Baseline.ps1','tests/migration/Test-Offline.ps1' -or $file -in $pending) { continue }
        if ($file -notmatch '\.(cs|csproj|ps1|sh|cmd|props|targets|ya?ml|m?js|ts)$|(^|/)Dockerfile[^/]*$|(^|/)package\.json$|^README.*\.md$|^CONTRIBUTING\.md$|^deploy/[^/]+/README\.md$|^docs/access\.md$') { continue }
        $patterns = @($modulePattern,'(?i)\bpython(3(\.\d+)?)?(\.exe)?\b|\.py\b|GenericMcp\.Catalog[/\\][\w.-]+\.mjs|npm.*GenericMcp\.Catalog|workbuddy[/\\](relay|discover)\.mjs')
        if ($file -match '^tests/k3s/[^/]+$') { $patterns += '(?<![\w./\\-])\.[/\\](load|client)\.mjs\b' }
        $matchesFound = Select-String -LiteralPath $file -Pattern $patterns
        foreach ($hit in $matchesFound) { "$file#$($hit.LineNumber)" }
    }
    $references = @($references | Where-Object { $_ })
    Write-Output "Legacy files including package manifests: $($pending.Count). Potential active references: $($references.Count)."
    if ($RequireComplete -and ($pending.Count -or $references.Count)) {
        $pending + $references | Write-Output
        throw 'Retirement blocked. Review remaining paths and callers before deleting fallback tools.'
    }
    Write-Output 'Inventory only. Check deployment, rollback and desktop acceptance records separately.'
} finally { Pop-Location }
