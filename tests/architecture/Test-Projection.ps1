#requires -Version 7.4
param([string]$Evidence=$env:MCP_CATALOG_OUTPUT)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$box=[IO.Directory]::CreateTempSubdirectory('mcp-compile-')
$work=$box.FullName
$inputs=$box.CreateSubdirectory('inputs').FullName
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
function Assert-StartupLayout($Objects, [bool]$IsLab) {
    $deployments=@($Objects | Where-Object kind -eq Deployment)
    $docs=($deployments | Where-Object { $_.metadata.name -eq 'docs' }).spec
    $ready=$docs.template.spec.containers[0].readinessProbe
    if ($docs.replicas -ne 1 -or $docs.minReadySeconds -ne 5 -or $docs.strategy.type -cne 'RollingUpdate' -or
        $docs.strategy.rollingUpdate.maxUnavailable -ne 0 -or $docs.strategy.rollingUpdate.maxSurge -ne 1 -or
        $ready.initialDelaySeconds -ne 3 -or $ready.httpGet.path -cne '/docs/' -or $ready.httpGet.port -ne 8080) {
        throw 'Docs must keep the previous replica until the new homepage is available'
    }
    $delegation=($deployments | Where-Object { $_.metadata.name -eq 'delegation' }).spec.template.spec
    $hostContainer=$delegation.containers | Where-Object name -eq delegation
    $start=$hostContainer.startupProbe
    $ready=$hostContainer.readinessProbe
    if ($delegation.initContainers -or $hostContainer.livenessProbe -or
        $start.tcpSocket.port -ne 8081 -or $start.periodSeconds -ne 3 -or
        $start.timeoutSeconds -ne 2 -or $start.failureThreshold -ne 40 -or
        $ready.httpGet.path -cne '/healthz' -or $ready.httpGet.scheme -cne 'HTTPS' -or
        $ready.httpGet.port -ne 8081 -or $ready.initialDelaySeconds -ne 5 -or
        $ready.periodSeconds -ne 5 -or $ready.timeoutSeconds -ne 3 -or
        $ready.failureThreshold -ne 3 -or $ready.successThreshold -ne 1) {
        throw 'Delegation must separate local startup from dependency readiness'
    }
    $initializers=@($deployments | Where-Object { $_.spec.template.spec.initContainers })
    $generic=($deployments | Where-Object { $_.metadata.name -eq 'generic' }).spec.template.spec
    $rest=$generic.containers | Where-Object name -eq postgrest
    $mode=($generic.containers | Where-Object name -eq generic).env | Where-Object name -eq Supabase__UsePostgrestSidecar
    if (!$IsLab) {
        if ($initializers.Count -or $rest -or $mode.value -cne 'false') { throw 'External foundation owns PostgREST' }
        return
    }
    $wait=$generic.initContainers[0]
    $settings=@{}
    foreach ($e in $wait.env) { $settings[$e.name]=$e.value }
    $login=@($wait.env | Where-Object valueFrom)
    if (($initializers.metadata.name | Sort-Object) -join ',' -cne 'api,generic' -or
        $generic.initContainers.Count -ne 1 -or $wait.name -cne 'wait-db' -or $wait.image -cne $references.psql -or
        $wait.securityContext.runAsUser -ne 1654 -or $wait.securityContext.allowPrivilegeEscalation -ne $false -or
        $wait.securityContext.capabilities.drop -notcontains 'ALL' -or $wait.envFrom -or
        ($login.name -join ',') -cne 'PGUSER,PGPASSWORD' -or
        ($login.valueFrom.secretKeyRef.name -join ',') -cne 'rest-env,rest-env' -or
        ($login.valueFrom.secretKeyRef.key -join ',') -cne 'PGUSER,PGPASSWORD' -or
        $settings.PGHOST -cne 'db' -or $settings.PGPORT -ne '5432' -or $settings.PGDATABASE -cne 'postgres' -or
        $settings.PGSSLMODE -cne 'verify-full' -or $settings.PGSSLROOTCERT -cne '/db/ca.crt' -or
        $settings.PGCONNECT_TIMEOUT -ne '3' -or $wait.volumeMounts.Count -ne 1 -or
        !$wait.volumeMounts[0].readOnly -or $wait.volumeMounts[0].mountPath -cne '/db' -or
        $wait.command[2] -notmatch 'timeout -k 2 60' -or $wait.command[2] -notmatch 'SELECT 1' -or
        $wait.command[2] -notmatch 'sleep 1' -or $mode.value -cne 'true' -or
        ($rest.env | Where-Object name -eq PGRST_DB_URI).value -cne 'postgresql://db:5432/postgres?sslmode=verify-full&sslrootcert=/db/ca.crt' -or
        ($rest.env | Where-Object name -eq PGRST_ADMIN_SERVER_HOST).value -cne '127.0.0.1' -or
        ($rest.env | Where-Object name -eq PGRST_ADMIN_SERVER_PORT).value -cne '3001' -or
        ($Objects | Where-Object kind -eq Service).spec.ports.targetPort -contains 3001 -or
        ($deployments | Where-Object { $_.metadata.name -in 'db','api','kc','entry' -and $_.spec.strategy.type -ne 'Recreate' })) {
        throw 'Incorrect isolated PostgREST startup boundary'
    }
}
function Test-CatalogLedger($Before,$Next,$OldRequest,$NewRequest,$Mode) {
    # Only a clean checkout can exercise a bound release. Never override plan.dirty.
    if ($Next.dirty) { Write-Output "SKIP $Mode release approval requires a clean checkout"; return }
    $release='tools/GenericMcp.Release/bin/Release/net10.0/GenericMcp.Release.dll'
    $db="$work/$Mode-catalog.db"
    function Get-Snapshot($Proposal,$Source,$Epoch) {
        $path="$work/$Mode-$Epoch.json"
        @{directory=$Source.directory;manifest=(Get-Sha "$($Source.directory)/manifest.json");epoch=$Epoch
          environment='offline';sdk=@{};runtime=$Source.runtime;runtimeSha256=$Proposal.runtimeSha256} |
            ConvertTo-Json -Depth 30 | Set-Content $path
        $archive=dotnet $compiler implementation $path | ConvertFrom-Json -AsHashtable -Depth 90
        $objects=$archive.objects
        $map=$objects | Where-Object { $_.kind -eq 'ConfigMap' -and $_.metadata.name -eq 'catalog-live' }
        $map.metadata.uid='catalog-uid'
        $map.metadata.resourceVersion=[string]$Epoch
        foreach ($dep in $objects | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -in 'gateway','generic','delegation' }) {
            $n=$dep.metadata.name
            $dep.metadata.uid="$n-owner"
            $objects+=@{kind='ReplicaSet';metadata=@{namespace='offline';name="$n-set";uid="$n-rs"
                ownerReferences=@(@{kind='Deployment';controller=$true;uid="$n-owner"})}}
            foreach ($index in 1..$dep.spec.replicas) {
                $objects+=@{kind='Pod';metadata=@{namespace='offline';labels=@{app=$n};name="$n-$index";uid="$n-$index"
                    ownerReferences=@(@{kind='ReplicaSet';controller=$true;uid="$n-rs"})}
                    spec=$dep.spec.template.spec;status=@{phase='Running';conditions=@(@{type='Ready';status='True'})
                        containerStatuses=@(foreach ($c in $dep.spec.template.spec.containers) {
                            @{name=$c.name;imageID=$c.image;ready=$true;restartCount=0;state=@{running=@{startedAt='fixture'}}}
                        })}}
            }
        }
        $archive.objects=$objects
        return $archive
    }
    function Send-Observation($Body,$Archive) {
        $Body.observed=$Archive.state
        $Body.objects=$Archive.objects
        $Body | ConvertTo-Json -Depth 98 -Compress | dotnet $release $db | ConvertFrom-Json -AsHashtable -Depth 98
    }
    $old=Get-Snapshot $Before $OldRequest 1
    $new=Get-Snapshot $Next $NewRequest 2
    $null=Send-Observation @{action='initialize';approval='offline'} $old
    $proposal=Send-Observation @{action='platform';candidateObjects=$new.objects;candidate=@{
        candidate=$new.state;evidence=$Next.planSha256;delivery=$Next}} $old
    $start=Send-Observation @{action='begin';candidateObjects=$new.objects;plan=$proposal.plan;
        approvedId=$proposal.id;approval='offline'} $old
    if ($start.patch -or $start.catalogPatch.Count -ne 6 -or $start.catalogPatch[-1].path -ne '/data') {
        throw 'Data release modified a workload'
    }
    $proof=@{plan=$Next.planSha256;manifest=$old.state.manifest;epoch=1;receipt='4'*64}
    $step=@{action='reconcile';stage='prepared';id=$proposal.id;evidence=$proof}
    $staged=@{state=$old.state;objects=$new.objects}
    Assert-Rejected { Send-Observation $step $staged }
    $catalog=$new.objects | Where-Object { $_.kind -eq 'ConfigMap' -and $_.metadata.name -eq 'catalog-live' }
    $catalog.data=$start.catalogPatch[-1].value
    if (!$catalog.data['previous-delegation.json'] -or !$catalog.data['previous-generic.json'] -or !$catalog.data['transition.json']) {
        throw 'Missing cold restart catalog'
    }
    $null=Send-Observation $step $staged
    $complete=@{action='reconcile';id=$proposal.id;receipt='9'*64}
    Assert-Rejected { Send-Observation $complete $new }
    $proof.manifest=$new.state.manifest
    $proof.epoch=2
    $step.stage='activated'
    $null=Send-Observation $step $new
    $receipt=Send-Observation $step $new
    if ($receipt.finalizePatch.Count -ne 6 -or $receipt.finalizePatch[3].value -ne '2' -or
        !$receipt.finalizePatch[4].value['transition.json'] -or $receipt.finalizePatch[5].value['transition.json']) {
        throw 'Missing catalog cleanup CAS'
    }
    $step.stage='confirmed'
    Assert-Rejected { Send-Observation $step $new }
    $catalog.data=$receipt.finalizePatch[-1].value
    $catalog.metadata.resourceVersion='3'
    $proof.pods=@{}
    $proof.builds=$proof.pushes=$proof.rollouts=0
    $replicas=@($new.objects | Where-Object kind -eq Pod)
    foreach ($pod in $replicas) {
        $proof.pods[$pod.metadata.uid]=@{policy=$Next.record.policySha256;projection=$Next.record.genericSha256;revision=$Next.record.revision}
    }
    $replicas[0].status.containerStatuses[0].restartCount=1
    Assert-Rejected { Send-Observation $step $new }
    $replicas[0].status.containerStatuses[0].restartCount=0
    $proof.pushes=1
    Assert-Rejected { Send-Observation $step $new }
    $proof.pushes=0
    $null=Send-Observation $step $new
    $null=Send-Observation $complete $new
    $again=Send-Observation $complete $new
    if ($again.status -ne 'active') { throw 'Lost activation receipt' }
    Write-Output "PASS $Mode catalog-only patch, restart detection, replica confirmation and idempotent receipt"
}
function Test-IndependentRelease($Plan, $Runtime, $Directory, $Pins, $Mode) {
    $release='tools/GenericMcp.Release/bin/Release/net10.0/GenericMcp.Release.dll'
    $db="$work/$Mode.db"
    $archive="$work/$Mode.json"
    $request=@{directory=$Directory;manifest=(Get-Sha "$Directory/manifest.json");epoch=2;environment='offline'
        sdk=@{orchid=$Pins['orchid.json'];iris=$Pins['iris.json']};runtime=$Runtime;runtimeSha256=$Plan.runtimeSha256}
    $request | ConvertTo-Json -Depth 20 | Set-Content $archive
    $baseline=dotnet $compiler implementation $archive | ConvertFrom-Json -AsHashtable -Depth 90
    $state=$baseline.state
    $managed=$baseline.objects
    $target=$managed | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -eq 'orchid' }
    $app=$target.spec.template.spec.containers | Where-Object name -eq orchid
    $original=$app.image
    if ($state.runtime.sha256 -cne $Plan.runtimeSha256 -or $original -cne $Runtime.images.orchid -or
        $state.runtime.serviceDomain -cne 'offline.svc.cluster.local') { throw 'Unbound release archive' }
    $target.metadata.uid='test-uid'
    $target.metadata.resourceVersion='101'
    $target.spec.template.spec.dnsPolicy='ClusterFirst'
    $target.spec.progressDeadlineSeconds=600
    $app.imagePullPolicy='IfNotPresent'
    function Invoke-Journal($Command) {
        $Command.observed=$state
        $Command.objects=$managed
        $Command | ConvertTo-Json -Depth 95 -Compress | dotnet $release $db | ConvertFrom-Json -AsHashtable -Depth 95
    }
    # Desired resources alone cannot prove that a release has finished.
    Assert-Rejected { Invoke-Journal @{action='initialize';approval='approved-baseline'} }
    $pods=@{}
    foreach ($deployment in $managed | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -in 'iris','orchid' }) {
        $name=$deployment.metadata.name
        $deployment.metadata.uid="$name-owner"
        $deployment.metadata.resourceVersion='101'
        $deployment.metadata.generation=1
        $deployment.status=@{observedGeneration=1;replicas=1;updatedReplicas=1;readyReplicas=1;availableReplicas=1}
        $pods[$name]=@{apiVersion='v1';kind='Pod';metadata=@{namespace='offline';name="$name-1";labels=@{app=$name}}
            spec=($deployment.spec.template.spec | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable)
            status=@{phase='Running';conditions=@(@{type='Ready';status='True'})}}
        $pods[$name].metadata.uid="$name-pod"
        $pods[$name].metadata.ownerReferences=@(@{kind='ReplicaSet';controller=$true;uid="$name-rs"})
        $managed+=@{kind='ReplicaSet';metadata=@{namespace='offline';name="$name-set";uid="$name-rs"
            ownerReferences=@(@{kind='Deployment';controller=$true;uid="$name-owner"})}}
        $pods[$name].status.containerStatuses=@(foreach ($c in $pods[$name].spec.containers) {
            @{name=$c.name;imageID=$c.image;ready=$true;restartCount=0;state=@{running=@{startedAt='2026-01-01T00:00:00Z'}}}
        })
        $managed+=$pods[$name]
    }
    $null=Invoke-Journal @{action='initialize';approval='approved-baseline'}
    $candidate=@{service='orchid';image=('registry.example.org/team/orchid@sha256:'+('7'*64))
        commit='a'*40;version='v2';evidence='b'*64}
    foreach ($bad in @(@{service='generic'},@{image=$Runtime.images.docs},@{rights='f'*64})) {
        $invalid=$candidate.Clone()
        foreach ($key in $bad.Keys) { $invalid[$key]=$bad[$key] }
        Assert-Rejected { Invoke-Journal @{action='propose';candidate=$invalid} }
    }
    $gateway=$managed | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -eq 'gateway' }
    $prior=$gateway.spec.template.spec.containers[0].image
    $gateway.spec.template.spec.containers[0].image=$Runtime.images.docs
    Assert-Rejected { Invoke-Journal @{action='propose';candidate=$candidate} }
    $gateway.spec.template.spec.containers[0].image=$prior
    $target.metadata.namespace='other'
    Assert-Rejected { Invoke-Journal @{action='propose';candidate=$candidate} }
    $target.metadata.namespace='offline'
    foreach ($rollback in $false,$true) {
        if ($rollback) { $candidate.rollback=1; $candidate.image=$original; $candidate.version='v1' }
        $proposal=Invoke-Journal @{action='propose';candidate=$candidate}
        $change=Invoke-Journal @{action='begin';plan=$proposal.plan;deployment=$target;approvedId=$proposal.id;approval='approved'}
        $patch=$change.patch
        if (($patch.op -join ',') -cne 'test,test,test,test,test,test,replace' -or
            ($patch.path -join ',') -cne ('/metadata/namespace,/metadata/name,/metadata/uid,/metadata/resourceVersion,'+
                '/spec/template/spec/containers/0/name,/spec/template/spec/containers/0/image,/spec/template/spec/containers/0/image') -or
            $patch[-1].value -cne $candidate.image -or $patch[-2].value -cne $app.image -or
            $change.after.platform -cne $state.platform) { throw 'Release escaped its business container' }
        $app.image=$patch[-1].value
        $state=$change.after
        $target.metadata.generation++
        $target.metadata.resourceVersion=[string](100+$target.metadata.generation)
        $check=@{action='reconcile';id=$proposal.id;receipt='c'*64}
        Assert-Rejected { Invoke-Journal $check }
        $target.status.observedGeneration=$target.metadata.generation
        Assert-Rejected { Invoke-Journal $check }
        $pods.orchid.spec.containers[0].image=$candidate.image
        Assert-Rejected { Invoke-Journal $check }
        $pods.orchid.status.containerStatuses[0].imageID=$candidate.image
        $pods.orchid.status.conditions[0].status='False'
        Assert-Rejected { Invoke-Journal $check }
        $pods.orchid.status.conditions[0].status='True'
        $oldPod=$pods.orchid.Clone()
        $oldPod.metadata=@{namespace='offline';name='draining';labels=@{app='orchid'};deletionTimestamp='pending'}
        $managed+=$oldPod
        Assert-Rejected { Invoke-Journal $check }
        $managed=$managed[0..($managed.Count-2)]
        $receipt=Invoke-Journal $check
        $null=Invoke-Journal $check
        Assert-Rejected { Invoke-Journal @{action='reconcile';id=$proposal.id;receipt='d'*64} }
        $state | ConvertTo-Json -Depth 40 | Set-Content "$work/approved.json"
        $replay=dotnet $compiler implementation $archive "$work/approved.json" | ConvertFrom-Json -Depth 90
        if ($receipt.status -cne 'active' -or $replay.state.services.orchid.image -cne $candidate.image -or
            $replay.state.services.iris.image -cne $Runtime.images.iris) {
            throw 'Release replay mismatch'
        }
    }
    $other=$managed | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -eq 'iris' }
    function Set-ObservedImage($Deployment,$Image) {
        $name=$Deployment.metadata.name
        $Deployment.metadata.generation++
        $Deployment.metadata.resourceVersion=[string](100+$Deployment.metadata.generation)
        $Deployment.status.observedGeneration=$Deployment.metadata.generation
        $Deployment.spec.template.spec.containers[0].image=$Image
        $state.services[$name].image=$Image
        $pods[$name].spec.containers[0].image=$Image
        $pods[$name].status.containerStatuses[0].imageID=$Image
    }
    function Start-Reviewed($Proposal,$Deployment) {
        Invoke-Journal @{action='begin';plan=$Proposal.plan;deployment=$Deployment;approvedId=$Proposal.id;approval='fixture'}
    }
    $candidate.Remove('rollback')
    $candidate.image='registry.example.org/team/orchid@sha256:'+('8'*64)
    $peer=$candidate.Clone()
    $peer.service='iris'
    $peer.image='registry.example.org/team/iris@sha256:'+('9'*64)
    $a=Invoke-Journal @{action='propose';candidate=$candidate}
    $b=Invoke-Journal @{action='propose';candidate=$peer}
    $target.metadata.resourceVersion='stale'
    Assert-Rejected { Start-Reviewed $a $target }
    $target.metadata.resourceVersion='103'
    $null=Start-Reviewed $a $target
    Assert-Rejected { Invoke-Journal @{action='propose';candidate=$candidate} }
    $null=Start-Reviewed $b $other
    if ((Invoke-Journal @{action='status'}).open.Count -ne 2) { throw 'Missing unit reservation' }
    Set-ObservedImage $other $peer.image
    $null=Invoke-Journal @{action='reconcile';id=$b.id;receipt='3'*64}
    Set-ObservedImage $target $candidate.image
    $null=Invoke-Journal @{action='reconcile';id=$a.id;receipt='4'*64}
    $head=Invoke-Journal @{action='status'}
    if ($head.open.Count -or $head.confirmed.services.iris.image -cne $peer.image -or
        $head.confirmed.services.orchid.image -cne $candidate.image) { throw 'Stale peer state overwritten' }
    $failed=$candidate.Clone()
    $failed.image='registry.example.org/team/orchid@sha256:'+('6'*64)
    $c=Invoke-Journal @{action='propose';candidate=$failed}
    $null=Start-Reviewed $c $target
    Set-ObservedImage $target $failed.image
    $pods.orchid.status.conditions[0].status='False'
    $restore=@{action='reconcile';stage='recover';id=$c.id;evidence='5'*64}
    $repair=Invoke-Journal $restore
    $restore.approvedId=$repair.id
    $restore.approval='restore-approval'
    $recovery=Invoke-Journal $restore
    if ($recovery.patch.Count -ne 7 -or $recovery.patch[-1].value -cne $candidate.image) { throw 'Unexpected restore' }
    Set-ObservedImage $target $candidate.image
    $pods.orchid.status.conditions[0].status='True'
    $null=Invoke-Journal @{action='reconcile';stage='restored';id=$c.id;receipt='6'*64
        evidence=@{id=$c.id;approval='restore';fence='4'*64;receipt='6'*64}}
    $d=Invoke-Journal @{action='propose';candidate=$failed}
    $null=Start-Reviewed $d $target
    $cancel=@{action='reconcile';stage='cancelled';id=$d.id;receipt='7'*64
        evidence=@{id=$d.id;approval='cancel';fence='5'*64;receipt='7'*64}}
    Assert-Rejected { Invoke-Journal $cancel }
    $target.metadata.resourceVersion='110'
    $null=Invoke-Journal $cancel
    $null=Invoke-Journal $cancel
    $cancel.evidence.approval='conflict'
    Assert-Rejected { Invoke-Journal $cancel }
    if ((Invoke-Journal @{action='status'}).open.Count) { throw 'Unreleased reservation' }

    # Peer finishes between proposal and approval, without advancing the journal sequence.
    $peer.image='registry.example.org/team/iris@sha256:'+('5'*64)
    $first=Invoke-Journal @{action='propose';candidate=$peer}
    $null=Start-Reviewed $first $other
    $next=Invoke-Journal @{action='propose';candidate=$failed}
    Set-ObservedImage $other $peer.image
    $null=Invoke-Journal @{action='reconcile';id=$first.id;receipt='a'*64}
    $reviewed=Start-Reviewed $next $target
    if ($reviewed.after.services.iris.image -cne $peer.image) { throw 'Approval lost the completed peer' }
    Set-ObservedImage $target $failed.image
    $target.metadata.resourceVersion='111'
    $null=Invoke-Journal @{action='reconcile';id=$next.id;receipt='b'*64}
    Write-Output "PASS $Mode peer completion between proposal and approval"
    Write-Output "PASS $Mode independent concurrent releases, stale approval, fenced cancellation and recovery"
    $request.runtimeSha256='0'*64
    $request | ConvertTo-Json -Depth 20 | Set-Content $archive
    Assert-Rejected { dotnet $compiler implementation $archive }
    Write-Output "PASS $Mode bound image promotion, rollback, replay and platform drift rejection"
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
    (Get-Content "$inputs/orchid.json" -Raw).Replace('orchid','iris') | Set-Content "$inputs/iris.json"
    $pins['iris.json']=Get-Sha "$inputs/iris.json"
    $reg.isolation=@{orchid='read-v1';iris='read-v1'}
    $reg.registration=(Get-Content catalog/business/inventory-only.json -Raw).Replace('"inventory"','"orchid"').Replace('"inventory.check"','"orchid.check"') | ConvertFrom-Json -AsHashtable
    $second=($reg.registration.contracts[0] | ConvertTo-Json -Depth 10).Replace('orchid','iris') | ConvertFrom-Json -AsHashtable
    $reg.registration.contracts+=$second
    $reg.registration.releases[1].services+='iris'
    $reg.registration.data.profile=Get-Content catalog/stock-items.example.json -Raw | ConvertFrom-Json -AsHashtable
    $reg.registration.data.profile.tables.stock_items.shape.nested = @{
        orchid__check_stock=@('id','available')
        iris__check_stock=@('id','available')
    }
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    $images=@{}
    foreach ($key in 'generic','gateway','delegation','postgrest','psql','edge','orchid','iris') {
        $images[$key]='sha256:'+('1'*64)
    }
    $env:MCP_CATALOG_IMAGES="$work/locks.json"
    $env:MCP_CATALOG_OUTPUT=$inputs
    $images | ConvertTo-Json | Set-Content $env:MCP_CATALOG_IMAGES
    # Start with no future service names, scopes, keys or contracts. Admit a new
    # registration against this archived predecessor, not a preassigned route slot.
    $none=Get-Content $registry -Raw | ConvertFrom-Json -AsHashtable -Depth 40
    $none.registration.contracts=@()
    $none.registration.releases=@(@{revision=1;services=@()})
    $none.registration.data.profile.tables.stock_items.shape.nested=@{}
    $none.isolation=@{}
    $none.snapshots.Remove('iris.json')
    $none.snapshots.Remove('orchid.json')
    $none | ConvertTo-Json -Depth 40 | Set-Content $registry
    Invoke-Candidate noPeers
    Copy-Item $registry "$work/noPeers.json"
    $join=$reg | ConvertTo-Json -Depth 40 | ConvertFrom-Json -AsHashtable -Depth 40
    $join.registration.releases=@(@{revision=2;services=@('iris','orchid')})
    $join | ConvertTo-Json -Depth 40 | Set-Content $registry
    Invoke-Candidate join
    Copy-Item $registry "$work/join.json"
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    # Compare two isolated data projections with identical service and image inputs.
    # Only the offline registration and its SDK evidence change, never a generated assembly.
    $drift = Get-Content $registry -Raw | ConvertFrom-Json -AsHashtable -Depth 40
    $drift.registration.data.profile.tables.stock_items.shape.nested.orchid__check_stock = @('id')
    $drift | ConvertTo-Json -Depth 40 | Set-Content $registry
    Invoke-Candidate missingConsumedField -Reject
    $drift.registration.data.profile.tables.stock_items.shape.nested.orchid__check_stock = @('id','available','sku')
    $drift | ConvertTo-Json -Depth 40 | Set-Content $registry
    Invoke-Candidate extraConsumedField -Reject
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Write-Output 'PASS S2 SDK projection rejects missing and unconsumed fields'
    $narrow = Get-Content $registry -Raw | ConvertFrom-Json -AsHashtable -Depth 40
    $narrow.registration.data.profile.tables.stock_items.columns = @('id','available')
    $shape = $narrow.registration.data.profile.tables.stock_items.shape
    $shape.types.Remove('sku')
    $shape.filters = @('id','available')
    $shape.export = @('id','available')
    $narrow.registration.data.resources[0].Remove('snapshot')
    $narrow.snapshots.Remove('stock.json')
    $narrow.registration.releases=@(@{revision=4;services=@()})
    $narrow | ConvertTo-Json -Depth 40 | Set-Content $registry
    Copy-Item $registry "$work/narrow.json"
    Invoke-Candidate limitedFields
    $reg | ConvertTo-Json -Depth 25 | Set-Content $registry
    Invoke-Candidate newService
    $limited = "$work/limitedFields/r4"
    $expanded = "$work/newService/r1"
    if ((Get-Sha "$limited/generic.json") -ceq (Get-Sha "$expanded/generic.json") -or
        (Get-Sha "$limited/contracts.json") -ceq (Get-Sha "$expanded/contracts.json") -or
        (Get-Sha "$limited/route.yaml") -cne (Get-Sha "$expanded/route.yaml") -or
        (Get-Sha "$work/empty/r1/route.yaml") -cne (Get-Sha "$expanded/route.yaml") -or
        !(Select-String -LiteralPath "$expanded/route.yaml" -SimpleMatch "__PUBLIC_JWKS__")) {
        throw 'Unexpected projection, SDK contract or gateway route delta'
    }
    $directNames = @((Get-Content "$expanded/delegation.json" -Raw | ConvertFrom-Json).direct.tool)
    $visibleNames = @((Get-Content "$expanded/contracts.json" -Raw | ConvertFrom-Json -AsHashtable).Keys)
    if ($directNames.Count -ne 7 -or (Compare-Object $directNames $visibleNames -CaseSensitive)) {
        throw 'Delegated capabilities and contract names disagree'
    }
    Write-Output 'PASS S0/S4 offline data-only candidates: signed generic allowlist preserves routes across table and field changes'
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
        if (Select-String -LiteralPath "$directory/generic.yaml" -Quiet -Pattern 'PGRST_ADMIN_SERVER_|initContainers:|wait-db') {
            throw 'Lab-only startup settings must not change the shared catalog candidate'
        }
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
        Assert-StartupLayout $steps.resources.items $true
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
        $labRoute=$steps[-1].resources.items[0].spec
        if ($labRoute.hostnames.Count -ne 1 -or $labRoute.hostnames[0] -cne ([uri]$bound.runtime.origin).Host -or
            $labRoute.rules.Count -ne 1 -or $labRoute.rules[0].matches.Count -ne 1 -or
            $labRoute.rules[0].matches[0].path.type -cne 'PathPrefix' -or
            $labRoute.rules[0].matches[0].path.value -cne '/' -or
            $labRoute.rules[0].backendRefs[0].name -cne 'entry') { throw 'Lab host must reject unknown paths at Entry' }
        $budget=@($steps[1].resources.items | Where-Object kind -eq PodDisruptionBudget)
        $gateway=$steps.resources.items | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -eq 'gateway' }
        $hostProbe=$pods.gateway.containers | Where-Object name -eq gateway
        $proxyProbe=$pods.gateway.containers | Where-Object name -eq edge
        if ($budget.Count -ne 1 -or $budget[0].apiVersion -cne 'policy/v1' -or
            $budget[0].spec.selector.matchLabels.app -cne 'gateway' -or $budget[0].spec.maxUnavailable -ne 1 -or
            $gateway.spec.replicas -ne 2 -or $gateway.spec.strategy.rollingUpdate.maxUnavailable -ne 0 -or
            $gateway.spec.strategy.rollingUpdate.maxSurge -ne 1 -or $pods.gateway.terminationGracePeriodSeconds -ne 50 -or
            $pods.gateway.topologySpreadConstraints[0].topologyKey -cne 'kubernetes.io/hostname' -or
            $hostProbe.livenessProbe.httpGet.port -ne 8097 -or $hostProbe.startupProbe.httpGet.path -cne '/live' -or
            $proxyProbe.readinessProbe.httpGet.port -ne 8099 -or $proxyProbe.livenessProbe.httpGet.port -ne 8098 -or
            $hostProbe.lifecycle.preStop.sleep.seconds -ne 8 -or $proxyProbe.lifecycle.preStop.sleep.seconds -ne 40) {
            throw 'Gateway replica, disruption budget, probe or drain mismatch'
        }
        $config=$steps[1].resources.items | Where-Object {$_.metadata.name -like 'gateway-edge-*'}
        if ($config.data.'nginx.conf' -notmatch 'resolver 10\.43\.0\.10 valid=10s' -or
            $config.data.'nginx.conf' -notmatch 'proxy_connect_timeout 3s;' -or
            $config.data.'nginx.conf' -notmatch 'proxy_next_upstream off;' -or
            $config.data.'locations.conf' -notmatch 'location = /mcp \{ proxy_pass http://127\.0\.0\.1:1975;' -or
            $config.data.'locations.conf' -match 'orchid|iris') {
            throw 'Incomplete DNS configuration'
        }
        if ($active) {
            $entry=$steps[0].resources.items | Where-Object {$_.metadata.name -eq 'entry'}
            $issuerPeers=$entry.spec.ingress | Where-Object {$_.ports.port -contains 8443}
            $keyPeers=$entry.spec.ingress | Where-Object {$_.ports.port -contains 8445}
            if (($issuerPeers.from.podSelector.matchLabels.app -join ',') -ne 'delegation' -or
                ($keyPeers.from.podSelector.matchLabels.app | Sort-Object) -join ',' -ne 'iris,orchid' -or
                $pods.orchid.initContainers -or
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
            Assert-StartupLayout $objects $true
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
                # The platform must stand alone before the first business registration.
                $baseOnly=$external | ConvertTo-Json -Depth 12 | ConvertFrom-Json -AsHashtable
                $baseOnly.directory=$first.directory
                $baseOnly.previous=$null
                $baseOnly.revision=1
                foreach ($key in 'iris','orchid') { $baseOnly.runtime.images.Remove($key) }
                $baseOnly | ConvertTo-Json -Depth 12 | Set-Content $file
                $emptyPlan=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                if (($emptyPlan.runtime.batches.name -join ',') -cne 'network,prerequisites,internal-entry,platform,maintenance,public-entry' -or
                    $emptyPlan.runtime.batches.resources.items.metadata.name -contains 'workload-identity') {
                    throw 'Shared platform requires a business workload'
                }
                $unregistered=$baseOnly.Clone()
                $unregistered.directory="$work/noPeers/r1"
                $unregistered.registry="$work/noPeers.json"
                $unregistered.registrySha256=Get-Sha $unregistered.registry
                $unregistered | ConvertTo-Json -Depth 12 | Set-Content $file
                $noPeers=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                if (($noPeers.runtime | ConvertTo-Json -Depth 80) -match 'iris|orchid') { throw 'Unexpected reserved backend' }
                $joining=$external.Clone()
                $joining.directory="$work/join/r2"
                $joining.registry="$work/join.json"
                $joining.registrySha256=Get-Sha $joining.registry
                $joining.previous=@{directory=$unregistered.directory;manifestSha256=(Get-Sha "$($unregistered.directory)/manifest.json")}
                $joining | ConvertTo-Json -Depth 12 | Set-Content $file
                $newPeers=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                $platformBefore=($noPeers.runtime.batches | Where-Object name -eq platform).resources.items
                $platformAfter=($newPeers.runtime.batches | Where-Object name -eq platform).resources.items
                if (($newPeers.inPlace.added -join ',') -cne 'iris,orchid' -or
                    ($platformBefore | ConvertTo-Json -Depth 80 -Compress) -cne ($platformAfter | ConvertTo-Json -Depth 80 -Compress)) {
                    throw 'New registry requires platform rollout'
                }
                Write-Output 'PASS S4 new business names absent from original registry, zero platform changes'
                $hot=$baseOnly.Clone()
                $hot.directory=$limited
                $hot.revision=4
                $hot.registry="$work/narrow.json"
                $hot.registrySha256=Get-Sha $hot.registry
                $hot.previous=@{directory=$baseOnly.directory;manifestSha256=(Get-Sha "$($baseOnly.directory)/manifest.json")}
                $hot | ConvertTo-Json -Depth 12 | Set-Content $file
                $changed=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                if ($changed.inPlace.map -cne 'catalog-live') { throw 'Missing live catalog plan' }
                Test-CatalogLedger $emptyPlan $changed $baseOnly $hot $(if ($enterprise) {'Keycloak'} else {'Supabase'})
                $before=$emptyPlan.runtime.batches.resources.items
                $after=$changed.runtime.batches.resources.items
                $live=@($after | Where-Object { $_.kind -eq 'ConfigMap' -and $_.metadata.name -eq 'catalog-live' })
                if ($live.Count -ne 1 -or $live[0].data.'generic.json' -cne (Get-Content "$limited/generic.json" -Raw) -or
                    $live[0].data.'delegation.json' -cne (Get-Content "$limited/delegation.json" -Raw)) {
                    throw 'Projected bytes differ from approved bytes'
                }
                foreach ($resources in @('Deployment','ConfigMap')) {
                    $old=@($before | Where-Object { $_.kind -eq $resources -and $_.metadata.name -ne 'catalog-live' })
                    $new=@($after | Where-Object { $_.kind -eq $resources -and $_.metadata.name -ne 'catalog-live' })
                    if (($old | ConvertTo-Json -Depth 80 -Compress) -cne ($new | ConvertTo-Json -Depth 80 -Compress)) {
                        throw "Data-only edit changes shared $resources"
                    }
                }
                Write-Output 'PASS S4 data-only reload changes only catalog-live, identical deployment templates'
                $external | ConvertTo-Json -Depth 12 | Set-Content $file
                $split=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                $objects=$split.runtime.batches.resources.items
                Assert-StartupLayout $objects $false
                $all=$objects | ConvertTo-Json -Depth 80
                if (($split.runtime.batches.name -join ',') -cne 'network,prerequisites,internal-entry,platform,business-iris,business-orchid,maintenance,public-entry' -or
                    !$split.runtime.preflight.requiredBeforeApply -or $split.planSha256 -eq $delivery.planSha256 -or
                    ($objects | Where-Object { $_.metadata.namespace -ne 'offline' -or $_.metadata.name -in 'api','db','kc' }) -or
                    $all -match 'PersistentVolumeClaim|hostAliases|rest-env|kc-env|auth-env|/postgrest@|/admin/realms') {
                    throw 'External release must own MCP resources only'
                }
                $batch=$split.runtime.batches | Where-Object name -eq business-orchid
                $shared=$split.runtime.batches | Where-Object name -eq platform
                $route=@($objects | Where-Object kind -eq HTTPRoute)
                $matches=$route[0].spec.rules.matches.path
                if ($batch.resources.items.Count -ne 1 -or $batch.resources.items[0].metadata.name -cne 'orchid' -or
                    ($shared.resources.items.metadata.name | Sort-Object) -join ',' -cne 'delegation,gateway,generic' -or
                    $route.Count -ne 1 -or $route[0].spec.rules.backendRefs.name -join ',' -cne 'entry' -or
                    ($matches | Where-Object type -eq PathPrefix).value -join ',' -cne '/console,/docs' -or
                    ($matches | Where-Object type -eq Exact).value -join ',' -cne '/,/mcp,/healthz,/.well-known/oauth-protected-resource/mcp,/link,/session') {
                    throw 'Expected one public MCP path and independent workload batches'
                }
                Test-IndependentRelease $split $runtime $directory $pins $(if ($enterprise) {'Keycloak'} else {'Supabase'})
                $actual=@{}
                foreach ($app in $objects | Where-Object kind -eq Deployment) { $actual[$app.metadata.name]=$app.spec.template.spec }
                # S0/S4: measure the current templates, do not infer online reload from equal image tags.
                $rolls = foreach ($prior in $emptyPlan.runtime.batches.resources.items | Where-Object kind -eq Deployment) {
                    $name = $prior.metadata.name
                    $next = @($objects | Where-Object { $_.kind -eq 'Deployment' -and $_.metadata.name -eq $name })
                    if ($next.Count -ne 1 -or
                        ($prior.spec.template.spec.containers.image -join ',') -cne ($next[0].spec.template.spec.containers.image -join ',')) {
                        throw "Existing workload missing or image changed during registration: $name"
                    }
                    $before = $prior.spec.template | ConvertTo-Json -Depth 80 -Compress
                    $after = $next[0].spec.template | ConvertTo-Json -Depth 80 -Compress
                    if ($before -cne $after) { $name }
                }
                if ($rolls -or ($split.inPlace.added -join ',') -cne 'iris,orchid' -or
                    ($split.inPlace.targets.PSObject.Properties.Name | Sort-Object) -join ',' -cne 'delegation,gateway,generic,iris,orchid' -or
                    ($actual.gateway.containers[0].env | Where-Object name -eq MCP_RUNTIME).value -cne 'gateway' -or
                    $actual.generic.volumes.secret.secretName -notcontains 'catalog-audit-verifiers' -or
                    $actual.delegation.volumes.secret.secretName -notcontains 'catalog-workload-verifiers' -or
                    ($shared | ConvertTo-Json -Depth 80) -match 'orchid-proof|iris-proof|ORCHID_WORKLOAD_KEY|IRIS_WORKLOAD_KEY') {
                    throw "Business admission changed a shared Pod template or failed to bind the new backend: $rolls"
                }
                Write-Output 'PASS S4 business admission changes zero shared templates and binds both new workloads'
                $retire=$baseOnly.Clone()
                $retire.directory="$work/newService/r3"
                $retire.revision=3
                $retire.previous=@{directory=$directory;manifestSha256=(Get-Sha "$directory/manifest.json")}
                $retire | ConvertTo-Json -Depth 12 | Set-Content $file
                $retired=dotnet $compiler plan $file | ConvertFrom-Json -Depth 80
                if (($retired.inPlace.removed -join ',') -cne 'iris,orchid' -or
                    ($retired.inPlace.targets | ConvertTo-Json -Depth 12) -cne ($changed.inPlace.targets | ConvertTo-Json -Depth 12)) {
                    throw 'Retirement changed shared templates'
                }
                $external | ConvertTo-Json -Depth 12 | Set-Content $file
                Write-Output 'PASS S4 withdrawal retains every shared template'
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
        if ($contracts.Count -ne (7+2*[int]$active) -or $contracts.Contains($tool) -ne $active -or
            ($client.tools -contains $tool) -ne $active -or ($client.retryOnSession404 -contains $tool) -ne $active -or
            ($client.scopes -contains 'orchid.check') -ne $active) { throw "Incorrect service policy r$revision" }
        $sdk=@{}
        if ($active) { $sdk=@{orchid=$pins['orchid.json'];iris=$pins['iris.json']} }
        $manifest=Get-Sha "$directory/manifest.json"
        @{directory=$directory;manifest=$manifest;epoch=$revision;environment='offline';sdk=$sdk} |
            ConvertTo-Json | Set-Content "$work/archive.json"
        $rendered=dotnet $compiler implementation "$work/archive.json" | ConvertFrom-Json -Depth 80
        if ($rendered.state.revision -ne $revision -or $rendered.state.active -cne $plan.record.policySha256 -or
            [bool]$rendered.state.services.orchid -ne $active) { throw "Incorrect rendered workload r$revision" }
        if ($revision -eq 3) {
            if (($plan.changes.removed | Sort-Object) -join ',' -cne "iris__check_stock,$tool" -or
                ($plan.retired.path | Sort-Object) -join ',' -cne '/internal/iris-audit/check_stock,/internal/orchid-audit/check_stock' -or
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
    $binary = Get-Sha $hostDll
    foreach ($file in "$limited/generic.json","$expanded/generic.json",$catalog,$empty) {
        dotnet $hostDll --verify-projection $file (Get-Sha $file)
    }
    if ((Get-Sha $hostDll) -cne $binary) { throw 'Dynamic verification changed the host' }
    Assert-Rejected { dotnet $hostDll --verify-projection $catalog ('0'*64) }
    $bad="$work/bad-shape.json"
    $profile=Get-Content $catalog -Raw | ConvertFrom-Json -AsHashtable
    $profile.tables.stock_items.shape.filters+='private_note'
    $profile | ConvertTo-Json -Depth 20 | Set-Content $bad
    Assert-Rejected { dotnet $hostDll --verify-projection $bad (Get-Sha $bad) }
    Write-Output 'PASS same host accepts empty and approved runtime catalogs, rejects drift and extra filters'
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
    $images.Remove('iris')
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
    $options=@('verify-lab','m4',$lab,$archive,'--approved',$approved,'--lab',$path,'--lab-sha256')
    $spec.planSha256='0'*64
    $spec | ConvertTo-Json -Depth 15 | Set-Content $path
    $PSNativeCommandUseErrorActionPreference=$false
    $errorText=dotnet $runner @options (Get-Sha $path) 2>&1
    if ($LASTEXITCODE -ne 1 -or "$errorText" -notmatch 'unapproved lab plan') { throw 'Plan drift check failed' }
    $PSNativeCommandUseErrorActionPreference=$true
    # Finish on a positive replay so callers see the approved plan's exit code.
    $spec.planSha256=$trace.planSha256
    $spec | ConvertTo-Json -Depth 15 | Set-Content $path
    $result=dotnet $runner @options (Get-Sha $path) | ConvertFrom-Json
    if (!$result.offlineOnly -or $result.planSha256 -cne $trace.planSha256) { throw 'Lab preflight mismatch' }
    Write-Output 'PASS offline M4 lab preflight and plan drift rejection'
    Write-Output 'PASS empty, custom registration, pins, duplicate rejection, runtime projection and tamper checks'
} finally {
    $env:MCP_CATALOG_IMAGES=$oldImages
    $env:MCP_CATALOG_OUTPUT=$oldEvidence
    Pop-Location
    if ($box.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $box.Name -like 'mcp-compile-*') {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}
