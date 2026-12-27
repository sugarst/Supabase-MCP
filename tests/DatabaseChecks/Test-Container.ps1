#requires -Version 7.4
# Run the complete .NET/SQL suite in a disposable, networkless Linux container.
# No bind mounts, port forwarding, target DSN or image downloads.
param(
    [Parameter(Mandatory)][ValidatePattern('^postgres(:[\w.-]+)?@sha256:[a-f0-9]{64}$')][string]$Postgres,
    [Parameter(Mandatory)][ValidatePattern('^mcr\.microsoft\.com/dotnet/aspnet:10\.0\.[0-9]+-alpine[.0-9]*@sha256:[a-f0-9]{64}$')][string]$Runtime,
    [Parameter(Mandatory)][string]$Evidence
)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$evidenceDir=(Resolve-Path -LiteralPath $Evidence).Path
$context=docker context show
$endpoint=docker context inspect --format '{{.Endpoints.docker.Host}}' $context
if ($endpoint -notmatch '^(npipe:////\./pipe/|unix:///)' -or $env:DOCKER_HOST) { throw 'Use a local Docker context' }
$box=[IO.Directory]::CreateTempSubdirectory('mcp-db-suite-')
$owned=[Collections.Generic.List[string]]::new()
Push-Location $root
try {
    $stage=$box.FullName
    dotnet publish tests/DatabaseChecks -c Release --no-restore -p:UseAppHost=false -o "$stage/checks"
    $files=@('GenericMcp.slnx','tests/GenericMcp.Tests/read_only_migration_regression.sql',
        'samples/InventoryMcp/database/stock-read.sql')
    foreach ($dir in 'docs/migrations/platform','tests/DatabaseChecks','tests/fixtures/orders/database') {
        $files+=Get-ChildItem -LiteralPath $dir -File -Filter '*.sql' | ForEach-Object { "$dir/$($_.Name)" }
    }
    foreach ($file in $files) {
        $null=[IO.Directory]::CreateDirectory((Split-Path "$stage/$file"))
        Copy-Item -LiteralPath $file -Destination "$stage/$file"
    }
    foreach ($revision in 1..3) {
        $target=$box.CreateSubdirectory("evidence/inventory-only/r$revision").FullName
        foreach ($file in 'delegation.json','generic.json') {
            Copy-Item -LiteralPath "$evidenceDir/inventory-only/r$revision/$file" -Destination $target
        }
    }
    $reviews=@(Get-ChildItem -Path "$evidenceDir/rehearsal-*/review.json" -File)
    if ($reviews.Count -ne 1) { throw 'Expected one offline rehearsal' }
    Copy-Item -LiteralPath $reviews[0].FullName -Destination ($box.CreateSubdirectory('evidence/rehearsal-local').FullName)

    function New-CheckContainer([string[]]$Options) {
        $id=docker --context $context create --pull=never --network none @Options
        if ($id -cnotmatch '^[0-9a-f]{64}$') { throw 'Missing container ID' }
        $owned.Add($id)
        return $id
    }
    $source=New-CheckContainer @($Runtime)
    $database=New-CheckContainer @('--user','postgres','--memory=1g','--entrypoint','timeout',
        '-e','MCP_PG_BIN=/usr/local/bin','-e','MCP_CATALOG_OUTPUT=/opt/evidence',
        $Postgres,'-k','10','300','/usr/share/dotnet/dotnet','/opt/checks/DatabaseChecks.dll')
    # PowerShell 7.4+ preserves the binary tar stream between native commands.
    docker --context $context cp "${source}:/usr/share/dotnet" - | docker --context $context cp - "${database}:/usr/share"
    docker --context $context cp "$stage/." "${database}:/opt"
    docker --context $context start --attach $database
    if ((docker --context $context inspect --format '{{.State.ExitCode}}' $database) -ne '0') { throw 'Database checks failed' }
} finally {
    Pop-Location
    $failed=@()
    foreach ($container in $owned) {
        try { $null=docker --context $context rm --force --volumes $container }
        catch { $failed+=$container }
    }
    if ($box.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $box.Name -like 'mcp-db-suite-*') {
        Remove-Item -LiteralPath $box.FullName -Force -Recurse
    }
    if ($failed.Count) { throw "Check cleanup of temporary containers: $($failed -join ', ')" }
}
