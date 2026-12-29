#Requires -Version 7.4
# Offline regression test. Reject any preview that would send a real patch.
$ErrorActionPreference = 'Stop'
$calls = [System.Collections.Generic.List[string]]::new()
function kubectl {
    if ($args -contains 'get') {
        $service = $args[1 + [array]::IndexOf($args, 'deployment')]
        return '{"metadata":{"name":"generic","namespace":"test","resourceVersion":"12"},"spec":{"selector":{"matchLabels":{"app":"generic"}},"template":{"spec":{"containers":[{"name":"generic"},{"name":"edge"}]}}}}'.Replace('generic', $service)
    }
    if ($args -notcontains 'patch' -or $args -notcontains '--dry-run=server') {
        throw 'Expected a single literal --dry-run=server argument.'
    }
    $calls.Add('patch')
    $json = $args[1 + [array]::IndexOf($args, '-p')]
    $patch = $json | ConvertFrom-Json
    $hosts = $patch.spec.template.spec.containers
    if (($hosts.name -join ',') -cne $args[1 + [array]::IndexOf($args, 'deployment')]) { throw 'Unexpected patch targets' }
    foreach ($hostConfig in $hosts) {
        $flag, $target = $hostConfig.env
        if ($flag.name -ne 'Telemetry__Enabled' -or $target.name -ne 'OTEL_EXPORTER_OTLP_ENDPOINT') {
            throw 'Incorrect environment variable names'
        }
        if ($flag.value -eq 'false' -and $target.'$patch' -ne 'delete') { throw 'Endpoint retained' }
    }
    return $json
}
$tool = Join-Path $PSScriptRoot '../../deploy/k3s/Set-McpTelemetry.ps1'
$off = @(& $tool -Kubeconfig 'offline' -Deployment generic -Namespace test -Disable)
$on = @(& $tool -Kubeconfig 'offline' -Deployment generic -Namespace test -Endpoint 'http://collector:4317')
$business = @(& $tool -Kubeconfig 'offline' -Deployment iris -Namespace test -Endpoint 'https://collector:4317')
if ($calls.Count -ne 3 -or $business.Count -ne 1 -or $business[0].Enabled -ne 'true' -or
    $business[0].Endpoint -ne 'https://collector:4317' -or $off.Count -ne 1 -or $on.Count -ne 1 -or
    ($off | Where-Object { $_.Enabled -ne 'false' -or $_.Endpoint }) -or
    ($on | Where-Object { $_.Enabled -ne 'true' -or $_.Endpoint -ne 'http://collector:4317' })) {
    throw 'Unexpected telemetry configuration'
}
'PASS single workload, telemetry on/off, dry-run by default'
