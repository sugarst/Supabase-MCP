#requires -Version 7.4
# All Git operations and malformed inputs are confined to synthetic, disposable fixtures.
param([string]$Python = 'python', [switch]$OfflineOnly)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if ($env:GIT_DIR -or $env:GIT_WORK_TREE -or $env:GIT_INDEX_FILE -or $env:GIT_OBJECT_DIRECTORY) {
    throw 'Use a clean shell without Git repository overrides for the synthetic fixtures.'
}
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$box = [IO.Directory]::CreateTempSubdirectory('MCP 验证 ').FullName
$repo = "$box/review"
$licenses = "$box/tools/scripts/Licenses.cs"
$review = "$box/tools/scripts/ReviewHistory.cs"

function Start-Tool([string]$Dir, [string]$Exe, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.WorkingDirectory = $Dir
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.Environment['DOTNET_NOLOGO'] = '1'
    $info.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    $bytes = [IO.MemoryStream]::new()
    return @{ Process=$process; Bytes=$bytes; Copy=$process.StandardOutput.BaseStream.CopyToAsync($bytes)
        Error=$process.StandardError.ReadToEndAsync() }
}

function Read-Tool($Run, [int]$Expected) {
    try {
        if (!$Run.Process.WaitForExit(120000)) { $Run.Process.Kill($true); throw 'Tool timed out' }
        $null = $Run.Copy.GetAwaiter().GetResult()
        $out = [Text.Encoding]::UTF8.GetString($Run.Bytes.ToArray())
        $err = $Run.Error.GetAwaiter().GetResult()
        if (($out + $err).Contains('sample.marker') -or ($out + $err).Contains('SAMPLE.MARKER')) {
            throw 'Private marker appeared in output'
        }
        if ($Run.Process.ExitCode -ne $Expected) {
            throw "Unexpected exit $($Run.Process.ExitCode), expected $Expected. $err"
        }
        return @{ Output=$out; Error=$err }
    } finally { $Run.Bytes.Dispose(); $Run.Process.Dispose() }
}

function Test-Review([string]$Dir, [int]$Code, [string[]]$Options, [string]$Expected) {
    $result = Read-Tool (Start-Tool $Dir dotnet (@('run','--file',$review,'--') + $Options)) $Code
    if ($result.Output.TrimEnd() -cnotmatch $Expected) { throw "Unexpected review result for $Options" }
    if ($Expected -eq '^$' -and !$result.Error) { throw 'Missing review error' }
    if (!$OfflineOnly) {
        $old = Read-Tool (Start-Tool $Dir $Python (@("$box/tools/review-history.py") + $Options)) $Code
        if ($old.Output.Replace("`r`n","`n") -cne $result.Output.Replace("`r`n","`n")) {
            throw "Python review differs for $Options"
        }
    }
}

