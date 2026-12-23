# PowerShell 7.4+. Run from repository root after publishing both services.
param([string]$Python='python',[switch]$Mrtr)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
if ($env:DOCKER_HOST -or (docker context show) -ne 'desktop-linux' -or $env:MCP_LAB -or $env:MCP_MRTR) {
    throw 'Use a fresh shell on local Docker Desktop without overrides.'
}
$d='desktop-linux'
$lab='mcp-p0-'+[Guid]::NewGuid().ToString('N').Substring(0,8)
$directory=(New-Item -ItemType Directory -Force artifacts/p0).FullName
$env:LAB_PYTHON=(Get-Command $Python).Source
$env:MCP_LAB=$lab
if ($Mrtr) {$env:MCP_MRTR='1'}
$node=$null
$network=$null
try {
    & $Python tests/p0/prepare.py
    @'
FROM rancher/k3s:v1.36.4-k3s1
COPY --chmod=755 k3s /bin/k3s
COPY k3s-airgap-images-amd64.tar.zst /var/lib/rancher/k3s/agent/images/
'@ | docker --context $d build -t "local/$lab" --network none -f - $directory
    docker --context $d run --rm --network none "local/$lab" --version
    $network=docker --context $d network create --internal $lab
    # Nested containerd needs privileged mode. No host ports, host directories or socket mounts.
    $node=docker --context $d run -d --privileged --name $lab --network $lab --network-alias lab --tmpfs /run --tmpfs /var/run "local/$lab" server --secrets-encryption --disable traefik,servicelb,metrics-server,local-storage --disable-helm-controller --snapshotter native --node-name mcp-lab --cluster-cidr 10.92.0.0/16 --service-cidr 10.93.0.0/16 --cluster-dns 10.93.0.10
    # The internal bridge has no default gateway. K3s uses the interface for node IP selection.
    docker --context $d exec $node ip route add default dev eth0
    for ($i=0; $i -lt 90; $i++) {
        $ready=docker --context $d exec $node sh -c 'if test -f /etc/rancher/k3s/k3s.yaml && kubectl get nodes 2>/dev/null | grep -q " Ready "; then echo ready; fi'
        if ($ready -eq 'ready') {break}
        Start-Sleep -Seconds 2
    }
    if ($ready -ne 'ready') {throw 'Lab node not ready'}
    docker --context $d exec $node k3s secrets-encrypt status
    docker --context $d image save -o "$directory/nginx.tar" nginx:1.30.9-alpine
    foreach($image in 'ai-gateway-controller','ai-gateway-extproc','gateway','envoy','nginx') {
        for ($attempt=1; $attempt -le 3; $attempt++) {
            try {
                docker --context $d cp "$directory/$image.tar" "${node}:/tmp/$image.tar"
                break
            } catch {
                if ($attempt -eq 3) {throw}
                Start-Sleep -Seconds 2
            }
        }
        docker --context $d exec $node ctr images import "/tmp/$image.tar"
    }
    & $Python tests/p0/cluster.py install
    node tests/phase2/run.mjs
    & $Python tests/p0/sentinels.py install
    & $Python tests/p0/sentinels.py restart
    & $Python tests/p0/sentinels.py verify
} finally {
    $env:MCP_MRTR=$null
    $env:MCP_LAB=$null
    $env:LAB_PYTHON=$null
    if ($node) {docker --context $d rm -fv $node}
    if ($network) {docker --context $d network rm $network}
    if ($node) {docker --context $d image rm "local/$lab"}
}
