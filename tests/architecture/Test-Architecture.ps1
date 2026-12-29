#requires -Version 7.4
# Run from a checkout. -Feed also checks restored projects and the candidate nupkgs.
param([string]$Feed, [string]$PublishedHost)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Import-Module "$PSScriptRoot/../../templates/tests/McpPackages.psm1" -Force -Scope Local
$release = Get-McpRelease

function Test-Rejection([string]$Case, [scriptblock]$Action) {
    try { & $Action }
    catch {
        if ($_.Exception.Message -notmatch '^(Unexpected MCP|Inexact dependency|Inexact declaration)') { throw }
        Write-Output "PASS rejected $Case"
        return
    }
    throw "Invalid input accepted: $Case"
}

Push-Location "$PSScriptRoot/../.."
try {
    $rows = Import-Csv "$PSScriptRoot/Disposition.csv"
    $seen = @{}
    foreach ($row in $rows) {
        foreach ($key in 'Stage','Owner','Action','Path','Replacement','Rejection','Caller') {
            if ([string]::IsNullOrWhiteSpace($row.$key)) { throw "Missing $key in inventory" }
        }
        if ($seen.ContainsKey($row.Path) -or $row.Stage -notmatch '^C[1-7]$' -or
            $row.Action -notin 'Remove','Refactor','Keep') { throw "Invalid disposition $($row.Path)" }
        if (!(Test-Path -LiteralPath $row.Caller -PathType Leaf)) { throw "Review caller $($row.Caller)" }
        $seen[$row.Path] = $true
        $removed = $row.Action -eq 'Remove'
        if ($removed) {
            if (Test-Path -LiteralPath $row.Path) {
                if ((Test-Path -LiteralPath $row.Path -PathType Leaf) -or
                    (Get-ChildItem -LiteralPath $row.Path -Recurse -Force -File | Select-Object -First 1)) {
                    throw "Retired path $($row.Path)"
                }
            }
        } elseif (!(Test-Path -LiteralPath $row.Path)) { throw "Unaccounted removal $($row.Path)" }
    }
    foreach ($path in 'tests/phase2/Test-PreviewCompatibility.ps1','templates/content/legacy-inventory',
                      'samples/OrderMcp','samples/InventoryMcp','sdk/GenericMcp.Business.Cli') {
        if (!$seen.ContainsKey($path)) { throw "Missing disposition $path" }
    }
    $sources = git ls-files -- '*.csproj' '*.props' '*.targets' '*.cs' '*.ps1' '*.yml' '*.yaml' '*.sh'
    foreach ($file in $sources) {
        if ($file -eq 'tests/architecture/Test-Architecture.ps1' -or !(Test-Path -LiteralPath $file)) { continue }
        foreach ($hit in (Select-String -LiteralPath $file -Pattern 'MultiReadPreview|legacy-inventory|Test-PreviewCompatibility|genericmcp-business')) {
            if ($file -eq 'templates/tests/Test-Templates.ps1' -and $hit.Line -match 'genericmcp-business .*--dry-run') { continue }
            throw "Retired C1 entry point in $file line $($hit.LineNumber)"
        }
    }
    foreach ($path in 'deploy/k3s/phase2','src/GenericMcp.Host','src/GenericMcp.Delegation.Host','tools/GenericMcp.Catalog') {
        foreach ($file in $sources | Where-Object { $_.StartsWith("$path/") -and (Test-Path -LiteralPath $_) }) {
            $pattern='phase2-readonly-v1|OrderExtension|\.apply_v[0-9]|SupabaseServerAuthProvider'
            if ($file -match '\.ya?ml$') { $pattern+='|Features__Extended' }
            if (Select-String -LiteralPath $file -Pattern $pattern) {
                throw "Retired platform input in $file"
            }
        }
    }
    Write-Output "C0: $($rows.Count) repository decisions. External inventory still required before cutover."

    foreach ($folder in '.','samples/InventoryMcp','samples/OrderMcp','templates/content/read','templates/content/dual') {
        Assert-McpDeclarations $folder
    }
    $projects = @(git ls-files -- 'src/*.csproj' 'tests/*.csproj' 'sdk/*.csproj' 'samples/*.csproj' 'tools/*.csproj')
    $projects += 'templates/GenericMcp.Business.Templates.csproj'
    foreach ($project in $projects) {
        $folder = Split-Path $project
        $name = [IO.Path]::GetFileNameWithoutExtension($project)
        $profile = switch -Regex ($name) {
            '^GenericMcp\.(Tools|Generator|Business\.(Client|Testing))$' { 'Core' }
            '^(GenericMcp\.(Host|Tests|Business\.(Hosting|Sdk))|DatabaseChecks|(Order|Inventory)Mcp\.(Host|Tests))$' { 'Host' }
            default { 'None' }
        }
        Assert-McpLock "$folder/packages.lock.json" $profile
        $database = $name -cin 'GenericMcp.Delegation.Host','GenericMcp.Host','GenericMcp.Tools','DatabaseChecks',
            'GenericMcp.Delegation.Tests','GenericMcp.Tests','GenericMcp.Generator'
        if (!$database -and (Select-String -LiteralPath "$folder/packages.lock.json" -Pattern '"Npgsql"\s*:')) {
            throw "Unexpected PostgreSQL driver in $project"
        }
        if ($Feed) { Assert-McpAssets "$folder/obj/project.assets.json" $profile -PlatformDatabase:$database }
    }
    if ($PublishedHost) { Assert-McpAssets "$PublishedHost/GenericMcp.Host.deps.json" Host -PlatformDatabase }
    if ($Feed) {
        $packages = @('GenericMcp.Core') + @(('Contracts','Client','Hosting','Sdk','Analyzers','Testing','Cli','Templates') |
            ForEach-Object { "GenericMcp.Business.$_" })
        foreach ($id in $packages) {
            $version = if ($id -eq 'GenericMcp.Core') { $release.core } else { $release.business }
            $path = (Resolve-Path "$Feed/$id.$version.nupkg").Path
            $zip = [IO.Compression.ZipFile]::OpenRead($path)
            try {
                $reader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
                try { [xml]$xml = $reader.ReadToEnd() } finally { $reader.Dispose() }
                $metadata = $xml.package.metadata
                if ($metadata.id -cne $id -or $metadata.version -cne $version) { throw "Unexpected package $path" }
                $refs = @($xml.GetElementsByTagName('dependency') | Where-Object id -Match '^ModelContextProtocol(\.|$)')
                $expected = switch ($id) {
                    'GenericMcp.Business.Client' { 'Core' }
                    'GenericMcp.Business.Hosting' { 'Host' }
                    default { 'None' }
                }
                Assert-McpSet @($refs | ForEach-Object id) $expected $path
                foreach ($ref in $refs) {
                    if ($ref.version -cne '[2.5.0]') { throw "Loose dependency in $path" }
                }
            } finally { $zip.Dispose() }
        }
    }

    if ($Feed) {
        $rejected=$false
        try { Assert-McpAssets 'src/GenericMcp.Host/obj/project.assets.json' Host }
        catch {
            if ($_.Exception.Message -notlike 'Unexpected PostgreSQL driver*') { throw }
            $rejected=$true
        }
        if (!$rejected) { throw 'Business consumer accepted platform database dependencies' }
        Write-Output 'PASS business assets reject the platform driver'
    }

    # Reproduce drift without writing to any tracked lock.
    $box = [IO.Directory]::CreateTempSubdirectory('mcp-lock-').FullName
    $original = Get-Content src/GenericMcp.Host/packages.lock.json -Raw | ConvertFrom-Json -AsHashtable
    $lock = "$box/packages.lock.json"
    Test-Rejection 'duplicate package masking a missing dependency' {
        Assert-McpSet @('ModelContextProtocol','ModelContextProtocol.Core','ModelContextProtocol.Core') Host 'duplicate'
    }
    foreach ($case in 'simultaneous-upgrade','transitive-upgrade','different-hash','missing-package','floating','empty-framework') {
        $graph = $original | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable
        $target = $graph.dependencies.'net10.0'
        switch ($case) {
            'empty-framework' { $graph.dependencies['net10.0-windows'] = @{} }
            'simultaneous-upgrade' { foreach ($id in $release.hashes.Keys) { $target[$id].resolved = '2.5.1' } }
            'transitive-upgrade' { $target.ModelContextProtocol.type = 'Transitive'; $target.ModelContextProtocol.resolved = '2.5.1' }
            'different-hash' { $target.ModelContextProtocol.contentHash = 'different' }
            'missing-package' { $target.Remove('ModelContextProtocol.Core') }
            'floating' { $target.ModelContextProtocol.requested = '[2.5.0, )' }
        }
        $graph | ConvertTo-Json -Depth 40 | Set-Content $lock
        Test-Rejection $case { Assert-McpLock $lock Host }
    }
    (Get-Content templates/content/read/Directory.Packages.props -Raw).Replace('[2.5.0]','2.5.0') |
        Set-Content "$box/Directory.Packages.props"
    Test-Rejection 'loose template constraint' { Assert-McpDeclarations $box }
    Write-Output "PASS C1 $($projects.Count) projects, MCP 2.5.0"
} finally { Pop-Location }
