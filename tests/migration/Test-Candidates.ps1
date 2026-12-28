#requires -Version 7.4
# Only read trusted local fixtures. All output is discarded after the comparison.
param([string]$Evidence=$env:MCP_CATALOG_OUTPUT)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$root=(Resolve-Path "$PSScriptRoot/../..").Path
$inputDir=(Resolve-Path $Evidence).Path
$oldOutput=$env:MCP_CATALOG_OUTPUT
$oldImages=$env:MCP_CATALOG_IMAGES
$box=[IO.Directory]::CreateTempSubdirectory('mcp-candidates-')
Push-Location $root
try {
    $cat=Join-Path $root 'tools/GenericMcp.Catalog/bin/Release/net10.0/GenericMcp.Catalog.dll'
    $replay=$box.CreateSubdirectory('replay').FullName
    $candidate=$box.CreateSubdirectory('candidate').FullName
    foreach ($key in 'generic','generic-extended','inventory','stock','order','delegation','discovery','partner') {
        foreach ($dest in $replay,$candidate) {
            Copy-Item -LiteralPath "$inputDir/$key.json" -Destination $dest
        }
    }
    $images=@{}
    foreach ($key in 'generic','gateway','delegation','postgrest','psql','edge','order','inventory','partner') {
        $hash=[Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes("offline-rehearsal/$key"))
        $images[$key]='sha256:'+([Convert]::ToHexString($hash)).ToLowerInvariant()
    }
    $lock=Join-Path $box.FullName 'images.json'
    $images | ConvertTo-Json | Set-Content $lock -Encoding utf8NoBOM
    foreach ($suffix in '','-pinned') {
        $env:MCP_CATALOG_IMAGES=if ($suffix) { $lock } else { $null }
        foreach ($name in 'business','inventory-only','partners') {
            $options=@()
            if ($name -ne 'business') { $options+= "--$name" }
            $env:MCP_CATALOG_OUTPUT=$replay
            dotnet $cat business @options
            $env:MCP_CATALOG_OUTPUT=$candidate
            dotnet $cat business @options
            $before="$replay/$name$suffix"
            $after="$candidate/$name$suffix"
            function Get-BundleHashes([string]$Path) {
                foreach ($file in (Get-ChildItem -LiteralPath $Path -Recurse -File)) {
                    $relative=[IO.Path]::GetRelativePath($Path,$file.FullName)
                    "$relative $((Get-FileHash -LiteralPath $file.FullName).Hash)"
                }
            }
            $expected=@(Get-BundleHashes $before)
            $diff=Compare-Object -CaseSensitive $expected @(Get-BundleHashes $after)
            if ($diff) { throw "Bundle drift: $($diff.InputObject -join ', ')" }
            Write-Output "PASS $name$suffix $($expected.Count) files"
        }
    }
    function Assert-JsonEqual([string]$First,[string]$Second,[switch]$Plan) {
        $a=[System.Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($First))
        $b=[System.Text.Json.Nodes.JsonNode]::Parse([IO.File]::ReadAllText($Second))
        if ($Plan) {
            foreach ($pair in @(@($a,$replay),@($b,$candidate))) {
                $archive=$pair[0]['archive']
                $relative=[IO.Path]::GetRelativePath($pair[1],$archive['directory'].ToString())
                if ($relative -notmatch '^(business|partners)-trial[/\\]r[0-9]+$') { throw 'Unexpected archive path' }
                $archive['directory']=[System.Text.Json.Nodes.JsonValue]::Create([string]$relative)
            }
        }
        if (![System.Text.Json.Nodes.JsonNode]::DeepEquals($a,$b)) { throw "Plan drift: $Second" }
    }

    function Assert-Rejected([string[]]$Options) {
        $PSNativeCommandUseErrorActionPreference=$false
        $null=dotnet $cat @Options 2>&1
        if ($LASTEXITCODE -ne 1) { throw "Unexpected rejection status for $($Options[0])" }
    }
    # Use the same immutable bundle and request for both replays.
    $env:MCP_CATALOG_OUTPUT=$candidate
    $request=Join-Path $box.FullName 'request.json'
    $decision=Join-Path $box.FullName 'approval.json'
    $proposal=@{profile='business';directory="$candidate/business-pinned/r1";revision=1
        previous=$null;environment='offline';visibility=@{stock_items=$true}}
    $proposal | ConvertTo-Json | Set-Content $request
    dotnet $cat plan $request | Set-Content "$replay/plan.json"
    dotnet $cat plan $request | Set-Content "$candidate/plan.json"
    Assert-JsonEqual "$replay/plan.json" "$candidate/plan.json"
    $plan=Get-Content "$candidate/plan.json" -Raw | ConvertFrom-Json
    @{planSha256=$plan.planSha256;businessApproval='fixture/one';dataApproval='fixture/two'} |
        ConvertTo-Json | Set-Content $decision
    Assert-Rejected @('activation',$request,$decision)
    # Exercise the production binding with synthetic inputs only. Unbound plans
    # have no activation authority, even when the checkout is clean.
    $refs=@{docs='registry.example.org/team/docs@sha256:'+('2'*64)}
    foreach ($pair in $plan.images.PSObject.Properties) {
        if ($pair.Name -ne 'postgrest') { $refs[$pair.Name]="registry.example.org/team/$($pair.Name)@$($pair.Value)" }
    }
    $proposal.runtime=@{images=$refs;dns='10.43.0.10';clusterDomain='cluster.local'
        origin='https://mcp.example.org';gatewayNamespace='kube-system';gatewayName='traefik'
        listener='websecure';configRevision='test1';delegationCertificateSha256='3'*64
        signingKid='offline';signingModulus='_'*512
        foundations=@{supabase=@{namespace='supabase';issuer='https://project.example.org/auth/v1';databaseName='postgres'
            api=@{service='api';app='gateway';port=443;targetPort=8443}
            database=@{service='postgres';app='db';port=5432;targetPort=5432}}}}
    $proposal | ConvertTo-Json -Depth 12 | Set-Content $request
    $plan=dotnet $cat plan $request | ConvertFrom-Json -Depth 80
    $approval=@{planSha256=$plan.planSha256;businessApproval='fixture/one';dataApproval='fixture/two'}
    $approval | ConvertTo-Json | Set-Content $decision
    Assert-Rejected @('activation',$request,$decision)
    $approval.preflight=@{}
    foreach ($check in $plan.runtime.preflight.checks) {
        $approval.preflight[$check]=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes("offline/$check"))).ToLowerInvariant()
    }
    $approval | ConvertTo-Json | Set-Content $decision
    if (!$plan.dirty) {
        $sql=dotnet $cat activation $request $decision
        $transaction=dotnet $cat activation $request $decision
        if (($sql -join [char]10) -notmatch "publish_catalog") { throw "Missing activation SQL" }
        if (($sql -join [char]10) -cne ($transaction -join [char]10)) { throw 'Activation SQL drift' }
    }
    $env:MCP_CATALOG_OUTPUT=$replay
    dotnet $cat rehearse
    $review=(Get-Item "$replay/rehearsal-*/review.json").FullName
    $env:MCP_CATALOG_OUTPUT=$candidate
    dotnet $cat rehearse "$candidate/review"
    Assert-JsonEqual $review "$candidate/review/review.json"

    $base=@{}
    $refs=@{}
    $proofs=@{}
    $sdk=@{}
    foreach ($name in 'generic','delegation','router','edge','postgrest','db','order','inventory','partner','a','b') {
        $id=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($name))).ToLowerInvariant()
        $base[$name]="registry.example.invalid/lab/$name@sha256:$id"
        $refs[$name]=$base[$name]
        $proofs[$name]=@{digest="sha256:$id";commit=$id.Substring(0,40);files=@{'OrderMcp.Domain.dll'=$id}}
        $sdk[$name]=$id
    }
    $proofs.order=$proofs.a
    $owner=@{name='mcp-verify-m4-0123abcd';uid='fixture-only'}
    $commit=git rev-parse HEAD
    foreach ($profile in 'business','partners') {
        $inputs=@{images=$base;refs=$refs;proofs=$proofs;locks=$sdk;owner=$owner}
        foreach ($dest in $replay,$candidate) {
            $trial=New-Item -ItemType Directory -Path "$dest/$profile-trial"
            foreach ($key in $inputs.Keys) {
                $inputs[$key] | ConvertTo-Json -Depth 10 | Set-Content "$trial/$key.json" -Encoding utf8NoBOM
            }
        }
        $env:MCP_CATALOG_OUTPUT=$replay
        dotnet $cat governed "$replay/$profile-trial" $commit $profile
        $env:MCP_CATALOG_OUTPUT=$candidate
        dotnet $cat governed "$candidate/$profile-trial" $commit $profile
        $expected=@(Get-ChildItem "$replay/$profile-trial/plan-*.json" -File)
        if (!$expected.Count -or $expected.Count -ne @(Get-ChildItem "$candidate/$profile-trial/plan-*.json" -File).Count) { throw 'Missing plan' }
        foreach ($file in $expected) {
            Assert-JsonEqual $file.FullName "$candidate/$profile-trial/$($file.Name)" -Plan
        }
        Write-Output "PASS $profile delivery plans, SQL, render digests and state"
    }
    # A valid resume must recheck the exact prefix, including approvals and owner.
    dotnet $cat governed "$candidate/partners-trial" $commit partners
    $archive=(Get-Content "$candidate/business-trial/plan-1.json" -Raw | ConvertFrom-Json -AsHashtable).archive
    $archive.epoch=$null
    $archive | ConvertTo-Json -Depth 10 | Set-Content "$candidate/archive.json"
    $null=dotnet $cat implementation "$candidate/archive.json"
    $archive.Remove('epoch')
    $archive | ConvertTo-Json -Depth 10 | Set-Content "$candidate/archive.json"
    Assert-Rejected @('implementation',"$candidate/archive.json")
    if ($plan.dirty) { Assert-Rejected @('activation',$request,$decision) }
    $proposal.visibility=@{unknown=$true}
    $proposal | ConvertTo-Json -Depth 12 | Set-Content $request
    Assert-Rejected @('plan',$request)
    # Generate a self-consistent inventory bundle from a changed deployment template.
    # A matching manifest and capacity record alone must not authorize extra replicas.
    if ($env:GIT_DIR -or $env:GIT_WORK_TREE -or $env:GIT_INDEX_FILE -or $env:GIT_OBJECT_DIRECTORY) {
        throw 'Expected a shell without Git repository overrides'
    }
    $fixture=$box.CreateSubdirectory('drift').FullName
    foreach ($dir in 'catalog','deploy/k3s/phase2','deploy/k3s/business') {
        $null=[IO.Directory]::CreateDirectory("$fixture/$dir")
        if ($dir -eq 'catalog') {
            Copy-Item "$root/catalog/business" "$fixture/catalog" -Recurse
            Copy-Item "$root/catalog/*.json" "$fixture/catalog"
        } else {
            Get-ChildItem "$root/$dir" -File | Copy-Item -Destination "$fixture/$dir"
        }
    }
    Push-Location $fixture
    try {
        git init -q
        git -c commit.gpgSign=false -c user.name=fixture -c user.email=fixture@example.invalid commit -qm fixture --allow-empty
        $template="$fixture/deploy/k3s/business/service.yaml"
        [IO.File]::WriteAllText($template,[IO.File]::ReadAllText($template).Replace('replicas: 1','replicas: 3'))
        $PSNativeCommandUseErrorActionPreference=$false
        $diagnostic=dotnet $cat rehearse "$fixture/review" 2>&1 | Out-String
        if ($LASTEXITCODE -ne 1 -or $diagnostic -notmatch 'B15 replica or surge drift') {
            throw "Expected B15 rejection during rehearsal, got $diagnostic"
        }
        Write-Output 'PASS rejected rendered replica drift before approval'
    } finally {
        $PSNativeCommandUseErrorActionPreference=$true
        Pop-Location
    }
    $owner.uid='changed'
    $owner | ConvertTo-Json | Set-Content "$candidate/partners-trial/owner.json"
    Assert-Rejected @('governed',"$candidate/partners-trial",$commit,'partners')
    $env:MCP_CATALOG_OUTPUT=$box.CreateSubdirectory('tampered').FullName
    Copy-Item "$candidate/*.json" $env:MCP_CATALOG_OUTPUT
    Add-Content "$env:MCP_CATALOG_OUTPUT/partner.json" ' '
    Assert-Rejected @('business','--partners')
    if (Test-Path "$env:MCP_CATALOG_OUTPUT/partners-pinned") { throw 'Wrote untrusted partner release' }
    $images.order='latest'
    $images | ConvertTo-Json | Set-Content $lock
    $env:MCP_CATALOG_IMAGES=$lock
    Assert-Rejected @('business')
    if (Test-Path "$env:MCP_CATALOG_OUTPUT/business-pinned") { throw 'Wrote unpinned business release' }
    Write-Output 'PASS rejected changed owner, snapshot drift and mutable image'
} finally {
    $env:MCP_CATALOG_OUTPUT=$oldOutput
    $env:MCP_CATALOG_IMAGES=$oldImages
    Pop-Location
    if ($box.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $box.Name -like 'mcp-candidates-*') {
        # Git creates read-only loose objects on Windows.
        Remove-Item -LiteralPath $box.FullName -Recurse -Force
    }
}
