#requires -Version 7.4
# All Git operations and malformed inputs are confined to synthetic, disposable fixtures.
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
$replay = "$box/tests/phase1/Replay.cs"

function Start-Tool([string]$Dir, [string]$Exe, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.WorkingDirectory = $Dir
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.Environment['DOTNET_NOLOGO'] = '1'
    $info.Environment['DOTNET_CLI_TELEMETRY_OPTOUT'] = '1'
    if ($Arguments -contains $replay) {
        $info.FileName = (Get-Command dotnet -CommandType Application | Select-Object -First 1).Source
        $info.Environment['PATH'] = if ($IsWindows) { "$env:SystemRoot\System32" } else { "$box/bin" }
    }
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
}

try {
    foreach ($folder in 'tools/scripts','tests/phase1','artifacts/phase1','bin','sdk','samples',
                         'site','src/Demo/obj','packages/demo/1.0.0','review') {
        $null = [IO.Directory]::CreateDirectory("$box/$folder")
    }
    foreach ($file in 'global.json','Directory.Build.props','Directory.Build.targets','Directory.Packages.props',
                       'LICENSE','NOTICE',
                       'tools/scripts/Licenses.cs','tools/scripts/ReviewHistory.cs','tests/phase1/Replay.cs') {
        Copy-Item -LiteralPath "$root/$file" -Destination "$box/$file"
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
    Set-Content $npm '{"packages":{"":{},"node_modules/dep/node_modules/@demo/item":{"version":"1","license":"MIT"},"node_modules/other":{"version":"2"},"node_modules/other/node_modules/@demo/item":{"version":"2","license":"MIT"}}}'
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
    }
    foreach ($file in $lock,$assets,$nuspec,$npm) {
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

    $dir = "$box/artifacts/phase1"
    $page = "$dir/replay.html"
    $first = '[0,"o","MCP Inspector CLI > list_tables"]'
    $last = '[0.75,"o","中文 \"quoted\" <b>&</script>"]'
    $header = '{"version":2,"title":"Keycloak | MCP Inspector CLI"}'
    Set-Content "$dir/Supabase.cast" @('{"version":2,"title":"Supabase | MCP Inspector CLI"}',$first,$last)
    Set-Content $page 'previous'
    $run = @('run','--file',$replay)
    $missing = Read-Tool (Start-Tool $box dotnet $run) 1
    if (!$missing.Error -or (Get-Content $page) -cne 'previous') { throw 'Missing track replaced replay' }
    Set-Content "$dir/Keycloak.cast" @($header,$first,$last)
    $null = Read-Tool (Start-Tool $box dotnet $run) 0
    $html = Get-Content $page -Raw
    $hash = (Get-FileHash $page).Hash
    if (($html -split '</script>').Count -ne 2 -or !$html.Contains('textContent=event[2]') -or
        $html -cnotmatch 'of (\[.*\])\.entries\(\)') { throw 'Unsafe or missing replay data' }
    $tracks = $Matches[1] | ConvertFrom-Json
    if (($tracks.name -join ',') -cne 'Supabase,Keycloak') { throw 'Unexpected track order' }
    foreach ($track in $tracks) {
        if ($track.events.Count -ne 2 -or $track.events[0][0] -ne 0 -or
            $track.events[1][0] -ne 0.75 -or $track.events[1][2] -cne '中文 "quoted" <b>&</script>') {
            throw 'Recording data changed'
        }
    }
    $badEvents = @('[', "$last`n$first", '[-1,"o","x"]', '[1e400,"o","x"]', '[2147484,"o","x"]',
        '[0,"i","x"]', '[0,"o",null]', '[0,"o","Bearer sample.marker"]',
        '[0,"o","11111111-1111-1111-1111-111111111111"]')
    $badInputs = @($header, "{`"version`":2}`n$first")
    $badInputs += @($header.Replace('Keycloak','Supabase'), $first) -join "`n"
    $badInputs += @($header.Replace(':2',':1'), $first) -join "`n"
    $badInputs += @($header.Replace(':2',':2,"version":2'), $first) -join "`n"
    $badInputs += @($header, '[0,"o","Bea"]', '[1,"o","rer sample.marker"]') -join "`n"
    $badInputs += @($header, '[0,"o","11111111-1111-"]', '[1,"o","1111-1111-111111111111"]') -join "`n"
    foreach ($bad in $badInputs + @($badEvents | ForEach-Object { "$header`n$_" })) {
        Set-Content "$dir/Keycloak.cast" $bad
        $failure = Read-Tool (Start-Tool $box dotnet $run) 1
        if (!$failure.Error -or $failure.Output -or (Get-FileHash $page).Hash -ne $hash -or
            (Get-ChildItem $dir -Force -Filter '*.tmp')) { throw 'Invalid recording damaged replay' }
    }
    Write-Output 'PASS replay: restricted PATH, two offline tracks, safe HTML and failed replacement'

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
