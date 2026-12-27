#requires -Version 7.4
# Read-only inventory check. The scripts under review are never executed here.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
Push-Location $root
try {
    $sdk = dotnet --version
    if ($sdk -notmatch '^10\.0\.\d+$') { throw 'Expected a stable .NET 10 SDK' }
    $groups = Import-Csv "$PSScriptRoot/Inventory.csv"
    $expected = foreach ($group in $groups) {
        foreach ($field in 'Stage','Owner','Directory','Files','Caller','Target','Effect','Success','Failure') {
            if ([string]::IsNullOrWhiteSpace($group.$field)) { throw "Missing $field in inventory" }
        }
        foreach ($file in $group.Files.Split(' ')) { "$($group.Directory)/$file" }
    }
    $actual = git -c core.quotePath=false ls-files -- '*.py' '*.mjs' '*.js' '*.ts'
    $diff = Compare-Object -CaseSensitive $expected $actual
    if ($diff) { throw "Update the migration inventory: $($diff.InputObject -join ', ')" }
    # The license collector currently covers every tracked C# project in these five roots.
    $projects = git ls-files -- '*.csproj' | Where-Object { $_ -match '^(src|sdk|tests|samples|tools)/' }
    $required = foreach ($project in $projects) { $project -replace '[^/]+$','packages.lock.json' }
    $locks = git ls-files -- '*/packages.lock.json' '*/package-lock.json'
    $expectedLocks = $required + @('templates/packages.lock.json','site/package-lock.json','tools/GenericMcp.Catalog/package-lock.json')
    if (Compare-Object -CaseSensitive $expectedLocks $locks) { throw 'Check lock file coverage in Licenses.cs' }
    $template = Get-Content -Raw templates/packages.lock.json | ConvertFrom-Json -AsHashtable
    foreach ($framework in $template.dependencies.Values) {
        if ($framework.Count) { throw 'Include template dependencies in Licenses.cs before adding packages' }
    }
    foreach ($lock in $locks) {
        $hash = (Get-FileHash -LiteralPath $lock).Hash
        Write-Output "$hash  $lock"
    }
    $commit = git rev-parse HEAD
    Write-Output "commit=$commit OS=$([Environment]::OSVersion) SDK=$sdk Git=$(git --version) PowerShell=$($PSVersionTable.PSVersion)"
    Write-Output "Verified $($actual.Count) sources in $($groups.Count) groups and $($locks.Count) lock files."
} finally { Pop-Location }
