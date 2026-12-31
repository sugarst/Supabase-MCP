using System.Text.Json.Nodes;
using static Canonical;
using static Candidate;

// Render a review-only copy of the approved governed platform. All key material stays symbolic.
internal static class LabDeployment
{
    internal static JsonArray Render(string profile,string root,JsonObject images,string archive)
    {
        Observation.Hash(archive);
        var original=Catalog.Verify(root,archive);
        var data=original.Obj("delegation.json");
        Require(data.Number("revision")>0 && data.Items("rules").Select(r=>r.Text("service")).Distinct().SequenceEqual(["order"]),
            "expected current order test fixture");
        var policy=Source(Path.Combine(root,"delegation.json"));
        var docs=Catalog.Render(root);
        Catalog.Verify(root,archive);
        Catalog.CheckWorkloadBindings(docs,data);
        var expected=LabEvidence.Digests(images);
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
                        Require(route.Split("__PUBLIC_JWKS__").Length==2 && route.Split("https://delegation.internal").Length==2 &&
                            route.Split("https://gateway.internal/mcp").Length==2 &&
                            route.Split("https://mcp.example.invalid/mcp").Length==2,"unexpected router configuration");
                        config["route.yaml"]=route.Replace("__PUBLIC_JWKS__","__INTERNAL_PUBLIC_KEYS__");
                        routes++;
                    }
                    if (config.ContainsKey("delegation.json")) { config["delegation.json"]=policy; policies++; }
                    if (config.ContainsKey("PERMITS_PER_MINUTE"))
                    {
                        config["AUTH_MODE"]="Keycloak";
                        Require(config.Text("RENEW_SESSIONS")=="true" && config.Text("IDENTITY_GUARD")=="true","unexpected session settings");
                    }
                    break;
                case "Deployment":
                    Require(pods.Add(name),"duplicate deployment");
                    var spec=item.Obj("spec");
                    if (name!="gateway")
                    {
                        spec["strategy"]=ObjOf(new {type="Recreate"});
                        spec["replicas"]=name=="delegation"?2:1;
                    }
                    var pod=spec.Obj("template").Obj("spec");
                    Require(!pod["automountServiceAccountToken"]!.GetValue<bool>() && !pod.ContainsKey("initContainers"),"unexpected pod privileges");
                    pod["terminationGracePeriodSeconds"]=5;
                    foreach (var container in pod.Items("containers"))
                    {
                        var key=container.Text("name");
                        var image=LabEvidence.ImageKey(key);
                        Require(container.Text("image").EndsWith("@"+expected.Text(image),StringComparison.Ordinal),"template image mismatch");
                        var managed=key is "order" or "generic" or "delegation";
                        var replacement=images.Text(image);
                        if (managed) Require(!container.ContainsKey("command") &&
                            container.Items("volumeMounts").All(v=>v.Text("mountPath")!="/app"),"unexpected application overlay");
                        container["image"]=replacement;
                        container["imagePullPolicy"]="IfNotPresent";
                        container.Obj("securityContext")["runAsUser"]=1654;
                        if (key=="postgrest") ColdStart.BindPostgrestReadiness(container);
                        if (!managed) continue;
                        if (key=="delegation")
                        {
                            Require(container.Items("env").Single(e=>e.Text("name")=="CATALOG_FILE").Text("value")=="/catalog/delegation.json" &&
                                pod.Items("volumes").Any(v=>v.Text("name")=="catalog-live" &&
                                    v.Obj("configMap").Text("name")=="catalog-live"),"wrong governed catalog volume");
                            Configure(profile,container);
                        }
                        container["env"]!.AsArray().Add(ObjOf(new {name="DOTNET_PROCESSOR_COUNT",value="2"}));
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
        resources.Add(ObjOf(new {apiVersion="v1",kind="ConfigMap",metadata=new {name="catalog-approval"},data=new {environment=profile+"-isolated"}}));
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
        if (profile!="m0") Set("DELEGATED_CLIENT","mcp-pat-agent");
        Set("EVENTS_CLIENT","mcp-events");
        Secret("events-reader");
        Secret("internal-signing");
        Set("GATEWAY_SIGNING_KID","lab-1");
        if (profile is "m0" or "m1") return;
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
        Set("OAUTH_DISCOVERY_ENABLED","true");
        Set("OAUTH_ADDITIONAL_CLIENTS","mcp-native");
    }
}
