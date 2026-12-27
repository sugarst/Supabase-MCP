#requires -Version 7.4
param([Parameter(Mandatory)][string]$Source,[Parameter(Mandatory)][string]$Catalog,
      [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ApprovedSha256,
      [Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$dir=Get-Item -LiteralPath $Source
if (!$dir.PSIsContainer -or $dir.LinkType -or (Test-Path -LiteralPath $Destination)) { throw 'Expected new destination and regular inputs' }
function Get-ProjectionDigest([byte[]]$Data) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Data)).ToLowerInvariant()
}
$bytes=[IO.File]::ReadAllBytes("$($dir.FullName)/projection.json")
if ((Get-ProjectionDigest $bytes) -ne $ApprovedSha256) { throw 'Unapproved projection' }
$manifest=[Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json -AsHashtable
$catalogBytes=[IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $Catalog).Path)
$profile=[Text.Encoding]::UTF8.GetString($catalogBytes) | ConvertFrom-Json -AsHashtable
if (!$profile.tables.Count -or $manifest.releaseId -cne $profile.releaseId -or
    $manifest.catalogSha256 -cne (Get-ProjectionDigest $catalogBytes) -or $manifest.files.Count -ne 2*$profile.tables.Count) {
    throw 'Catalog or table count mismatch'
}
$entries=@(Get-ChildItem -LiteralPath $dir.FullName -Force)
if (($entries | Where-Object { $_.LinkType -or $_.PSIsContainer }) -or
    (Compare-Object -CaseSensitive (@($manifest.files.Keys)+'projection.json') $entries.Name)) { throw 'Unexpected projection files' }
$stage=[IO.Directory]::CreateTempSubdirectory('mcp-projection-')
try {
    foreach ($item in 'Directory.Build.props','Directory.Build.targets','Directory.Packages.props','global.json','NuGet.Config','LICENSE','NOTICE') {
        Copy-Item -LiteralPath "$root/$item" -Destination $stage.FullName
    }
    foreach ($project in 'GenericMcp.Host','GenericMcp.Tools','GenericMcp.Core') {
        $target=$stage.CreateSubdirectory("src/$project")
        Get-ChildItem -LiteralPath "$root/src/$project" -Force | Where-Object Name -NotIn 'bin','obj','Generated' |
            Copy-Item -Destination $target.FullName -Recurse
    }
    $hostProject="$($stage.FullName)/src/GenericMcp.Host"
    foreach ($name in $manifest.files.Keys) {
        if ($name -cnotmatch '^[A-Za-z_][A-Za-z0-9_]*(Tools|Row)\.cs$') { throw 'Invalid generated filename' }
        $sourceBytes=[IO.File]::ReadAllBytes("$($dir.FullName)/$name")
        if ((Get-ProjectionDigest $sourceBytes) -cne $manifest.files[$name]) { throw 'Generated file drift' }
        [IO.File]::WriteAllBytes("$hostProject/Approved_$name",$sourceBytes)
    }
    $projectFile="$hostProject/GenericMcp.Host.csproj"
    [xml]$project=Get-Content $projectFile -Raw
    $metadata=$project.CreateElement('AssemblyMetadata')
    $metadata.SetAttribute('Include','Projection')
    $metadata.SetAttribute('Value',$manifest.catalogSha256)
    $null=$project.Project.ItemGroup[0].AppendChild($metadata)
    $project.Save($projectFile)
    dotnet restore $projectFile --locked-mode
    $output="$($stage.FullName)/publish"
    dotnet publish $projectFile -c Release --no-restore -warnaserror -o $output
    [IO.File]::WriteAllBytes("$($stage.FullName)/catalog.json",$catalogBytes)
    dotnet "$output/GenericMcp.Host.dll" --verify-projection "$($stage.FullName)/catalog.json" $manifest.catalogSha256
    # Copy next to the destination so the final rename stays on the same volume.
    $final=$ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
    $parent=[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($final))
    $pending=$parent.CreateSubdirectory('.projection-'+[guid]::NewGuid().ToString('N'))
    try {
        Get-ChildItem -LiteralPath $output -Force | Copy-Item -Destination $pending.FullName -Recurse
        [IO.Directory]::Move($pending.FullName,$final)
    } finally {
        if ($pending.Parent.FullName -eq $parent.FullName -and $pending.Name -cmatch '^\.projection-[a-f0-9]{32}$' -and
            [IO.Directory]::Exists($pending.FullName)) { Remove-Item -LiteralPath $pending.FullName -Recurse -Force }
    }
} finally {
    if ($stage.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $stage.Name -like 'mcp-projection-*') {
        Remove-Item -LiteralPath $stage.FullName -Recurse -Force
    }
}
