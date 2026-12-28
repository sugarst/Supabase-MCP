#requires -Version 7.4
param([string]$Evidence=$env:MCP_CATALOG_OUTPUT)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$box=[IO.Directory]::CreateTempSubdirectory('mcp-compile-')
$work=$box.FullName
$inputs=$box.CreateSubdirectory('inputs').FullName
$projection=$box.CreateSubdirectory('projection').FullName
$oldImages=$env:MCP_CATALOG_IMAGES
$oldEvidence=$env:MCP_CATALOG_OUTPUT
$env:MCP_CATALOG_IMAGES=$null
$registry="$work/registration.json"
$compiler='tools/GenericMcp.Catalog/bin/Release/net10.0/GenericMcp.Catalog.dll'
function Get-Sha([string]$File) { (Get-FileHash -LiteralPath $File -Algorithm SHA256).Hash.ToLowerInvariant() }
function Invoke-Candidate([string]$Name,[switch]$Reject,[string]$Sha=(Get-Sha $registry)) {
    $PSNativeCommandUseErrorActionPreference=$false
    dotnet $compiler compile $registry $Sha $inputs "$work/$Name"
    if ($Reject) {
        if (!$LASTEXITCODE -or (Test-Path "$work/$Name")) { throw "Accepted invalid candidate $Name" }
    } elseif ($LASTEXITCODE) { throw "Compilation failed $Name" }
}
function Assert-Rejected([scriptblock]$Action) {
    try { & $Action } catch { return }
    throw 'Unexpected projection acceptance'
}
Push-Location "$PSScriptRoot/../.."
try {
    Copy-Item -LiteralPath "$Evidence/discovery.json" -Destination $inputs
    $pins=@{'discovery.json'=(Get-Sha "$inputs/discovery.json")}
    $reg=@{snapshots=$pins;isolation=@{};registration=@{contracts=@();releases=@(@{revision=1;services=@()})
        data=@{resources=@();profile=@{releaseId='empty';tables=@{};views=@{}}}}}
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate empty
    if ((Get-Content "$work/empty/r1/contracts.json" -Raw | ConvertFrom-Json -AsHashtable).Count -ne 3) { throw 'Unexpected empty profile' }
    $empty="$work/empty/r1/generic.json"
    $hostDll='src/GenericMcp.Host/bin/Release/net10.0/GenericMcp.Host.dll'
    dotnet $hostDll --verify-projection $empty (Get-Sha $empty)
    Invoke-Candidate wrongApproval -Reject -Sha ('0'*64)
    Copy-Item -LiteralPath "$Evidence/stock.json" -Destination $inputs
    (Get-Content "$Evidence/inventory.json" -Raw).Replace('"inventory"','"orchid"').Replace('"inventory.check"','"orchid.check"') |
        Set-Content "$inputs/orchid.json"
    $pins['stock.json']=Get-Sha "$inputs/stock.json"
    $pins['orchid.json']=Get-Sha "$inputs/orchid.json"
    $reg.isolation.orchid='read-v1'
    $reg.registration=(Get-Content catalog/business/inventory-only.json -Raw).Replace('"inventory"','"orchid"').Replace('"inventory.check"','"orchid.check"') | ConvertFrom-Json -AsHashtable
    $reg.registration.data.profile=Get-Content catalog/stock-items.example.json -Raw | ConvertFrom-Json -AsHashtable
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    $images=@{}
    foreach ($key in 'generic','gateway','delegation','postgrest','psql','edge','orchid') {
        $images[$key]='sha256:'+('1'*64)
    }
    $env:MCP_CATALOG_IMAGES="$work/locks.json"
    $env:MCP_CATALOG_OUTPUT=$inputs
    $images | ConvertTo-Json | Set-Content $env:MCP_CATALOG_IMAGES
    Invoke-Candidate newService
    $previous=$null
    $registryDigest=Get-Sha $registry
    foreach ($revision in 1..3) {
        $directory="$work/newService/r$revision"
        $active=$revision -eq 2
        $request=@{profile='registered';registry=$registry;registrySha256=$registryDigest
            directory=$directory;revision=$revision;previous=$previous;environment='offline';visibility=@{}}
        $request | ConvertTo-Json -Depth 5 | Set-Content "$work/request.json"
        $plan=dotnet $compiler plan "$work/request.json" | ConvertFrom-Json
        if (!$plan.planSha256 -or $plan.registrySha256 -cne $registryDigest) { throw 'Unbound registered plan' }
        # Bind the same registered candidate to an isolated environment, without contacting Kubernetes.
        $references=@{}
        foreach ($pair in $plan.images.PSObject.Properties) {
            $references[$pair.Name]="registry.example.org/team/$($pair.Name)@$($pair.Value)"
        }
        foreach ($key in 'db','auth','kc','docs') { $references[$key]="registry.example.org/team/$key@sha256:"+('2'*64) }
        $bound=$request.Clone()
        $bound.runtime=@{layout='IsolatedLab';authMode='Keycloak';images=$references;dns='10.43.0.10';clusterDomain='cluster.local';entryIp='10.43.0.100'
            origin='https://mcp.example.org:30443';gatewayNamespace='kube-system';gatewayName='traefik'
            listener='websecure';configRevision='test1';delegationCertificateSha256='3'*64
            signingKid='offline';signingModulus='_'*512}
        $file="$work/runtime.json"
        $bound | ConvertTo-Json -Depth 8 | Set-Content $file
        $delivery=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
        $steps=$delivery.runtime.batches
        if (($steps.name -join ',') -cne 'network,prerequisites,database,identity,internal-entry,platform,maintenance,public-entry' -or
            $delivery.planSha256 -eq $plan.planSha256 -or
            ($steps.resources.items | Where-Object {$_.kind -eq 'Secret' -or $_.metadata.namespace -ne 'offline'})) {
            throw 'Incorrect independent release batches'
        }
        $pods=@{}
        foreach ($item in $steps.resources.items | Where-Object kind -eq Deployment) {
            $pods[$item.metadata.name]=$item.spec.template.spec
        }
        $dbStart=$pods.db.containers[0].command[2] -split '\r?\n'
        $restoreMode=[array]::IndexOf($dbStart,'chmod 0700 "$PGDATA"')
        $endInit=[array]::IndexOf($dbStart,'fi')
        if ($endInit -lt 0 -or $restoreMode -le $endInit -or
            !($dbStart[($restoreMode+1)..($dbStart.Length-1)] -cmatch '^exec postgres ') -or
            $pods.db.containers[0].securityContext.runAsUser -ne 100) {
            throw 'PostgreSQL must restore the retained data directory mode as its owner before startup'
        }
        if ($pods.api.initContainers[0].name -ne 'wait-db' -or
            $pods.api.initContainers[0].image -ne $references.psql -or
            $pods.api.initContainers[0].command[2] -notmatch 'timeout -k 2 60' -or
            $pods.delegation.hostAliases[0].ip -ne $bound.runtime.entryIp -or
            $pods.ContainsKey('orchid') -ne $active -or
            $steps[-1].resources.items[0].kind -ne 'HTTPRoute') { throw 'Incorrect cold start dependencies' }
        $config=$steps[1].resources.items | Where-Object {$_.metadata.name -like 'gateway-edge-*'}
        if ($config.data.'nginx.conf' -notmatch 'resolver 10\.43\.0\.10 valid=10s' -or
            $config.data.'nginx.conf' -notmatch 'proxy_connect_timeout 3s;' -or
            $config.data.'nginx.conf' -notmatch 'proxy_next_upstream off;' -or
            $config.data.'locations.conf' -notmatch 'delegation\.offline\.svc\.cluster\.local:8080 resolve' -or
            ($config.data.'locations.conf' -match 'orchid\.offline\.svc\.cluster\.local:8443 resolve') -ne $active) {
            throw 'Incomplete DNS configuration'
        }
        if ($active) {
            $entry=$steps[0].resources.items | Where-Object {$_.metadata.name -eq 'entry'}
            $issuerPeers=$entry.spec.ingress | Where-Object {$_.ports.port -contains 8443}
            $keyPeers=$entry.spec.ingress | Where-Object {$_.ports.port -contains 8445}
            if (($issuerPeers.from.podSelector.matchLabels.app -join ',') -ne 'delegation' -or
                ($keyPeers.from.podSelector.matchLabels.app -join ',') -ne 'orchid' -or
                $pods.orchid.initContainers -or $pods.generic.initContainers -or
                $pods.api.initContainers.Count -ne 1 -or $pods.db.containers[0].image -ne $references.db -or
                $pods.api.initContainers[0].env.valueFrom.secretKeyRef.key -notcontains 'DB_PASSWORD' -or
                $pods.kc.containers[0].startupProbe.httpGet.port -ne 9000 -or
                ($steps | Where-Object {$_.timeoutSeconds -le 0 -or !$_.gate})) {
                throw 'Incorrect internal identity boundary or startup budget'
            }
            $repeat=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
            if ($delivery.planSha256 -cne $repeat.planSha256) { throw 'Unstable independent plan' }
            $native=$bound.Clone()
            $native.runtime=$bound.runtime.Clone()
            $native.runtime.Remove('authMode')
            $native.runtime.images=$references.Clone()
            $native.runtime.images.Remove('kc')
            $native | ConvertTo-Json -Depth 8 | Set-Content $file
            $light=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
            $objects=$light.runtime.batches.resources.items
            $entryConfig=$objects | Where-Object { $_.metadata.name -eq 'entry-nginx' }
            $envConfig=$objects | Where-Object { $_.metadata.name -like 'delegation-settings-*' }
            if ($envConfig.data.AUTH_MODE -cne 'Supabase' -or
                $entryConfig.data.'locations.conf' -notmatch '/internal/workload/jwks' -or
                ($objects | ConvertTo-Json -Depth 80) -match 'kc_pool|/realms/|"kc"' -or
                $light.planSha256 -ceq $delivery.planSha256) { throw 'Native plan still depends on Keycloak' }
            $native.runtime.authMode='Supabase'
            $native | ConvertTo-Json -Depth 8 | Set-Content $file
            $explicit=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
            if ($explicit.runtime.batches[3].gate -cne 'auth-sessions-and-docs-ready') { throw 'Native gate missing' }
            $native.runtime.authMode='Keycloak'
            $native | ConvertTo-Json -Depth 8 | Set-Content $file
            Assert-Rejected { dotnet $compiler plan $file }
            Write-Output 'PASS default Supabase, explicit Supabase and independent Keycloak gates'
            # Reuse exactly the same application candidate with pre-existing provider Services.
            $external=$request.Clone()
            $external.runtime=$bound.runtime.Clone()
            $runtime=$external.runtime
            foreach ($field in 'layout','authMode','entryIp') { $runtime.Remove($field) }
            $runtime.images=$references.Clone()
            foreach ($key in 'kc','db','auth','postgrest') { $runtime.images.Remove($key) }
            $runtime.foundations=@{supabase=@{
                namespace='supabase';issuer='https://project.example.org/auth/v1';databaseName='postgres'
                api=@{service='api';app='gateway';port=443;targetPort=8443}
                database=@{service='postgres';app='db';port=5432;targetPort=5432}
            }}
            foreach ($enterprise in $false,$true) {
                if ($enterprise) {
                    $runtime.authMode='Keycloak'
                    $runtime.foundations.keycloak=@{
                        namespace='keycloak';issuer='https://sso.example.org/realms/team';exchangeClient='exchange'
                        api=@{service='iam';app='sso';port=9443;targetPort=8443}
                    }
                }
                $external | ConvertTo-Json -Depth 12 | Set-Content $file
                $split=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                $objects=$split.runtime.batches.resources.items
                $all=$objects | ConvertTo-Json -Depth 80
                if (($split.runtime.batches.name -join ',') -cne 'network,prerequisites,internal-entry,platform,maintenance,public-entry' -or
                    !$split.runtime.preflight.requiredBeforeApply -or $split.planSha256 -eq $delivery.planSha256 -or
                    ($objects | Where-Object { $_.metadata.namespace -ne 'offline' -or $_.metadata.name -in 'api','db','kc' }) -or
                    $all -match 'PersistentVolumeClaim|hostAliases|rest-env|kc-env|auth-env|/postgrest@|/admin/realms') {
                    throw 'External release must own MCP resources only'
                }
                $actual=@{}
                foreach ($app in $objects | Where-Object kind -eq Deployment) { $actual[$app.metadata.name]=$app.spec.template.spec }
                $identity=($objects | Where-Object { $_.metadata.name -eq 'workload-identity' }).data
                $locations=($objects | Where-Object { $_.metadata.name -eq 'entry-nginx' }).data.'locations.conf'
                $generic=$actual.generic.containers | Where-Object name -eq generic
                $delegation=$actual.delegation.containers[0].env
                $cleanup=($objects | Where-Object kind -eq CronJob).spec.jobTemplate.spec.template.spec.containers[0]
                $credentials=$cleanup.env | Where-Object { $_.valueFrom.secretKeyRef.name -eq 'maintenance-env' }
                if ($cleanup.envFrom -or ($credentials.valueFrom.secretKeyRef.key -join ',') -cne 'PGUSER,PGPASSWORD' -or
                    ($cleanup.env | Where-Object name -eq PGHOST).value -cne 'postgres.supabase.svc.cluster.local' -or
                    ($cleanup.env | Where-Object name -eq PGPORT).value -cne '5432' -or
                    ($cleanup.env | Where-Object name -eq PGDATABASE).value -cne 'postgres' -or
                    ($cleanup.env | Where-Object name -eq PGSSLMODE).value -cne 'verify-full') {
                    throw 'Cleanup must use the approved database endpoint and only import login credentials'
                }
                $policy=$objects | Where-Object kind -eq NetworkPolicy
                $dbPeers=$policy | Where-Object { $_.spec.egress.to.podSelector.matchLabels.app -contains 'db' }
                $appPolicy=$policy | Where-Object { $_.metadata.name -eq 'orchid' }
                if (($actual.generic.containers.name | Sort-Object) -join ',' -cne 'edge,generic' -or
                    ($generic.env | Where-Object name -eq Supabase__UsePostgrestSidecar).value -cne 'false' -or
                    $generic.env.value -notcontains 'https://api.supabase.svc.cluster.local' -or
                    $delegation.value -notcontains 'https://api.supabase.svc.cluster.local/auth/v1' -or
                    $delegation.value -notcontains 'https://project.example.org/auth/v1' -or
                    $delegation.value -notcontains 'postgres.supabase.svc.cluster.local' -or
                    ($dbPeers.metadata.name | Sort-Object) -join ',' -cne 'delegation,delegation-cleanup,generic' -or
                    ($appPolicy | ConvertTo-Json -Depth 50) -match '"supabase"|"keycloak"' -or
                    $identity.Delegation__JwksUrl -cne 'https://entry:8445/internal/workload/jwks' -or
                    $actual.orchid.containers[0].image -cne $pods.orchid.containers[0].image) {
                    throw 'External data access or workload isolation mismatch'
                }
                if ($enterprise) {
                    if ($identity.Delegation__Issuer -cne $runtime.foundations.keycloak.issuer -or
                        $locations -notmatch 'iam\.keycloak\.svc\.cluster\.local:9443 resolve' -or
                        $delegation.value -notcontains 'https://iam.keycloak.svc.cluster.local:9443/realms/team' -or
                        $split.planSha256 -eq $nativeHash) { throw 'Keycloak issuer/backchannel mismatch' }
                } else {
                    $nativeHash=$split.planSha256
                    if ($all -match '/realms/|"keycloak"' -or $identity.Delegation__ExchangeClient -cne 'mcp-delegation') {
                        throw 'Unexpected Keycloak dependency'
                    }
                }
            }
            foreach ($invalid in 'missing','mixed','local','plain','selector','port','image','secret') {
                $badPlan=$external | ConvertTo-Json -Depth 12 | ConvertFrom-Json -AsHashtable
                $foundation=$badPlan.runtime.foundations
                switch ($invalid) {
                    'missing' { $foundation.Remove('keycloak') }
                    'mixed' { $badPlan.runtime.authMode='Supabase' }
                    'local' { $foundation.supabase.namespace='offline' }
                    'plain' { $foundation.keycloak.issuer='http://sso.example.org/realms/team' }
                    'selector' { $foundation.supabase.database.app='*' }
                    'port' { $foundation.supabase.api.targetPort=0 }
                    'image' { $badPlan.runtime.images.postgrest=$references.postgrest }
                    'secret' { $foundation.supabase.password='forbidden' }
                }
                $badPlan | ConvertTo-Json -Depth 12 | Set-Content $file
                Assert-Rejected { dotnet $compiler plan $file }
            }
            Write-Output 'PASS external Supabase and optional Keycloak, cross-namespace isolation, invalid dependency rejection'
            $bound.runtime.dns='10.43.0.11'
            $bound | ConvertTo-Json -Depth 8 | Set-Content $file
            $changed=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
            if ($delivery.planSha256 -ceq $changed.planSha256) { throw 'Unbound cluster DNS' }
            foreach ($bad in @(@{dns='127.0.0.1'},@{clusterDomain='svc;'},@{origin='https://user@mcp.example.org'},
                    @{authMode='auto'},@{authMode='Supabase'},@{privateKey='forbidden'},@{entryIp='10.43.0.11'},@{signingModulus='bad'})) {
                $copy=$bound.Clone()
                $copy.runtime=$bound.runtime.Clone()
                foreach ($key in $bad.Keys) { $copy.runtime[$key]=$bad[$key] }
                $copy | ConvertTo-Json -Depth 8 | Set-Content $file
                Assert-Rejected { dotnet $compiler plan $file }
            }
            $references.generic=$references.docs
            $bound | ConvertTo-Json -Depth 8 | Set-Content $file
            Assert-Rejected { dotnet $compiler plan $file }
            Write-Output 'PASS independent release batches, DNS, image locks and drift rejection'
        }
        $client=Get-Content "$directory/workbuddy.json" -Raw | ConvertFrom-Json
        $contracts=Get-Content "$directory/contracts.json" -Raw | ConvertFrom-Json -AsHashtable
        $tool='orchid__check_stock'
        if ($contracts.Count -ne (7+[int]$active) -or $contracts.Contains($tool) -ne $active -or
            ($client.tools -contains $tool) -ne $active -or ($client.retryOnSession404 -contains $tool) -ne $active -or
            ($client.scopes -contains 'orchid.check') -ne $active) { throw "Incorrect service policy r$revision" }
        $sdk=@{}
        if ($active) { $sdk.orchid=$pins['orchid.json'] }
        $manifest=Get-Sha "$directory/manifest.json"
        @{directory=$directory;manifest=$manifest;epoch=$revision;environment='offline';sdk=$sdk} |
            ConvertTo-Json | Set-Content "$work/archive.json"
        $rendered=dotnet $compiler implementation "$work/archive.json" | ConvertFrom-Json -Depth 80
        if ($rendered.state.revision -ne $revision -or $rendered.state.active -cne $plan.record.policySha256 -or
            [bool]$rendered.state.services.orchid -ne $active) { throw "Incorrect rendered workload r$revision" }
        if ($revision -eq 3) {
            if ($plan.changes.removed.Count -ne 1 -or $plan.changes.removed[0] -cne $tool -or
                $plan.retired.Count -ne 1 -or $plan.retired[0].path -cne '/internal/orchid-audit/check_stock' -or
                !(Select-String -LiteralPath "$directory/after-drain.sql" -SimpleMatch "service='orchid' and tool='check_stock'")) {
                throw 'Incomplete withdrawal'
            }
            $request.previous=$first
            $request | ConvertTo-Json -Depth 5 | Set-Content "$work/request.json"
            Assert-Rejected { dotnet $compiler plan "$work/request.json" }
        }
        $previous=@{directory=$directory;manifestSha256=$manifest}
        if ($revision -eq 1) { $first=$previous }
    }
    Write-Output 'PASS registered service addition and removal, rendered workloads, desktop policy and audit retirement'
    # Re-sealing a withdrawn scope in the desktop policy cannot restore it.
    $stale="$work/stale"
    Copy-Item -LiteralPath "$work/newService/r3" -Destination $stale -Recurse
    $client.scopes+='orchid.check'
    $client | ConvertTo-Json -Depth 8 | Set-Content "$stale/workbuddy.json"
    $index=Get-Content "$stale/manifest.json" -Raw | ConvertFrom-Json -AsHashtable
    $index.sha256['workbuddy.json']=Get-Sha "$stale/workbuddy.json"
    $index | ConvertTo-Json -Depth 8 | Set-Content "$stale/manifest.json"
    Assert-Rejected { dotnet $compiler verify-bundle $stale (Get-Sha "$stale/manifest.json") }
    Add-Content "$inputs/orchid.json" ' '
    Invoke-Candidate drift -Reject
    $pins['orchid.json']=Get-Sha "$inputs/orchid.json"
    $reg.registration.contracts+=$reg.registration.contracts[0]
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate duplicate -Reject

    $catalog="$work/newService/r2/generic.json"
    Assert-Rejected { dotnet $hostDll --verify-projection $catalog (Get-Sha $catalog) }
    $files=@{}
    foreach ($item in Get-ChildItem samples/InventoryMcp/Generated/*.cs) {
        Copy-Item -LiteralPath $item.FullName -Destination $projection
        $files[$item.Name]=Get-Sha $item.FullName
    }
    @{releaseId=$reg.registration.data.profile.releaseId;catalogSha256=(Get-Sha $catalog);files=$files} |
        ConvertTo-Json | Set-Content "$projection/projection.json"
    $argsMap=@{Source=$projection;Catalog=$catalog;ApprovedSha256=(Get-Sha "$projection/projection.json")}
    $publish='./tools/GenericMcp.Generator/Publish-Projection.ps1'
    & $publish @argsMap -Destination "$work/out"
    if (!(Test-Path "$work/out/GenericMcp.Host.dll")) { throw 'Missing host' }
    # A valid digest is insufficient when the generated source describes a different projection.
    $bad="$work/narrow.json"
    $profile=Get-Content $catalog -Raw | ConvertFrom-Json -AsHashtable
    $profile.tables.stock_items.columns=@('id','sku')
    $profile | ConvertTo-Json -Depth 20 | Set-Content $bad
    $original=Get-Content "$projection/projection.json" -Raw
    $wrong=$original | ConvertFrom-Json -AsHashtable
    $wrong.catalogSha256=Get-Sha $bad
    $wrong | ConvertTo-Json | Set-Content "$projection/projection.json"
    $badSha=Get-Sha "$projection/projection.json"
    Assert-Rejected { & $publish -Source $projection -Catalog $bad -ApprovedSha256 $badSha -Destination "$work/narrow" }
    if (Test-Path "$work/narrow") { throw 'Rejected projection was published' }
    [IO.File]::WriteAllText("$projection/projection.json",$original)
    Add-Content "$projection/StockItemsRow.cs" ' '
    Assert-Rejected { & $publish @argsMap -Destination "$work/tamper" }
    Set-Content "$projection/Unexpected.cs" ' '
    Assert-Rejected { & $publish @argsMap -Destination "$work/extra" }
    # Exercise the actual rendered archive, including the gateway and per-tool credentials.
    $lab=$box.CreateSubdirectory('lab').FullName
    $reg.registration=Get-Content catalog/business/services.json -Raw | ConvertFrom-Json -AsHashtable
    $reg.registration.contracts=@($reg.registration.contracts[0])
    $reg.registration.releases=@($reg.registration.releases[0])
    $reg.registration.data.resources=@($reg.registration.data.resources[0])
    $reg.registration.data.profile=Get-Content catalog/combined.example.json -Raw | ConvertFrom-Json -AsHashtable
    $reg.registration.data.profile.tables.Remove('stock_items')
    $reg.isolation=@{order='read-v1'}
    $reg.snapshots=@{}
    foreach ($id in 'discovery','generic','order') {
        Copy-Item -LiteralPath "$Evidence/$id.json" -Destination $lab
        $reg.snapshots["$id.json"]=Get-Sha "$lab/$id.json"
    }
    $inputs=$lab
    $images.Remove('orchid')
    $images['order']='sha256:'+('1'*64)
    $images | ConvertTo-Json | Set-Content $env:MCP_CATALOG_IMAGES
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate labBundle
    $archive="$work/labBundle/r1"
    $approved=Get-Sha "$archive/manifest.json"
    $refs=@{}
    foreach ($name in 'db','auth','kc','adapter','edge','postgrest','router','generic','order','delegation') {
        $refs[$name]="registry.example.invalid/lab/$name@sha256:"+('1'*64)
    }
    $refs | ConvertTo-Json | Set-Content "$lab/images.json"
    $runner='tests/GenericMcp.K3s.Runner/bin/Release/net10.0/GenericMcp.K3s.Runner.dll'
    foreach ($mode in 'm0','m1','m2','m3','m4') {
        $trace=dotnet $runner simulate $mode $lab $archive --approved $approved | ConvertFrom-Json
        if (!$trace.cleaned -or !$trace.offlineOnly -or $trace.profile -ne $mode -or $trace.planSha256 -cnotmatch '^[a-f0-9]{64}$') { throw "Bad simulation $mode" }
        Write-Output "PASS $mode rendered deployment simulation"
    }
    # The final M4 simulation and preflight use different disposable namespace names.
    # Use inert placeholders to test input binding only, without a cluster or kubeconfig.
    $resources=@{}
    foreach ($step in $trace.steps) {
        if ($step.action -in 'certificate','configuration','foundation','guard','fixture') {
            $resources["$($step.action)/$($step.target)"]=@{input=$step.sha256;objects=@(
                @{apiVersion='v1';kind='ConfigMap';metadata=@{name="placeholder-$($resources.Count)"}}
            )}
        }
    }
    $rsa=[Security.Cryptography.RSA]::Create(3072)
    try { $pub=$rsa.ExportParameters($false) } finally { $rsa.Dispose() }
    function ConvertTo-Base64Url([byte[]]$Bytes) {
        [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+','-').Replace('/','_')
    }
    $spec=@{profile='m4';archive=$approved;images=$refs;planSha256=$trace.planSha256
        server='https://test.invalid';configSha256='1'*64;resources=$resources
        dns='10.43.0.10';clusterDomain='cluster.local'
        publicJwks=@{keys=@(@{kid='lab-1';kty='RSA';n=(ConvertTo-Base64Url $pub.Modulus);e=(ConvertTo-Base64Url $pub.Exponent)})}}
    $path="$work/lab.json"
    $spec | ConvertTo-Json -Depth 15 | Set-Content $path
    $options=@('verify-lab','m4',$lab,$archive,'--approved',$approved,'--lab',$path,'--lab-sha256')
    $result=dotnet $runner @options (Get-Sha $path) | ConvertFrom-Json
    if (!$result.offlineOnly -or $result.planSha256 -cne $trace.planSha256) { throw 'Lab preflight mismatch' }
    $spec.planSha256='0'*64
    $spec | ConvertTo-Json -Depth 15 | Set-Content $path
    $PSNativeCommandUseErrorActionPreference=$false
    $errorText=dotnet $runner @options (Get-Sha $path) 2>&1
    if ($LASTEXITCODE -ne 1 -or "$errorText" -notmatch 'unapproved lab plan') { throw 'Plan drift check failed' }
    $PSNativeCommandUseErrorActionPreference=$true
    Write-Output 'PASS offline M4 lab preflight and plan drift rejection'
    Write-Output 'PASS empty, custom registration, pins, duplicate rejection, approved publish and tamper checks'
} finally {
    $env:MCP_CATALOG_IMAGES=$oldImages
    $env:MCP_CATALOG_OUTPUT=$oldEvidence
    Pop-Location
    if ($box.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $box.Name -like 'mcp-compile-*') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
