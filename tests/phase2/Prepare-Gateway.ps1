# Run from the repository root. These artifacts are never installed into Kubernetes.
param([switch]$CheckCharts)
$ErrorActionPreference = 'Stop'
$folder = New-Item -ItemType Directory -Force artifacts/phase2
$downloads = @(
    @{Name='aigw-linux-amd64'; Url='https://github.com/theagentrouter/agent-router/releases/download/v1.3.0/aigw-linux-amd64'; Hash='280b44c60dde886b34cf8350c0e364e4907669deabdf1c041352a1ee9f967fdd'}
    @{Name='envoy'; Url='https://github.com/envoyproxy/envoy/releases/download/v1.40.2/envoy-1.40.2-linux-x86_64'; Hash='1d64506e25c1844f146162ddb2ece7010fa4e784faddb40a079021491f1f03cc'}
)
if ($CheckCharts) {
    $release = 'https://github.com/theagentrouter/agent-router/releases/download/v1.3.0'
    $downloads += @(
        @{Name='ai-gateway-crds-helm-v1.3.0.tgz'; Url="$release/ai-gateway-crds-helm-v1.3.0.tgz"; Hash='e8d185bb732a179e6ba6e9e61cd9c5cae766d7ea828b7c330785ec3b113a5951'}
        @{Name='ai-gateway-helm-v1.3.0.tgz'; Url="$release/ai-gateway-helm-v1.3.0.tgz"; Hash='9d6eb13de016ca51b4dd924ee9802ea64c278ebf7354823f6ff6e9789aa061aa'}
    )
}
foreach ($item in $downloads) {
    $path = Join-Path $folder.FullName $item.Name
    if (!(Test-Path -LiteralPath $path)) {
        Invoke-WebRequest -Uri $item.Url -OutFile $path
    }
    if ((Get-FileHash -LiteralPath $path).Hash -ne $item.Hash) { throw "Unexpected SHA256 for $($item.Name)" }
    Write-Output "Verified $($item.Name)"
}
if ($CheckCharts) {
    $crds = helm template check-crds "$folder/ai-gateway-crds-helm-v1.3.0.tgz" --kube-version 1.36.7 --include-crds
    if ($LASTEXITCODE -or $crds -notcontains '  name: mcproutes.aigateway.envoyproxy.io' -or
        ($crds -match '^kind: CustomResourceDefinition$').Count -ne 6) { throw 'Review gateway CRDs' }
    $resources = helm template check-ar "$folder/ai-gateway-helm-v1.3.0.tgz" --kube-version 1.36.7
    if ($LASTEXITCODE -or $resources -notcontains 'kind: Deployment') { throw 'Controller render failed' }
    Write-Output 'Verified offline chart render and 6 CRDs including MCPRoute'
}
