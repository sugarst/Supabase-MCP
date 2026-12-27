#Requires -Version 7.4
# Preview or update one registered workload. Never patch the proxy or database sidecar.
[CmdletBinding(DefaultParameterSetName='Off')]
param(
    [Parameter(Mandatory)][string]$Kubeconfig,
    [Parameter(Mandatory, ParameterSetName='Off')][switch]$Disable,
    [Parameter(Mandatory, ParameterSetName='On')][uri]$Endpoint,
    [Parameter(Mandatory)][ValidatePattern('^[a-z0-9][a-z0-9-]{0,62}$')][string]$Namespace,
    [Parameter(Mandatory)][ValidatePattern('^[a-z][a-z0-9]{0,23}$')][string]$Deployment,
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$enabled = $PSCmdlet.ParameterSetName -eq 'On'
if ($enabled) {
    if (-not $Endpoint.IsAbsoluteUri -or $Endpoint.Scheme -notin 'http','https' -or
        $Endpoint.UserInfo -or $Endpoint.Query -or $Endpoint.Fragment) {
        throw 'Provide an absolute HTTP(S) OTLP endpoint without credentials, query or fragment.'
    }
} elseif (-not $Disable) {
    throw 'Specify -Disable or -Endpoint.'
}
$cluster = @('--kubeconfig', $Kubeconfig, '--namespace', $Namespace)
$current = kubectl @cluster get deployment $Deployment -o json | ConvertFrom-Json
if (!$current.metadata.resourceVersion -or $current.metadata.name -cne $Deployment -or $current.metadata.namespace -cne $Namespace -or
    $current.spec.selector.matchLabels.app -cne $Deployment -or $Deployment -in 'gateway','delegation','postgrest','edge') {
    throw 'Unexpected workload identity.'
}
$containers = foreach ($name in @($Deployment)) {
    if ($name -notin $current.spec.template.spec.containers.name) {
        throw "Deployment is missing the $name container."
    }
    $target = if ($enabled) {
        @{ name = 'OTEL_EXPORTER_OTLP_ENDPOINT'; value = $Endpoint.OriginalString; valueFrom = $null }
    } else {
        @{ name = 'OTEL_EXPORTER_OTLP_ENDPOINT'; '$patch' = 'delete' }
    }
    @{
        name = $name
        env = @(
            @{ name = 'Telemetry__Enabled'; value = $enabled.ToString().ToLowerInvariant(); valueFrom = $null }
            $target
        )
    }
}
$patch = @{
    metadata = @{ resourceVersion = $current.metadata.resourceVersion }
    spec = @{ template = @{ spec = @{ containers = @($containers) } } }
} | ConvertTo-Json -Depth 10 -Compress
if ($Apply) {
    $updated = kubectl @cluster patch deployment $Deployment --type=strategic -p $patch -o json | ConvertFrom-Json
} else {
    $updated = kubectl @cluster patch deployment $Deployment --dry-run=server --type=strategic -p $patch -o json | ConvertFrom-Json
}
foreach ($container in $updated.spec.template.spec.containers) {
    if ($container.name -ceq $Deployment) {
        [pscustomobject]@{
            Container = $container.name
            Enabled = ($container.env | Where-Object name -eq 'Telemetry__Enabled').value
            Endpoint = ($container.env | Where-Object name -eq 'OTEL_EXPORTER_OTLP_ENDPOINT').value
        }
    }
}
if ($Apply) {
    kubectl @cluster rollout status "deployment/$Deployment" --timeout=180s
}
