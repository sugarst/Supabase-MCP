using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Candidate;
using static Canonical;
using Pair=Business.Pair;

internal static class Manifests
{
    private static string Phase(string file)=>Source("deploy/k3s/phase2/"+file);
    private static string Template(string file)=>Source("deploy/k3s/business/"+file);

    internal static void Route(Dictionary<string,string> files,Dictionary<string,string> services,JsonObject tools,string[] scopes)
    {
        var source=Catalog.Documents(Phase("route.yaml"));
        var infra=source.Where(d=>d!.Text("kind") is "ConfigMap" or "GatewayClass" or "Gateway" or "EnvoyProxy")
            .Select(d=>d!.AsObject()).ToArray();
        var oauth=source.Single(d=>d!.Text("kind")=="MCPRoute")!.Obj("spec").Obj("securityPolicy").Obj("oauth");
        var metadata=oauth.Obj("protectedResourceMetadata");
        const string resource="https://mcp.example.invalid/mcp";
        Require(oauth.Text("issuer")=="https://id.example.invalid/realms/mcp" &&
            Strings(oauth["audiences"]!).SequenceEqual([resource]) && metadata.Text("resource")==resource &&
            infra.Single(d=>d.Text("kind")=="ConfigMap").Obj("data").Text("jwks")=="__PUBLIC_JWKS__","unexpected OAuth template");
        metadata["scopesSupported"]=new JsonArray(scopes.Select(v=>(JsonNode)v).ToArray());
        var backendRefs=new JsonArray();
        var rules=new JsonArray();
        var backends=new List<JsonObject>();
        var pools=new StringBuilder();
        var listeners=new StringBuilder();
        foreach (var (name,scope) in services.OrderBy(p=>p.Key,StringComparer.Ordinal))
        {
            var generic=name=="generic";
            var path=generic?"/generic":"/mcp";
            var peer=generic?"delegation":name;
            var local=tools.Where(p=>p.Key.StartsWith(name+"__",StringComparison.Ordinal)).Select(p=>p.Value!.Text("name")).ToArray();
            Require(local.Length>0,"empty backend");
            var port=1980+backends.Count;
            var header=generic?ObjOf(new {name="X-Generic-Grant"}):
                ObjOf(new {name="X-"+char.ToUpperInvariant(name[0])+name[1..]+"-Token",backendHeader="Authorization"});
            backendRefs.Add(ObjOf(new {name,group="gateway.envoyproxy.io",kind="Backend",path,
                forwardHeaders=new[]{header},toolSelector=new {include=local}}));
            var rule=ObjOf(new {action="Allow",source=new {jwt=new {scopes=new[]{scope}}},
                target=new {tools=local.Select(tool=>new {backend=name,tool})}});
            if (!generic) rule["cel"]="request.auth.jwt.claims[\"pilot\"] == \"enabled\"";
            rules.Add(rule);
            backends.Add(ObjOf(new {apiVersion="gateway.envoyproxy.io/v1alpha1",kind="Backend",metadata=new {name,@namespace="default"},
                spec=new {endpoints=new[]{new {ip=new {address="127.0.0.1",port}}}}}));
            pools.Append($"upstream {peer}_pool {{\n server {peer}:{(generic?8080:8443)};\n keepalive 16;\n keepalive_timeout 30s;\n keepalive_time 2m;\n}}\n");
            listeners.Append($"server {{\n listen 127.0.0.1:{port};\n location = {path} {{\n   proxy_ssl_name {peer};\n   proxy_pass https://{peer}_pool;\n }}\n}}\n");
        }
        var route=ObjOf(new {apiVersion="aigateway.envoyproxy.io/v1beta1",kind="MCPRoute",metadata=new {name="phase2",@namespace="default"},
            spec=new {parentRefs=new[]{new {name="aigw-run",group="gateway.networking.k8s.io",kind="Gateway"}},path="/mcp",
                backendRefs,securityPolicy=new {oauth,authorization=new {defaultAction="Deny",rules}}}});
        files.Add("route.yaml",string.Join("---\n",backends.Prepend(route).Concat(infra).Select(d=>Yaml(d))));
        var edge="""
            server {
             listen 8099;
             location = /ready {
               proxy_pass http://127.0.0.1:1975/mcp;
               proxy_intercept_errors on;
               error_page 401 405 = @listening;
             }
             location @listening { return 204;
             }
            }
            server {
             listen 8443 ssl;
             ssl_verify_client on;
             if ($ssl_client_s_dn != "CN=delegation") { return 403; }
             location = /mcp {proxy_pass http://127.0.0.1:1975;}
            }
            """;
        files.Add("gateway.conf",pools+edge.ReplaceLineEndings("\n")+"\n"+listeners);
    }

