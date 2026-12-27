using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static Canonical;
using static Candidate;

// Render a review-only copy of the pinned M0 platform. All key material stays symbolic.
internal static class LabDeployment
{
    private const string Archive="091a3707ade6f1c421b12af458d2fccdeeb9229370162788eac0e239b59f5c2f";
    internal const string Policy="f15a9ccf6241abe72b4481f5899749bfd7091a74191c7d7a692d0fb8e78bdba6";
    internal static JsonArray Render(string profile,string root,string directory,JsonObject images)
    {
        var original=Catalog.Verify(root,Archive);
        Require(original.Obj("manifest").Text("releaseId")=="phase2-readonly-v1-r1","wrong M0 reference");
        var data=original.Obj("delegation.json");
        Require(data.Number("revision")==1 && data.Obj("metadata").Count==0,"unexpected policy");
        data.Remove("revision");
        data.Remove("metadata");
        var policy=Pretty(data);
        Require(Sha(policy)==Policy,"M0 policy changed");
        var docs=Catalog.Render(root);
        Catalog.Verify(root,Archive);
        var immutable=profile is "m3" or "m4";
        var proofs=immutable?Read(Path.Combine(directory,"proofs.json")):null;
        var expected=LabEvidence.Digests(immutable?Read(Path.Combine(directory,"template-images.json")):images);
        var resources=new JsonArray();
        var pods=new HashSet<string>();
        var routes=0;
        var policies=0;
        foreach (var item in docs.OfType<JsonObject>())
        {
            var name=item.Obj("metadata").Text("name");
            if (name=="delegation-cleanup" || item.Text("kind")=="CronJob") continue;
            switch (item.Text("kind"))
            {
                case "ConfigMap":
                    var config=item.Obj("data");
                    if (config.ContainsKey("route.yaml"))
                    {
                        var route=config.Text("route.yaml");
                        Require(route.Split("__PUBLIC_JWKS__").Length==2 && route.Split("https://id.example.invalid/realms/mcp").Length==2 &&
                            route.Split("https://mcp.example.invalid/mcp").Length==3,"unexpected router configuration");
                        config["route.yaml"]=route.Replace("__PUBLIC_JWKS__",profile=="m4"?"__INTERNAL_PUBLIC_KEYS__":"__LAB_PUBLIC_KEYS__")
                            .Replace("https://id.example.invalid/realms/mcp",profile=="m4"?"https://delegation.internal":"https://api/realms/mcp")
                            .Replace("https://mcp.example.invalid/mcp",profile=="m4"?"https://gateway.internal/mcp":"https://gateway.test/mcp");
                        routes++;
                    }
                    if (config.ContainsKey("delegation.json")) { config["delegation.json"]=policy; policies++; }
                    if (config.ContainsKey("PERMITS_PER_MINUTE"))
                        Require(config.Text("RENEW_SESSIONS")=="true" && config.Text("ENABLE_MRTR")=="false","unexpected session settings");
                    break;
                case "Deployment":
                    Require(pods.Add(name),"duplicate deployment");
                    var spec=item.Obj("spec");
                    spec["strategy"]=ObjOf(new {type="Recreate"});
                    spec["replicas"]=name=="delegation"?2:1;
                    var pod=spec.Obj("template").Obj("spec");
                    Require(!pod["automountServiceAccountToken"]!.GetValue<bool>() && !pod.ContainsKey("initContainers"),"unexpected pod privileges");
                    pod["terminationGracePeriodSeconds"]=5;
                    foreach (var container in pod.Items("containers"))
                    {
                        var key=container.Text("name");
                        var image=key=="gateway"?"router":key;
                        Require(container.Text("image").EndsWith("@"+expected.Text(image),StringComparison.Ordinal),"template image mismatch");
                        var managed=key is "order" or "generic" or "delegation";
                        var replacement=images.Text(image);
                        if (immutable && managed)
                            Require(replacement.EndsWith("@"+proofs!.Obj(key).Text("digest"),StringComparison.Ordinal) &&
                                !container.ContainsKey("command") && container.Items("volumeMounts").All(v=>v.Text("mountPath")!="/app"),
                                "unverified application overlay");
                        else Require(replacement.EndsWith("@"+expected.Text(image),StringComparison.Ordinal),"unexpected replacement");
                        container["image"]=replacement;
                        container["imagePullPolicy"]="IfNotPresent";
                        container.Obj("securityContext")["runAsUser"]=1654;
                        if (!managed) continue;
                        var env=container["env"]!.AsArray();
                        foreach (var e in env.Where(n=>n!.Text("name") is "CATALOG_ENVIRONMENT" or "CATALOG_GENERIC_SHA256"
                            or "Catalog__Environment" or "Catalog__DelegationSha256").ToArray()) env.Remove(e);
                        if (key=="delegation")
                        {
                            env.Single(e=>e!.Text("name")=="CATALOG_SHA256")!["value"]=Policy;
                            Configure(profile,container);
                            if (profile is "m1" or "m2" or "m4") Overlay(pod,container,directory,images.Text("adapter"),resources);
                        }
                        env.Add(ObjOf(new {name="DOTNET_PROCESSOR_COUNT",value="2"}));
                    }
                    break;
                case "Service":
                    var service=item.Obj("spec");
                    Require((service["type"]?.GetValue<string>()??"ClusterIP")=="ClusterIP" && !service.ContainsKey("externalIPs"),
                        "external service not allowed");
                    break;
                case "NetworkPolicy":
                    var network=item.Obj("spec");
                    if (name=="delegation")
                        network["ingress"]![0]!["from"]=new JsonArray(ObjOf(new {podSelector=new {matchLabels=new {app="client"}}}));
                    if (name is "order" or "delegation" or "generic") network["egress"]!.AsArray().Add(LabPlan.Edge("to","api",8443));
                    if (name is "generic" or "delegation") network["egress"]!.AsArray().Add(LabPlan.Edge("to","db",5432));
                    break;
                default: throw new InvalidDataException("unexpected resource");
            }
            resources.Add(item.DeepClone());
        }
        Require(routes==1 && policies==1 && pods.SetEquals(["delegation","gateway","generic","order"]),"incomplete deployment");
        resources.Add(ObjOf(new {apiVersion="v1",kind="ConfigMap",metadata=new {name="catalog-approval"},data=new {delegationSha256=Policy}}));
        return resources;
    }

