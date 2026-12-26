#requires -Version 7.4
# Creates a local, versioned candidate. Approval and distribution are external.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$output = Join-Path $root "artifacts/workbuddy/$([guid]::NewGuid().ToString('N'))"
$dist = Join-Path $output 'win-x64'
dotnet publish "$PSScriptRoot/GenericMcp.WorkBuddy.csproj" -c Release -r win-x64 --self-contained true -p:NuGetLockFilePath=obj/win-x64.lock.json -p:DebugType=None -o $dist
$files = [ordered]@{}
foreach ($file in (Get-ChildItem $dist -File -Recurse | Sort-Object FullName)) {
    $name = [IO.Path]::GetRelativePath($dist,$file.FullName).Replace('\','/')
    $files[$name] = (Get-FileHash -LiteralPath $file.FullName).Hash.ToLowerInvariant()
}
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo("$dist/GenericMcp.WorkBuddy.dll").ProductVersion
$policy = Get-Content "$dist/workbuddy.json" -Raw | ConvertFrom-Json
$record = [ordered]@{releaseId=$policy.releaseId; rid='win-x64'; version=$version; sha256=$files}
$record | ConvertTo-Json -Depth 4 | Set-Content "$dist/release.json" -Encoding utf8NoBOM
$zip = "$output/GenericMcp.WorkBuddy-win-x64.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($dist,$zip)
if ($IsWindows) {
    $test = Join-Path $output 'unpacked'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip,$test)
    $snapshot = Get-Content "$test/release.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($item in $snapshot.sha256.GetEnumerator()) {
        if ((Get-FileHash -LiteralPath (Join-Path $test $item.Key)).Hash -ne $item.Value) {
            throw 'Unpacked file digest mismatch'
        }
    }
    # Test the unpacked apphost without giving it access to developer tools via PATH.
    $previousPath = $env:PATH
    $exe = Join-Path $test 'GenericMcp.WorkBuddy.exe'
    Push-Location $test
    try {
        $env:PATH = "$env:SystemRoot\System32"
        & $exe --check-policy
        $original = [IO.File]::ReadAllBytes("$test/workbuddy.json")
        try {
            [IO.File]::AppendAllText("$test/workbuddy.json", " ")
            $PSNativeCommandUseErrorActionPreference = $false
            & $exe --check-policy 2>$null
            if ($LASTEXITCODE -ne 1) { throw 'Expected changed policy to be rejected' }
        } finally {
            $PSNativeCommandUseErrorActionPreference = $true
            [IO.File]::WriteAllBytes("$test/workbuddy.json", $original)
        }
        & $exe --check-policy
    } finally {
        $env:PATH = $previousPath
        Pop-Location
    }
}
Get-FileHash -LiteralPath $zip | Format-List Path,Hash