    internal static string Policies(string[] names)
    {
        static object Pod(string app)=>new {podSelector=new {matchLabels=new {app}}};
        var dns=Parse("""
            {"to":[{"namespaceSelector":{"matchLabels":{"kubernetes.io/metadata.name":"kube-system"}},
             "podSelector":{"matchLabels":{"k8s-app":"kube-dns"}}}],"ports":[{"port":53,"protocol":"UDP"},{"port":53,"protocol":"TCP"}]}
            """);
        var policies=new Dictionary<string,JsonObject>();
        foreach (var name in new[]{"delegation","gateway","generic"}.Concat(names))
            policies.Add(name,ObjOf(new {apiVersion="networking.k8s.io/v1",kind="NetworkPolicy",metadata=new {name},
                spec=new {podSelector=new {matchLabels=new {app=name}},policyTypes=new[]{"Ingress","Egress"},ingress=new JsonArray(),egress=new[]{dns}}}));
        void Allow(string from,string to,int port)
        {
            var ports=new[]{new {port}};
            policies[to]["spec"]!["ingress"]!.AsArray().Add(ObjOf(new {from=new[]{Pod(from)},ports}));
            if (policies.TryGetValue(from,out var item))
                item["spec"]!["egress"]!.AsArray().Add(ObjOf(new {to=new[]{Pod(to)},ports}));
        }
        Allow("entry","delegation",8081);
        Allow("gateway","delegation",8080);
        Allow("delegation","gateway",8443);
        Allow("delegation","generic",8443);
        Allow("delegation","generic",8445);
        foreach (var name in names)
        {
            Allow("gateway",name,8443);
            Allow(name,"delegation",8080);
            Allow(name,"generic",8444);
            Allow(name,name,8444);
        }
        return string.Join("---\n",policies.Values.Select(d=>Yaml(d)));
    }

    private static string Locations(IEnumerable<Pair> pairs,bool ingress) => string.Join("\n",pairs.Select(p=>
        " location = "+p.path+" {\n"+
        (ingress?"   if ($ssl_client_s_dn != \"CN="+p.service+"\") { return 403; }\n":"")+
        "   proxy_ssl_name generic;\n   proxy_pass https://"+(ingress?"127.0.0.1:8082":"generic_pool")+";\n }"));

    private static JsonObject Secret(string name,string service,string key) =>
        ObjOf(new {name,valueFrom=new {secretKeyRef=new {name=service+"-proof",key}}});
    private static JsonObject Config(string name,string key,string map="catalog-approval") =>
        ObjOf(new {name,valueFrom=new {configMapKeyRef=new {name=map,key}}});
    private static JsonObject Value(string name,string value)=>ObjOf(new {name,value});
    private static JsonObject Patch(string name,object spec) => ObjOf(new {patch=Yaml(ObjOf(new
        {apiVersion="apps/v1",kind="Deployment",metadata=new {name},spec=new {template=new {spec}}}))});
    private static JsonObject Mounted(string name,JsonArray env)
    {
        var volume="catalog-"+name;
        return Patch(name,new {containers=new[]{new {name,env,volumeMounts=new[]{new {name=volume,mountPath="/catalog",readOnly=true}}}},
            volumes=new[]{new {name=volume,configMap=new {name=volume}}}});
    }

