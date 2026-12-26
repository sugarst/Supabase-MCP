#requires -Version 7.4
# No kubeconfig, registry, login or container engine required.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$box = [IO.Directory]::CreateTempSubdirectory('mcp-deployment-').FullName
$names = 'MCP_DOCS_ORIGIN','MCP_REGISTRY','MCP_EXPECTED_API','MCP_FAKE_KUBE'
$old = @{}
foreach ($name in $names) { $old[$name] = [Environment]::GetEnvironmentVariable($name) }

function Test-Command([string]$Script, [string[]]$Options, [int]$Code, [string]$Pattern) {
    $result = (dotnet run --file $Script -- @Options 2>&1 | Out-String)
    if ($LASTEXITCODE -ne $Code -or $result -notmatch $Pattern -or $result.Contains('private-sample')) {
        throw "Unexpected result for $Script $Options (exit $LASTEXITCODE)"
    }
}

Push-Location $box
try {
    foreach ($dir in 'deploy/docs','deploy/k3s','docs/migrations/optional','artifacts/docs','image/blobs/sha256') {
        $null = [IO.Directory]::CreateDirectory("$box/$dir")
    }
    Copy-Item "$root/global.json" .
    Copy-Item "$root/deploy/docs/Release.cs","$root/deploy/docs/resources.yaml" deploy/docs
    Copy-Item "$root/deploy/k3s/Provision.cs","$root/deploy/k3s/*.sql" deploy/k3s
    Copy-Item "$root/docs/migrations/optional/00[67]*.sql" docs/migrations/optional
    Copy-Item "$root/docs/migrations/009*.sql" docs/migrations
    Set-Content NuGet.Config '<configuration><packageSources><clear /></packageSources></configuration>'
    Set-Content fixture.config 'synthetic'
    # Replace the subprocess boundary only in the throwaway copy.
    Set-Content deploy/Command.cs @'
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
internal static class Command
{
    public static string Here([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
    public static Task<string> Run(string program, string[] arguments, string? input=null,
        int seconds=120, string? cwd=null, bool capture=true, CancellationToken cancel=default)
    {
        if (program!="kubectl" || arguments[0]!="--kubeconfig" || arguments[2]!="-n" ||
            arguments[3]!="supabase" || seconds!=90) throw new Exception();
        var mode = Environment.GetEnvironmentVariable("MCP_FAKE_KUBE");
        if (arguments[4]=="get")
        {
            if (mode=="exists") return Task.FromResult("secret/generic-mcp-data");
            if (mode=="empty") return Task.FromResult("");
            var uri="postgresql://mcp_gateway:"+new string('x',48)+"@supabase-db.supabase.svc.cluster.local:5432/postgres?sslmode=verify-full&sslrootcert=/etc/generic-mcp/ca/root-ca.crt";
            return Task.FromResult(Convert.ToBase64String(Encoding.UTF8.GetBytes(mode=="bad" ? "private-sample" : uri)));
        }
        if (mode=="empty" && arguments[4]=="create" && JsonSerializer.Deserialize<JsonElement>(input!)
            .GetProperty("stringData").GetProperty("confirmation").GetString()!.Length==64) return Task.FromResult("");
        if (arguments[4]!="exec" || !arguments.Contains("ON_ERROR_STOP=1")) throw new Exception();
        if (mode=="database" && input!.StartsWith("\\set mcp_gateway_password ") && !input.Contains("\\ir ") &&
            input.Split("\nbegin;\n").Length==2 && input.Split("\ncommit;\n").Length==2) return Task.FromResult("");
        if (mode=="storage" && input!.Contains("storage.")) return Task.FromResult("");
        throw new IOException("private-sample");
    }
}
'@
    $provision = 'deploy/k3s/Provision.cs'
    foreach ($test in 'empty secret 0 complete','exists secret 1 rotation','database database 0 complete',
                      'bad database 1 URI','storage storage 0 complete','fail database 1 failed') {
        $mode,$operation,$code,$expected = $test.Split(' ')
        $env:MCP_FAKE_KUBE = $mode
        Test-Command $provision @('--kubeconfig','fixture.config',$operation) $code $expected
    }
    Set-Content docs/migrations/009_tool_rbac.sql 'begin;'
    Test-Command $provision @('database','--kubeconfig','fixture.config') 1 'boundaries'
    Write-Output 'PASS provision: target, secret, transaction, storage, failure redaction'

    $env:MCP_DOCS_ORIGIN='https://docs.example.invalid:8443'
    $env:MCP_REGISTRY='registry.example.invalid:5000'
    $env:MCP_EXPECTED_API='https://api.example.invalid'
    $release='deploy/docs/Release.cs'
    Set-Content artifacts/docs/target.json (ConvertTo-Json @($env:MCP_DOCS_ORIGIN,$env:MCP_REGISTRY,$env:MCP_EXPECTED_API))
    function New-Blob([string]$Text) {
        $bytes=[Text.Encoding]::UTF8.GetBytes($Text)
        $id=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        [IO.File]::WriteAllBytes("$box/image/blobs/sha256/$id",$bytes)
        return "sha256:$id"
    }
    $config=New-Blob '{}'
    $digest=New-Blob ('{"config":{"digest":"'+$config+'"},"layers":[]}')
    Set-Content image/index.json ('{"manifests":[{"digest":"'+$digest+'"}]}')
    [System.Formats.Tar.TarFile]::CreateFromDirectory("$box/image","$box/artifacts/docs/candidate.tar",$false)
    $lf=[char]10
    $body=[IO.File]::ReadAllText("$box/deploy/docs/resources.yaml").ReplaceLineEndings("$lf").Replace('IMAGE_DIGEST',$digest).Replace('REGISTRY_HOST',$env:MCP_REGISTRY).Replace('DOCS_HOST','docs.example.invalid')
    $bytes=[Text.Encoding]::UTF8.GetBytes($body+"$lf# origin $env:MCP_DOCS_ORIGIN api $env:MCP_EXPECTED_API$lf")
    $id=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant().Substring(0,16)
    Test-Command $release @('inspect') 0 "Version: $id"
    Test-Command $release @('publish','incorrect') 1 'Candidate changed'
    Test-Command $release @('publish',$id) 1 'Configure the target'
    $env:MCP_DOCS_ORIGIN='https://docs.example.invalid:8444'
    Test-Command $release @('publish',$id) 1 'Target changed'
    $env:MCP_DOCS_ORIGIN='https://docs.example.invalid/path'
    Test-Command $release @('prepare') 1 'HTTPS origin'
    Write-Output 'PASS docs: OCI, version binding, target drift, approval, HTTPS validation'
} finally {
    Pop-Location
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name,$old[$name]) }
    if ([IO.Path]::GetFullPath($box).StartsWith([IO.Path]::GetTempPath()) -and (Split-Path $box -Leaf) -like 'mcp-deployment-*') {
        Remove-Item -LiteralPath $box -Recurse -Force
    }
}
