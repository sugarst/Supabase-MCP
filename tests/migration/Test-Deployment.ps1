#requires -Version 7.4
# No kubeconfig, registry, login or container engine required.
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$box = [IO.Directory]::CreateTempSubdirectory('mcp-deployment-').FullName
$names = 'MCP_DOCS_ORIGIN','MCP_REGISTRY','MCP_EXPECTED_API','MCP_FAKE_KUBE'
$names += 'MCP_GATEWAY_CA','MCP_HARBOR_CA','MCP_HARBOR_PASSWORD_FILE','MCP_KUBECONFIG','MCP_HARBOR_USER'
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
    private static void Trace(string step)
    {
        File.AppendAllText("trace.log",step+" ");
        if (Environment.GetEnvironmentVariable("MCP_FAKE_KUBE")==step) throw new IOException("private-sample");
    }
    public static HttpMessageHandler RegistryTransport(string ca) => new Registry();
    private sealed class Registry : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancel)
        {
            var url=request.RequestUri!;
            var manifest=url.AbsolutePath.Contains("/manifests/");
            var response=new HttpResponseMessage();
            switch(request.Method.Method)
            {
                case "GET":
                    Trace("authorize");
                    response.Content=System.Net.Http.Json.JsonContent.Create(new {token="private-sample"});
                    break;
                case "HEAD" when !manifest:
                    Trace("exists");
                    response.StatusCode=System.Net.HttpStatusCode.NotFound;
                    break;
                case "POST":
                    Trace("session");
                    response.StatusCode=System.Net.HttpStatusCode.Accepted;
                    response.Headers.Location=new Uri(url,"fixture");
                    break;
                case "PUT":
                    Trace(manifest?"manifest":"blob");
                    response.StatusCode=System.Net.HttpStatusCode.Created;
                    break;
                case "HEAD":
                    Trace("digest");
                    response.Headers.Add("Docker-Content-Digest",File.ReadAllText("digest").Trim());
                    break;
                default: throw new Exception();
            }
            return Task.FromResult(response);
        }
    }
    public static Task<string> Run(string program, string[] arguments, string? input=null,
        int seconds=120, string? cwd=null, bool capture=true, CancellationToken cancel=default)
    {
        if (seconds!=90)
        {
            var step=program switch
            {
                "cmd.exe" or "npm"=>"site",
                "docker"=>arguments[0],
                "kubectl" when arguments.Contains("--dry-run=server")=>"dryrun",
                "kubectl"=>arguments[4],
                "node"=>"verify",
                _=>throw new Exception()
            };
            Trace(step);
            if (step=="build") File.WriteAllText(arguments[Array.IndexOf(arguments,"--iidfile")+1],"synthetic-image");
            if (step=="save") File.Copy("fixture.tar",arguments[2]);
            if (step is "dryrun" or "apply" && !input!.Contains(File.ReadAllText("digest").Trim())) throw new Exception();
            return Task.FromResult(step=="config"?"https://api.example.test":"");
        }
        if (program!="kubectl" || arguments[0]!="--kubeconfig" || arguments[2]!="-n" ||
            arguments[3]!="supabase" || seconds!=90) throw new Exception();
        if (!cancel.CanBeCanceled) throw new Exception();
        var mode = Environment.GetEnvironmentVariable("MCP_FAKE_KUBE");
        if (mode=="cancel") throw new OperationCanceledException(cancel);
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
                      'bad database 1 URI','storage storage 0 complete','fail database 1 failed','cancel database 1 interrupted') {
        $mode,$operation,$code,$expected = $test.Split(' ')
        $env:MCP_FAKE_KUBE = $mode
        Test-Command $provision @('--kubeconfig','fixture.config',$operation) $code $expected
    }
    $env:MCP_FAKE_KUBE='database'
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
    Set-Content image/index.json ('{"manifests":[{"mediaType":"application/vnd.oci.image.manifest.v1+json","digest":"'+$digest+'"}]}')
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

    $env:MCP_DOCS_ORIGIN='https://docs.example.test'
    $env:MCP_REGISTRY='registry.example.test'
    $env:MCP_EXPECTED_API='https://api.example.test'
    foreach ($key in 'MCP_GATEWAY_CA','MCP_HARBOR_CA','MCP_HARBOR_PASSWORD_FILE','MCP_KUBECONFIG','MCP_HARBOR_USER') {
        [Environment]::SetEnvironmentVariable($key,'fixture.config')
    }
    $null=New-Item -ItemType Directory -Path site/dist-gateway -Force
    Set-Content site/dist-gateway/index.html 'offline'
    Set-Content digest $digest
    Copy-Item artifacts/docs/candidate.tar fixture.tar
    Copy-Item "$root/deploy/docs/nginx.conf" deploy/docs
    foreach ($file in 'LICENSE','NOTICE','THIRD_PARTY_NOTICES.md','third-party.csv') { Set-Content $file 'fixture' }
    $env:MCP_FAKE_KUBE='ok'
    $result=(dotnet run --file $release -- prepare 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0 -or $result -notmatch 'Version: ([a-f0-9]{16})') { throw 'Mock prepare failed' }
    $approved=$Matches[1]
    Test-Command $release @('publish',$approved) 0 "Version: $approved"
    $build='site build run save'
    $publish='config dryrun authorize exists session blob manifest digest apply rollout verify'
    if ((Get-Content trace.log -Raw).Trim() -ne "$build $publish") { throw 'Incorrect release sequence' }
    foreach ($phase in $build,$publish) {
        $prefix=''
        foreach ($step in $phase.Split(' ')) {
            $env:MCP_FAKE_KUBE=$step
            Set-Content trace.log '' -NoNewline
            $prefix+="$step "
            if ($phase -eq $build) { Test-Command $release @('prepare') 1 'Release failed' }
            else { Test-Command $release @('publish',$approved) 1 'Release failed' }
            if ((Get-Content trace.log -Raw) -ne $prefix) { throw "Release continued after $step" }
        }
    }
    Write-Output 'PASS docs: prepare, publish and stop on each of 15 simulated failures'

    Copy-Item "$root/deploy/Command.cs" deploy -Force
    Set-Content deploy/Cancel.cs @'
#:property PublishAot=false
#:include Command.cs
using var stop = new CancellationTokenSource();
stop.Cancel();
try { await Command.Run("must-not-start", [], cancel:stop.Token); return 1; }
catch (OperationCanceledException) { }
try
{
    await Command.Run(args[0], ["-NoProfile","-Command","Start-Sleep -Seconds 20"], seconds:1);
    return 1;
}
catch (OperationCanceledException) { Console.WriteLine("deadline enforced"); return 0; }
'@
    Test-Command 'deploy/Cancel.cs' @((Get-Process -Id $PID).Path) 0 'deadline enforced'
    Write-Output 'PASS command cancellation and timeout'
} finally {
    Pop-Location
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name,$old[$name]) }
    if ([IO.Path]::GetFullPath($box).StartsWith([IO.Path]::GetTempPath()) -and (Split-Path $box -Leaf) -like 'mcp-deployment-*') {
        Remove-Item -LiteralPath $box -Recurse -Force
    }
}