    internal static string Shadow(Dictionary<string,string> files)
    {
        var patches=Patches(files,[],[],null);
        var spec=Parse("""
            {"apiVersion":"kustomize.config.k8s.io/v1beta1","kind":"Kustomization",
             "resources":["../../../deploy/k3s/phase2"],"configMapGenerator":[
             {"name":"catalog-generic","files":["generic.json"]},{"name":"catalog-delegation","files":["delegation.json"]},
             {"name":"routes","behavior":"merge","files":["route.yaml"]},
             {"name":"gateway-edge","behavior":"merge","files":["locations.conf=gateway.conf"]}]}
            """);
        spec["patches"]=patches;
        return Yaml(spec);
    }

    private static JsonArray Patches(Dictionary<string,string> files,string[] names,List<Pair> pairs,JsonObject? budget)
    {
        var delegation=Sha(files["delegation.json"]);
        var generic=Sha(files["generic.json"]);
        var shadow=budget==null;
        var gateway=new JsonArray(Value("CATALOG_MODE",shadow?"shadow":"enforce"),Value("CATALOG_FILE","/catalog/delegation.json"),
            Value("CATALOG_SHA256",delegation),Value("CAPABILITIES","https://generic:8445/internal/capabilities"));
        if (!shadow)
        {
            gateway.Add(Config("CATALOG_ENVIRONMENT","environment"));
            gateway.Add(Value("CATALOG_GENERIC_SHA256",generic));
            gateway.Add(Config("CATALOG_APPROVED_SHA256","delegationSha256"));
        }
        foreach (var name in names) gateway.Add(Secret(name.ToUpperInvariant()+"_WORKLOAD_KEY",name,"workload"));
        var data=new JsonArray(Value("Catalog__File","/catalog/generic.json"),Value("Catalog__Sha256",generic),
            Value("Catalog__CapabilitiesPort","8445"),Value("Catalog__DelegatedOnly",shadow?"false":"true"),Value("Catalog__ComparisonOnly",shadow?"true":"false"),
            Value("Kestrel__Endpoints__Mcp__Url","http://127.0.0.1:8180"),Value("Kestrel__Endpoints__Audit__Url","https://127.0.0.1:8082"),
            Value("Kestrel__Endpoints__Capabilities__Url","https://0.0.0.0:8445"),Value("Kestrel__Endpoints__Capabilities__ClientCertificateMode","RequireCertificate"),
            Config("Catalog__DelegationCertificateSha256","delegationCertificateSha256","catalog-verification"));
        var ports=new[]{new {name="https-catalog",port=8445,targetPort=8445}};
        var service=ObjOf(new {patch=Yaml(ObjOf(new {apiVersion="v1",kind="Service",metadata=new {name="generic"},spec=new {ports}}))});
        if (budget==null)
            return new JsonArray(ObjOf(new {path="policies.yaml"}),service,Mounted("delegation",gateway),Mounted("generic",data));
        data.Add(Config("Catalog__Environment","environment"));
        data.Add(Value("Catalog__DelegationSha256",delegation));
        foreach (var p in pairs) data.Add(Secret($"Audit__Workloads__{p.service}__Tools__{p.tool}__Key",p.service,"audit-"+p.tool));
        string[] keys=["Supabase__AnonKey","Auth__Supabase__Issuer","Supabase__Url","Database__ReadOnlyConnectionString","Audit__ConnectionString","Audit__CorrelationKey"];

        return new JsonArray(
            service,
            Mounted("delegation",gateway),Mounted("generic",data),
            Patch("generic",new
            {
                volumes=new[]{new {name="keys",secret=new {items=keys.Select(key=>new {key,path=key})}}},
                containers=new[]
                {
                    new {name="generic",env=new[]{Value("RateLimit__Enabled","true"),Value("RateLimit__PermitsPerMinute",budget["genericPerMinute"]!.ToString())}},
                    new {name="postgrest",env=new[]{Value("PGRST_DB_POOL",budget["pool"]!.ToString())}}
                }
            }));
    }