    internal static void Configure(string profile,JsonObject app)
    {
        var env=app["env"]!.AsArray();
        void Set(string name,string value)
        {
            Require(env.All(e=>e!.Text("name")!=name),"conflicting application setting");
            env.Add(ObjOf(new {name,value}));
        }
        void Secret(string name)=>app["envFrom"]!.AsArray().Add(ObjOf(new {secretRef=new {name}}));
        Set("WEB_CLIENT",profile=="m0"?"mcp-pat-agent":"desktop");
        if (profile=="m0") return;
        Set("IDENTITY_GUARD","true");
        Set("DELEGATED_CLIENT","mcp-pat-agent");
        Set("EVENTS_CLIENT","mcp-events");
        Secret("events-reader");
        if (profile=="m1") return;
        Set("PAT_ENVIRONMENT",profile+"-isolated");
        Set("PAT_ACCEPT_ENABLED","true");
        Set("PAT_ISSUANCE_ENABLED","true");
        Set("DELEGATED_REDIRECT",profile=="m2"?"https://console.test/agent/callback":"https://delegation:8081/console/agent/callback");
        if (profile=="m2") { Secret("pat-config"); return; }
        Set("PORTAL_ENABLED","true");
        Set("PORTAL_ORIGIN","https://delegation:8081");
        Set("PORTAL_CLIENT","mcp-console");
        Secret("portal-config");
        if (profile=="m3") return;
        Require(profile=="m4","invalid deployment profile");
        Secret("internal-signing");
        Set("OAUTH_DISCOVERY_ENABLED","true");
        Set("OAUTH_ADDITIONAL_CLIENTS","mcp-native");
        Set("GATEWAY_TOKEN_ISSUER","https://delegation.internal");
        Set("GATEWAY_TOKEN_AUDIENCE","https://gateway.internal/mcp");
        Set("GATEWAY_SIGNING_KID","lab-1");
    }

