# Historical F1 is the first package-based consumer. Keep all rebuilt assets outside the candidate feed.
param([Parameter(Mandatory)][string]$Destination,[Parameter(Mandatory)][string]$Feed)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$candidate=(Resolve-Path $Feed).Path
$box=(New-Item -ItemType Directory $Destination).FullName
$old="$box/previous"
$base=git -C $root rev-parse '3b5d7d2^{commit}'
git -C $root archive --format=zip "--output=$box/base.zip" $base
Expand-Archive -LiteralPath "$box/base.zip" -DestinationPath $old
$prior=$env:MCP_BUSINESS_FEED
$priorOutput=$env:MCP_CATALOG_OUTPUT
$packages='Contracts','Client','Hosting'
Push-Location $old
try {
    $feedDir=(New-Item -ItemType Directory artifacts/phase2/feed).FullName
    Copy-Item "$candidate/GenericMcp.Core.0.4.0.nupkg" $feedDir
    '<Project><ItemGroup><NuGetPackInput Include="$(CandidateFile)" /><NuGetPackOutput Include="$(CandidateFile)" /></ItemGroup></Project>' |
        Set-Content "$box/validation.targets" -Encoding utf8NoBOM
    foreach ($component in $packages) {
        $project="sdk/GenericMcp.Business.$component"
        dotnet restore $project --locked-mode
        dotnet pack $project -c Release --no-restore -o $feedDir
    }
    foreach ($name in 'InventoryMcp','OrderMcp') {
        ./tests/phase2/Restore-Order.ps1 -Solution $name
        $env:MCP_CATALOG_OUTPUT="$box/baseline"
        $sln="samples/$name/$name.slnx"
        dotnet test $sln -c Release --no-restore -warnaserror
        $bin="samples/$name/$name.Tests/bin/Release/net10.0"
        $client=(Get-FileHash "$bin/$name.Host.dll").Hash
        foreach ($component in $packages) {
            $id="GenericMcp.Business.$component"
            $file="$id.1.0.0-preview.1.nupkg"
            if (!(Test-Path "$box/$id")) {
                Expand-Archive -LiteralPath "$candidate/$file" -DestinationPath "$box/$id"
                # Invoke the SDK's API validation target on the actual candidate nupkg.
                dotnet msbuild "sdk/$id/$id.csproj" -t:RunPackageValidation -p:Configuration=Release -p:EnablePackageValidation=true "-p:CandidateFile=$candidate/$file" "-p:CustomAfterMicrosoftCommonTargets=$box/validation.targets" "-p:PackageValidationBaselinePath=$feedDir/$file" -v:normal
                if (!(Get-ChildItem "sdk/$id/obj" -Recurse -Filter '*ValidatePackage.semaphore')) {
                    throw "No package validation receipt $id"
                }
            }
            Copy-Item "$box/$id/lib/net10.0/$id.dll" "$bin/$id.dll" -Force
        }
        $env:MCP_CATALOG_OUTPUT="$box/binary"
        dotnet test $sln -c Release --no-build --no-restore
        if ($client -ne (Get-FileHash "$bin/$name.Host.dll").Hash) { throw 'Unexpected recompile' }
        Write-Output "PASS frozen F1 $name binary with current libraries"
    }
    foreach ($component in $packages) {
        Copy-Item "$candidate/GenericMcp.Business.$component.1.0.0-preview.1.nupkg" $feedDir -Force
    }
    foreach ($name in 'InventoryMcp','OrderMcp') {
        ./tests/phase2/Restore-Order.ps1 -Solution $name
        $env:MCP_CATALOG_OUTPUT="$box/recompiled"
        dotnet build "samples/$name/$name.slnx" -c Release --no-restore --no-incremental -warnaserror
        dotnet test "samples/$name/$name.slnx" -c Release --no-restore --no-build
    }
    Push-Location $root
    try {
        dotnet run --project tools/GenericMcp.Catalog -c Release --no-restore -- baseline --business-only "$box/baseline" "$box/binary" "$box/recompiled"
    } finally { Pop-Location }
    Write-Output "PASS F1 source and binary compatibility with frozen observations"
} finally {
    Pop-Location
    $env:MCP_BUSINESS_FEED=$prior
    $env:MCP_CATALOG_OUTPUT=$priorOutput
}
