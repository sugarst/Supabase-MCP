using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Candidate;
using static Canonical;

// Offline inputs only. Never import a local context, credentials or private keys.
internal static class ContainerLab
{
    public static JsonObject Preflight(string? root)
    {
        var pins=Read("tests/GenericMcp.Integration.Runner/p0-pins.json");
        Require(pins.Obj("files").Count==8 && pins.Obj("images").Count==4,"incomplete P0 locks");
        if (root!=null) CheckCache(root,pins);
        var routes=Catalog.Documents(Source("tests/phase2/route.yaml"));
        JsonObject Find(string kind)=>routes.OfType<JsonObject>().Single(r=>r.Text("kind")==kind);
        var spec=Find("MCPRoute").Obj("spec");
        var security=spec.Obj("securityPolicy");
        var oauth=security.Obj("oauth");
        Require(spec.Text("path")=="/mcp" && spec.Items("parentRefs").Single().Text("name")=="aigw-run" &&
            Find("Gateway").Obj("spec").Text("gatewayClassName")=="aigw-run" &&
            Find("Gateway").Obj("spec").Items("listeners").Single().Number("port")==1975 &&
            Find("GatewayClass").Obj("spec").Text("controllerName")=="gateway.envoyproxy.io/gatewayclass-controller" &&
            security.Obj("authorization").Text("defaultAction")=="Deny" &&
            Strings(oauth.Obj("protectedResourceMetadata")["scopesSupported"]!).SequenceEqual(["generic.read","order.check"]),
            "wrong gateway or route policy");
        var backends=spec.Items("backendRefs").ToDictionary(r=>r.Text("name"));
        var rules=security.Obj("authorization").Items("rules").ToArray();
        Require(backends.Count==2 && rules.Length==2,"unexpected route");
        foreach (var app in new[]{"generic","order"})
        {
            var backend=backends[app];
            string[] expected=app=="generic"
                ? ["list_tables","list_views","describe_table","get_orders","list_orders","count_orders","export_orders_csv"]
                : ["check_order"];
            var rule=rules.Single(r=>Strings(r.Obj("source").Obj("jwt")["scopes"]!).Single()==(app=="generic"?"generic.read":"order.check"));
            Require(backend.Text("path")== (app=="generic"?"/generic":"/mcp") &&
                Strings(backend.Obj("toolSelector")["include"]!).SequenceEqual(expected) &&
                rule.Text("action")=="Allow" && rule.Obj("target").Items("tools").All(t=>t.Text("backend")==app) &&
                rule.Obj("target").Items("tools").Select(t=>t.Text("tool")).SequenceEqual(expected),"backend permission mismatch");
        }
        var relay=Source("tests/p1/relay.conf");
        Require(new[]{"ssl_verify_client on;","proxy_ssl_verify on;","CN=adapter","http://TRAEFIK:80;",
            "https://BACKEND:4443;","https://BACKEND:4443/order;"}.All(relay.Contains),"relay drift");
        var stage=new JsonArray();
        void Step(string action,string target,string? sha256=null)=>stage.Add(ObjOf(new {action,target,sha256}));
        void Input(string kind,string file)=>Step(kind,file,Sha(Source(file)));
        Step("network","internal");
        foreach (var name in new[]{"client","kc","db"}) Step("start",name);
        Step("wait","postgres-tcp");
        Input("sql","tests/DatabaseChecks/provider.sql");
        foreach (var line in File.ReadLines("docs/migrations/platform/install.sql").Where(l=>l.StartsWith(@"\ir ", StringComparison.Ordinal)))
        {
            Require(Regex.IsMatch(line[4..],@"\A[0-9]{3}_[a-z_]+\.sql\z"),"unexpected platform module");
            Input("sql","docs/migrations/platform/"+line[4..]);
        }
        Input("sql","tests/DatabaseChecks/empty.sql");
        Step("fixture","audit-login");
        Step("assert","guarded-only");
        Step("cleanup","owned-containers-network-volume");
        return ObjOf(new {offlineOnly=true,p0=new {pins=Digest(pins),cacheVerified=root!=null,route=Digest(routes),relay=Sha(relay)},phase1=stage});
    }

