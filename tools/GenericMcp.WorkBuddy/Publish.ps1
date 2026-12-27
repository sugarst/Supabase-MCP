#requires -Version 7.4
# Creates a local, versioned candidate. Approval and distribution are external.
param([Parameter(Mandatory)][string]$Bundle,
      [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$ManifestSha256)
$ErrorActionPreference = 'Stop'
$Bundle = (Resolve-Path -LiteralPath $Bundle).Path
function Assert-ApprovedPolicy([string]$Directory) {
    $manifest = [IO.File]::ReadAllBytes("$Directory/manifest.json")
    if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($manifest)) -ne $ManifestSha256) {
        throw 'Manifest approval mismatch'
    }
    $approved = [Text.Encoding]::UTF8.GetString($manifest) | ConvertFrom-Json -AsHashtable
    $policy = Get-Content -LiteralPath "$Directory/workbuddy.json" -Raw | ConvertFrom-Json -AsHashtable
    if (!$policy.releaseId -or $policy.releaseId -cne $approved.releaseId -or
        (Get-FileHash -LiteralPath "$Directory/workbuddy.json").Hash.ToLowerInvariant() -cne $approved.sha256.'workbuddy.json') {
        throw 'Desktop policy does not match approved release'
    }
}
Assert-ApprovedPolicy $Bundle
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$parent = [IO.Directory]::CreateDirectory("$root/artifacts/workbuddy")
$id = [guid]::NewGuid().ToString('N')
$output = Join-Path $parent.FullName $id
$check = $null
$stage = $parent.CreateSubdirectory(".publish-$id")
try {
    $check = [IO.Directory]::CreateTempSubdirectory('workbuddy-check-')
    $dist = Join-Path $stage.FullName 'win-x64'
    dotnet publish "$PSScriptRoot/GenericMcp.WorkBuddy.csproj" -c Release -r win-x64 --self-contained true -p:NuGetLockFilePath=obj/win-x64.lock.json "-p:ApprovedBundle=$Bundle" "-p:ApprovedManifest=$ManifestSha256" -p:DebugType=None -o $dist
    Assert-ApprovedPolicy $dist
    $files = [ordered]@{}
    foreach ($file in (Get-ChildItem $dist -File -Recurse | Sort-Object FullName)) {
        $name = [IO.Path]::GetRelativePath($dist,$file.FullName).Replace('\','/')
        $files[$name] = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()
    }
    $version = [Diagnostics.FileVersionInfo]::GetVersionInfo("$dist/GenericMcp.WorkBuddy.dll").ProductVersion
    $policy = Get-Content "$dist/workbuddy.json" -Raw | ConvertFrom-Json
    $record = [ordered]@{releaseId=$policy.releaseId; rid='win-x64'; version=$version; sha256=$files}
    $record | ConvertTo-Json -Depth 4 | Set-Content "$dist/release.json" -Encoding utf8NoBOM
    $zip = "$($stage.FullName)/GenericMcp.WorkBuddy-win-x64.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($dist,$zip)
    $test = $check.FullName
    [IO.Compression.ZipFile]::ExtractToDirectory($zip,$test)
    Assert-ApprovedPolicy $test
    if ((Get-FileHash "$test/release.json").Hash -ne (Get-FileHash "$dist/release.json").Hash) { throw 'Release record drift' }
    $actual = @(Get-ChildItem -LiteralPath $test -Recurse -Force -File | ForEach-Object {
        [IO.Path]::GetRelativePath($test,$_.FullName).Replace('\','/')
    })
    if ((Compare-Object -CaseSensitive (@($files.Keys) + 'release.json') $actual)) { throw 'Unexpected desktop archive contents' }
    foreach ($item in $files.GetEnumerator()) {
        if ((Get-FileHash -LiteralPath (Join-Path $test $item.Key)).Hash -ne $item.Value) {
            throw 'Unpacked file digest mismatch'
        }
    }
    if ($IsWindows) {
        # Test the unpacked apphost without giving it access to developer tools via PATH.
        $previousPath = $env:PATH
        $exe = Join-Path $test 'GenericMcp.WorkBuddy.exe'
        Push-Location $test
        try {
            $env:PATH = "$env:SystemRoot\System32"
            & $exe --check-policy
            $original = [IO.File]::ReadAllBytes("$test/workbuddy.json")
            $recordBytes = [IO.File]::ReadAllBytes("$test/manifest.json")
            try {
                [IO.File]::AppendAllText("$test/workbuddy.json", " ")
                $PSNativeCommandUseErrorActionPreference = $false
                & $exe --check-policy 2>$null
                if ($LASTEXITCODE -ne 1) { throw 'Expected changed policy to be rejected' }
                $altered = Get-Content "$test/manifest.json" -Raw | ConvertFrom-Json
                $altered.sha256.'workbuddy.json' = (Get-FileHash "$test/workbuddy.json").Hash.ToLowerInvariant()
                $altered | ConvertTo-Json -Depth 12 | Set-Content "$test/manifest.json"
                & $exe --check-policy 2>$null
                if ($LASTEXITCODE -ne 1) { throw 'Expected simultaneous manifest and policy substitution to fail' }
            } finally {
                [IO.File]::WriteAllBytes("$test/manifest.json", $recordBytes)
                $PSNativeCommandUseErrorActionPreference = $true
                [IO.File]::WriteAllBytes("$test/workbuddy.json", $original)
            }
            & $exe --check-policy
        } finally {
            $env:PATH = $previousPath
            Pop-Location
        }
    }
    [IO.Directory]::Move($stage.FullName,$output)
} finally {
    if ($check -and $check.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        $check.Name -like 'workbuddy-check-*') { Remove-Item -LiteralPath $check.FullName -Recurse -Force }
    if ($stage.Parent.FullName -eq $parent.FullName -and $stage.Name -ceq ".publish-$id" -and
        [IO.Directory]::Exists($stage.FullName)) { Remove-Item -LiteralPath $stage.FullName -Recurse -Force }
}
Get-FileHash -LiteralPath "$output/GenericMcp.WorkBuddy-win-x64.zip" | Format-List Path,Hash