    internal static void Render(Dictionary<string,string> files,string[] names,List<Pair> pairs,JsonObject isolation,JsonObject? images)
    {
        files.Add("policies.yaml",Policies(names));
        files.Add("isolation.json",Pretty(isolation));
        var spec=Catalog.Documents(Phase("kustomization.yaml")).Single()!.AsObject();
        string[] common=["delegation.yaml","generic.yaml","gateway.yaml","cleanup.yaml"];
        foreach (var file in common.Append("nginx.conf")) files.Add(file,Phase(file));
        spec["resources"]=new JsonArray(common.Append("policies.yaml").Concat(names.Select(n=>n+".yaml")).Select(f=>(JsonNode)f).ToArray());
        var maps=new JsonArray();
        foreach (var map in spec.Items("configMapGenerator").Where(m=>m.Text("name") is "generic-edge" or "gateway-edge" or "routes" or "delegation-settings"))
            maps.Add(map.DeepClone());
        spec["configMapGenerator"]=maps;
        var settings=maps.Single(m=>m!.Text("name")=="delegation-settings")!.AsObject();
        settings.Remove("files");
        var literals=settings["literals"]!.AsArray();
        var index=literals.Select(v=>v!.GetValue<string>()).ToList().FindIndex(s=>s.StartsWith("GENERIC=",StringComparison.Ordinal));
        literals[index]="GENERIC=https://generic:8445/mcp";
        foreach (var key in new[]{"generic","delegation"})
            maps.Add(ObjOf(new {name="catalog-"+key,files=new[]{key+".json"}}));
        var patches=Patches(files,names,pairs,isolation.Obj("policy"));
        spec["patches"]=patches;
        files.Add("generic.conf",Template("generic.conf").Replace("__AUDIT_LOCATIONS__",Locations(pairs,true)));
        foreach (var name in names)
        {
            var local=pairs.Where(p=>p.service==name).ToArray();
            files.Add(name+".conf",Template("service.conf").Replace("__SERVICE__",name).Replace("__AUDIT_LOCATIONS__",Locations(local,false)));
            var yaml=Template("service.yaml").Replace("__SERVICE__",name);
            if (isolation["units"] is JsonArray units && Strings(units).Contains(name))
            {
                var unit=isolation.Obj("unit");
                var docs=Catalog.Documents(yaml);
                var deployment=docs[1]!.AsObject();
                var config=deployment.Obj("spec");
                config["strategy"]=ObjOf(new {type=unit.Text("strategy")});
                var app=config.Obj("template").Obj("spec").Items("containers").Single(c=>c.Text("name")==name);
                app.Obj("resources")["limits"]=ObjOf(new {cpu=unit.Text("cpu"),memory=unit.Text("memory")});
                app.Items("env").Single(e=>e.Text("name")=="RateLimit__PermitsPerMinute")["value"]=unit["permitsPerMinute"]!.ToString();
                yaml=Yaml(docs[0]!.AsObject())+"---\n"+Yaml(deployment,true);
            }
            files.Add(name+".yaml",yaml);
            maps.Add(ObjOf(new {name=name+"-edge",files=new[]{"nginx.conf","locations.conf="+name+".conf"}}));
            var env=new JsonArray(Secret("Delegation__WorkloadKey",name,"workload"));
            foreach (var p in local) env.Add(Secret("Audit__Tools__"+p.tool+"__Key",name,"audit-"+p.tool));
            patches.Add(Patch(name,new {containers=new[]{new {name,env}}}));
        }
        if (images!=null)
        {
            var locked=new JsonArray();
            foreach (var name in new[]{"generic","delegation","gateway","edge","postgrest"}.Concat(names))
            {
                var digest=images.Text(name);
                Require(Regex.IsMatch(digest,@"\Asha256:[0-9a-f]{64}\z"),"invalid image digest");
                locked.Add(ObjOf(new {name="registry.example.invalid/mcp/"+name,digest}));
            }
            spec["images"]=locked;
        }
        files.Add("kustomization.yaml",Yaml(spec));
    }
}