    private static void CheckCache(string root,JsonObject pins)
    {
        void Check(string path,string hash)
        {
            Observation.Hash(hash);
            using var stream=File.OpenRead(path);
            Require(Convert.ToHexStringLower(SHA256.HashData(stream))==hash,"P0 input drift");
        }
        foreach (var (file,digest) in pins.Obj("files"))
            Check(Path.Combine(root,file.StartsWith("ai-gateway-",StringComparison.Ordinal)?"phase2":"p0",file),digest!.ToString());
        string Blob(string hash)
        {
            Observation.Hash(hash);
            var path=Path.Combine(root,"p0","blobs","sha256",hash);
            Check(path,hash);
            return path;
        }
        foreach (var (image,digest) in pins.Obj("images"))
        {
            var descriptor=Read(Path.Combine(root,"p0",image.Split(':')[0]+".json")).Items("manifests").Single();
            Require(descriptor.Text("digest")=="sha256:"+digest && descriptor.Obj("platform").Text("architecture")=="amd64" &&
                descriptor.Obj("platform").Text("os")=="linux" &&
                descriptor.Obj("annotations").Text("io.containerd.image.name")=="docker.io/envoyproxy/"+image,"OCI index drift");
            var manifest=Read(Blob(digest!.ToString()));
            foreach (var layer in manifest.Items("layers").Prepend(manifest.Obj("config")))
            {
                var id=layer.Text("digest");
                Require(id.StartsWith("sha256:",StringComparison.Ordinal),"unexpected OCI digest");
                Require(new FileInfo(Blob(id[7..])).Length==layer.Number("size"),"OCI size drift");
            }
        }
    }

    public static JsonObject Phase1(string directory)
    {
        var hashes=new JsonObject();
        foreach (var (mode,offset) in new[]{("Supabase",0),("Keycloak",2)})
        {
            var path=Path.Combine(directory,mode);
            var expected=new List<string>{$"{mode} | anonymous and other issuer: 401"};
            for (int i=0;i<2;i++)
            {
                var n=offset+i;
                expected.Add($"user {i+1} | {(i==0?16:12)} tools | list_tables -> orders | list_orders -> demo-{n} | export_orders_csv -> 1 row, status=demo-{n}, amount={10+n}");
                expected.Add("PASS SELECT, CSV, private Storage, Edge JWT, directory "+(i==0?"allowed":"denied"));
            }
            expected.Add("PASS cross-user get=null, MRTR cancel/accept/cross-replica replay, insert/update/delete");
            var report=Source(path+".txt");
            Require(report.TrimEnd().Split('\n').SequenceEqual(expected),"phase1 transcript drift");
            var cast=Source(path+".cast");
            var lines=cast.TrimEnd().Split('\n');
            var header=Parse(lines[0]);
            Require(header.Number("version")==2 && header.Text("title")==mode+" | MCP Inspector CLI" && lines.Length==7 &&
                !cast.Contains("eyJ") && !Regex.IsMatch(cast,@"[0-9a-fA-F-]{36}"),"invalid or unredacted recording");
            double time=0;
            string[] commands=["list_tables","list_orders","export_orders_csv"];
            for (int i=0;i<6;i++)
            {
                var row=Decode(lines[i+1]).AsArray();
                Require(row.Count==3 && row[1]!.ToString()=="o" && row[0]!.GetValue<double>()>=time,"invalid event");
                time=row[0]!.GetValue<double>();
                var value=row[2]!.GetValue<string>().TrimEnd();
                var status="demo-"+(offset+1);
                Require(i switch
                {
                    1=>Decode(value).AsArray().Any(t=>t!.Text("Name")=="orders"),
                    3=>Decode(value).AsArray().Single()!.Text("status")==status,
                    5=>value.Contains(","+status+","),
                    _=>value=="MCP Inspector CLI > "+commands[i/2]
                },"inspector replay mismatch");
            }
            hashes[mode]=ObjOf(new {report=Sha(report),recording=Sha(cast)});
        }
        return ObjOf(new {offlineOnly=true,hashes});
    }
}