    private static void Overlay(JsonObject pod,JsonObject app,string directory,string image,JsonArray resources)
    {
        const string assembly="GenericMcp.Delegation.Host";
        var folder=new DirectoryInfo(Path.Combine(directory,"adapter"));
        Require(folder.LinkTarget==null,"linked adapter");
        var files=folder.EnumerateFiles().Where(f=>f.Extension==".dll" || f.Name.EndsWith(".deps.json",StringComparison.Ordinal)
            || f.Name.EndsWith(".runtimeconfig.json",StringComparison.Ordinal)).OrderBy(f=>f.Name,StringComparer.Ordinal).ToArray();
        Require(new[]{".dll",".deps.json",".runtimeconfig.json"}.All(ext=>files.Any(f=>f.Name==assembly+ext)) &&
            files.Sum(f=>f.Length)<=128*1024*1024,"missing or oversized adapter");
        using var buffer=new MemoryStream();
        string? binary=null;
        using (var zip=new GZipStream(buffer,CompressionLevel.Fastest,true))
        using (var archive=new TarWriter(zip,TarEntryFormat.Ustar))
        foreach (var f in files)
        {
            Require(f.LinkTarget==null,"linked assembly");
            using var stream=f.OpenRead();
            if (f.Name==assembly+".dll") { binary=Convert.ToHexStringLower(SHA256.HashData(stream)); stream.Position=0; }
            archive.WriteEntry(new UstarTarEntry(TarEntryType.RegularFile,f.Name){DataStream=stream,ModificationTime=DateTimeOffset.UnixEpoch});
        }
        var blob=buffer.ToArray();
        var sha=Catalog.Hash(blob);
        var mounts=new JsonArray(ObjOf(new {name="work",mountPath="/work",readOnly=false}));
        var volumes=pod["volumes"]!.AsArray();
        volumes.Add(ObjOf(new {name="work",emptyDir=new JsonObject()}));
        for (int start=0,i=0;start<blob.Length;start+=600000,i++)
        {
            var name=$"adapter-{sha[..12]}-{i:D2}";
            var part=Convert.ToBase64String(blob,start,Math.Min(600000,blob.Length-start));
            resources.Add(ObjOf(new {apiVersion="v1",kind="ConfigMap",metadata=new {name},binaryData=new {part}}));
            volumes.Add(ObjOf(new {name,configMap=new {name}}));
            mounts.Add(ObjOf(new {name,mountPath=$"/archive{i:D2}",readOnly=true}));
        }
        var unpack=$"cat /archive*/* >/work/payload; echo \"{sha}  /work/payload\" | sha256sum -c -; tar xzf /work/payload -C /work; "+
            $"echo \"{binary}  /work/{assembly}.dll\" | sha256sum -c -";
        pod.Obj("securityContext")["fsGroup"]=1654;
        pod["initContainers"]=new JsonArray(ObjOf(new {name="unpack",image,imagePullPolicy="IfNotPresent",
            command=new[]{"sh","-ec",unpack},volumeMounts=mounts,
            resources=new {requests=new {cpu="30m",memory="96Mi"},limits=new {cpu="850m",memory="96Mi"}},
            securityContext=new {runAsUser=1654,allowPrivilegeEscalation=false,capabilities=new {drop=new[]{"ALL"}}}}));
        app["command"]=new JsonArray("dotnet","/work/"+assembly+".dll");
        app["volumeMounts"]!.AsArray().Add(ObjOf(new {name="work",mountPath="/work",readOnly=true}));
    }
}
