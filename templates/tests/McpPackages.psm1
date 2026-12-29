# Independent review inputs. Never derive the expected version or SHA-512 from the restore under test.
$release = Get-Content "$PSScriptRoot/Release.json" -Raw | ConvertFrom-Json -AsHashtable
$mcpNames = @('ModelContextProtocol','ModelContextProtocol.Core','ModelContextProtocol.AspNetCore')
if ($release.mcp -cne '2.5.0' -or (Compare-Object $mcpNames @($release.hashes.Keys) -CaseSensitive)) {
    throw 'Unexpected MCP release policy'
}

function Assert-McpPackage([string]$Id, [string]$Version, [string]$Hash, [string]$Source) {
    if ($Id -cnotin $mcpNames -or $Version -cne $release.mcp -or !$Hash -or $Hash -cne $release.hashes[$Id]) {
        throw "Unexpected MCP dependency $Id $Version in $Source"
    }
}

function Assert-McpSet([string[]]$Ids, [string]$Profile, [string]$Source) {
    $expected = switch ($Profile) {
        'Core' { 'ModelContextProtocol.Core' }
        'Host' { $mcpNames }
        'None' { }
        default { throw "Unknown package profile $Profile" }
    }
    if (@($Ids).Count -ne @($expected).Count -or @($expected | Where-Object { $_ -cnotin $Ids }).Count) {
        throw "Unexpected MCP package set in $Source ($Profile)"
    }
}

function Assert-McpDeclarations([string]$Directory) {
    [xml]$props = Get-Content (Join-Path $Directory 'Directory.Packages.props') -Raw
    $manager = $props.Project.PropertyGroup
    if ($manager.ManagePackageVersionsCentrally -ne 'true' -or $manager.CentralPackageVersionOverrideEnabled -ne 'false') {
        throw "MCP version overrides must be disabled in $Directory"
    }
    $items = @($props.SelectNodes('//PackageVersion') | Where-Object Include -Match '^ModelContextProtocol(\.|$)')
    Assert-McpSet @($items | ForEach-Object Include) Host $Directory
    foreach ($item in $items) {
        if ($item.Version -cne '[2.5.0]') { throw "Inexact declaration in $Directory for $($item.Include)" }
    }
}

function Assert-McpLock([string]$Path, [string]$Profile) {
    $graph = (Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -AsHashtable).dependencies
    if (!$graph.Contains('net10.0')) { throw "Missing target in $Path" }
    foreach ($framework in $graph.Keys) {
        $target = $graph[$framework]
        $ids = @($target.Keys | Where-Object { $_ -match '^ModelContextProtocol(\.|$)' })
        # RID-specific groups may contain only the delta from net10.0.
        if (!$framework.Contains('/')) { Assert-McpSet $ids $Profile $Path }
        elseif (!$graph.Contains($framework.Split('/')[0]) -or ($Profile -eq 'None' -and $ids.Count) -or
                ($Profile -eq 'Core' -and @($ids | Where-Object { $_ -cne 'ModelContextProtocol.Core' }).Count)) {
            throw "Unexpected MCP dependency in $Path for $framework"
        }
        foreach ($id in $ids) {
            $pkg = $target[$id]
            Assert-McpPackage $id $pkg.resolved $pkg.contentHash $Path
            if ($pkg.type -notin 'Direct','CentralTransitive','Transitive' -or
                ($pkg.type -ne 'Transitive' -and $pkg.requested -cne '[2.5.0, 2.5.0]')) {
                throw "Inexact dependency in $Path for $id"
            }
        }
        foreach ($id in @($target.Keys | Where-Object { $_ -match '^GenericMcp\.(Core|Business\.)' })) {
            if ($target[$id].type -eq 'Project') { continue }
            $version = if ($id -eq 'GenericMcp.Core') { $release.core } else { $release.business }
            if ($target[$id].resolved -cne $version) { throw "Unexpected release of $id in $Path" }
        }
    }
}

function Assert-McpAssets([string]$Path, [string]$Profile, [switch]$PlatformDatabase) {
    $assets = Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -AsHashtable
    if ($null -eq $assets.libraries -or !$assets.targets.Count) { throw "Incomplete assets in $Path" }
    foreach ($set in @($assets.libraries) + @($assets.targets.Values)) {
        if (!$PlatformDatabase -and ($set.Keys -match '^Npgsql/')) { throw "Unexpected PostgreSQL driver in $Path" }
        $names = foreach ($key in $set.Keys) {
            if ($key -notmatch '^ModelContextProtocol[./]') { continue }
            $id, $version = $key.Split('/')
            $hash = $assets.libraries[$key].sha512 -creplace '^sha512-', ''
            Assert-McpPackage $id $version $hash $Path
            $id
        }
        Assert-McpSet @($names) $Profile $Path
    }
}

function Assert-McpConsumer([string]$Project) {
    Assert-McpDeclarations .
    $spec = Get-Content spec.lock.json -Raw | ConvertFrom-Json
    if ($spec.specVersion -cne $release.spec -or $spec.sdk -cne $release.business -or
        $spec.hosting -cne $release.business -or $spec.verifier -cne $release.business) {
        throw "Unapproved business release in $Project"
    }
    foreach ($entry in ([xml](Get-Content "$Project.slnx" -Raw)).Solution.Project) {
        $dir = Split-Path $entry.Path
        $kind = if ($entry.Path -like '*.Domain.csproj') { 'None' } else { 'Host' }
        Assert-McpLock "$dir/packages.lock.json" $kind
        Assert-McpAssets "$dir/obj/project.assets.json" $kind
    }
    Assert-McpAssets "publish/$Project.Host.deps.json" Host
}

function Get-McpRelease { return $release }
Export-ModuleMember -Function Get-McpRelease,Assert-McpSet,Assert-McpDeclarations,Assert-McpLock,Assert-McpAssets,Assert-McpConsumer
