#Requires -Version 7.4
# Configure only the two .NET hosts. Both changes share one Pod template revision.
[CmdletBinding(DefaultParameterSetName='Off')]
param(
    [Parameter(Mandatory)][string]$Kubeconfig,
    [Parameter(Mandatory, ParameterSetName='Off')][switch]$Disable,
    [Parameter(Mandatory, ParameterSetName='On')][uri]$Endpoint,
    [string]$Namespace = 'supabase',
    [string]$Deployment = 'mcp-pilot',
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
$containers = foreach ($name in 'generic','order') {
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
    spec = @{ template = @{ spec = @{ containers = $containers } } }
} | ConvertTo-Json -Depth 10 -Compress
if ($Apply) {
    $updated = kubectl @cluster patch deployment $Deployment --type=strategic -p $patch -o json | ConvertFrom-Json
} else {
    $updated = kubectl @cluster patch deployment $Deployment --dry-run=server --type=strategic -p $patch -o json | ConvertFrom-Json
}
foreach ($container in $updated.spec.template.spec.containers) {
    if ($container.name -in 'generic','order') {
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