try {
    foreach ($folder in 'tools/scripts','tools/GenericMcp.Catalog','tests','sdk','samples/OrderExtension',
                         'site','src/Demo/obj','packages/demo/1.0.0','review') {
        $null = [IO.Directory]::CreateDirectory("$box/$folder")
    }
    foreach ($file in 'global.json','Directory.Build.props','Directory.Build.targets','Directory.Packages.props',
                       'samples/OrderExtension/OrderExtension.targets','LICENSE','NOTICE',
                       'tools/scripts/Licenses.cs','tools/scripts/ReviewHistory.cs') {
        Copy-Item -LiteralPath "$root/$file" -Destination "$box/$file"
    }
    if (!$OfflineOnly) {
        & $Python --version
        Copy-Item "$root/tools/licenses.py","$root/tools/review-history.py" "$box/tools"
    }
    Set-Content "$box/NuGet.Config" '<configuration><packageSources><clear /></packageSources></configuration>'
    Set-Content "$box/src/Demo/Demo.csproj" '<Project />'
    $lock = "$box/src/Demo/packages.lock.json"
    $assets = "$box/src/Demo/obj/project.assets.json"
    $nuspec = "$box/packages/demo/1.0.0/demo.nuspec"
    $npm = "$box/site/package-lock.json"
    Set-Content $lock -Encoding utf8BOM '{"dependencies":{"net10.0":{"Demo":{"type":"Direct","resolved":"1.0.0"},"OurLib":{"type":"Project"},"GenericMcp.Core":{"type":"Direct"},"GenericMcp.Business.Sdk":{"type":"Direct"}},"net10.0/linux-x64":{"Demo":{"type":"Transitive","resolved":"1.0.0"}}}}'
    Set-Content $assets (@{packageFolders=[ordered]@{"$box/empty"=@{};"$box/packages"=@{}}} | ConvertTo-Json)
    Set-Content $nuspec '<package xmlns="urn:test"><metadata><license type="file">a,b.txt</license></metadata></package>'
    Set-Content $npm '{"packages":{"":{},"node_modules/dep/node_modules/@demo/item":{"version":"1","license":"MIT"},"node_modules/other":{"version":"2"}}}'
    Set-Content "$box/tools/GenericMcp.Catalog/package-lock.json" '{"packages":{"node_modules/@demo/item":{"version":"1","license":"MIT"},"node_modules/other/node_modules/@demo/item":{"version":"2","license":"MIT"}}}'
    $expected = @(
        'ecosystem,name,version,declared_license'
        'npm,@demo/item,1,MIT'
        'npm,@demo/item,2,MIT'
        'npm,other,2,UNKNOWN'
        'nuget,Demo,1.0.0,"file:a,b.txt"'
        ''
    ) -join "`n"
    # Compile two file-based apps concurrently on a cold path, with no package feeds.
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $cold = Start-Tool "$box/src" dotnet @('run','--file',$licenses)
    $other = Start-Tool $box dotnet @('run','--file',$review,'--','--help')
    $null = Read-Tool $other 0
    if ((Read-Tool $cold 0).Output -cne $expected) { throw 'Cold CSV output differs' }
    Write-Output "Cold concurrent builds: $($timer.ElapsedMilliseconds) ms"
    foreach ($case in 'file','url','unknown') {
        if ($case -eq 'url') {
            Set-Content $nuspec '<package><metadata><licenseUrl>legacy</licenseUrl></metadata></package>'
            $expected = $expected.Replace('"file:a,b.txt"','legacy')
        }
        if ($case -eq 'unknown') {
            Set-Content $nuspec '<package><metadata /></package>'
            $expected = $expected.Replace('legacy','UNKNOWN')
        }
        $actual = Read-Tool (Start-Tool $box dotnet @('run','--file',$licenses)) 0
        if ($actual.Output -cne $expected) { throw "CSV differs: $case" }
        if (!$OfflineOnly) {
            $old = Read-Tool (Start-Tool $box $Python @("$box/tools/licenses.py")) 0
            if ($actual.Output -cne $old.Output) { throw "Python CSV differs: $case" }
        }
    }
    foreach ($file in $lock,$assets,$nuspec,$npm,"$box/tools/GenericMcp.Catalog/package-lock.json") {
        [IO.File]::Move($file,"$file.off")
        $failure = Read-Tool (Start-Tool $box dotnet @('run','--file',$licenses)) 1
        if ($failure.Output -or !$failure.Error) { throw 'Missing input produced incomplete CSV' }
        [IO.File]::Move("$file.off",$file)
    }
    Set-Content $nuspec '<package />'
    $failure = Read-Tool (Start-Tool $box dotnet @('run','--file',$licenses)) 1
    if ($failure.Output -or !$failure.Error) { throw 'Missing metadata produced incomplete CSV' }
    if (Get-ChildItem "$box/tools/scripts" -Force -Exclude '*.cs') { throw 'Unexpected build outputs in script directory' }
    Write-Output 'PASS licenses: offline cold start, concurrent builds, repeated CSV, required inputs'

    # The author address is deliberately excluded from the history results.
    git -C $repo init -q
    git -C $repo config core.autocrlf false
    git -C $repo config user.name Synthetic
    git -C $repo config user.email synthetic@example.invalid
    Set-Content "$repo/sample file.txt" "line 1`nSAMPLE.MARKER`nsample.marker" -NoNewline
    Set-Content "$box/markers.txt" 'sample.marker'
    git -C $repo add -- 'sample file.txt'
    git -C $repo -c commit.gpgSign=false commit -qm 'base'
    Set-Content "$repo/sample file.txt" 'clean'
    $markers = @('--pattern-file',"$box/markers.txt")
    Test-Review $repo 1 $markers "^objects \{'blob': 1\} review \{'site': 1\}$"
    $null = [IO.Directory]::CreateDirectory("$repo/subdir")
    $nested = Read-Tool (Start-Tool "$repo/subdir" dotnet (@('run','--file',$review,'--') + $markers)) 1
    if ($nested.Output.TrimEnd() -cne "objects {'blob': 1} review {'site': 1}") {
        throw 'Review from a subdirectory skipped part of the index'
    }
    Test-Review $repo 1 ($markers + '--locations') '^site [0-9a-f]{12} 2\r?\nobjects '
    git -C $repo add -- 'sample file.txt'
    git -C $repo -c commit.gpgSign=false commit -qm 'update'
    Test-Review $repo 0 @() "^objects \{'blob': 1\} review \{\}$"
    Test-Review $repo 1 ($markers + '--history') "review \{'site': 1\}$"
    Test-Review $repo 0 @('--history') "review \{\}$"
    # A synthetic address in a binary blob should be counted once and never echoed.
    [IO.File]::WriteAllBytes("$repo/synthetic.bin", [byte[]]@(0,255,10) + [Text.Encoding]::ASCII.GetBytes('sample.marker@example.invalid'))
    git -C $repo add -- synthetic.bin
    Test-Review $repo 1 @('--locations') '^email [0-9a-f]{12} 2\r?\nobjects '
    Test-Review $repo 2 @('--invalid') '^$'
    Test-Review $box 1 @() '^$'
    git clone -q --no-local --depth 1 $repo "$box/shallow"
    Test-Review "$box/shallow" 1 @('--history') '^$'
    Write-Output 'PASS history: full index, marker, redaction, locations, history, arguments, Git failure, shallow clone'
} finally {
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    if ([IO.Path]::GetFullPath($box).StartsWith($tempRoot) -and (Split-Path $box -Leaf) -like 'MCP 验证 *') {
        Remove-Item -LiteralPath $box -Force -Recurse
    }
}
