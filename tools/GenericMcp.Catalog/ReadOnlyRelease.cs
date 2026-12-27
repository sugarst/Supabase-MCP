using System.Text.Json.Nodes;
using static Candidate;
using static Canonical;

// Rebuild all frozen bytes from the registry and reviewed templates before comparing the archive.
internal static class ReadOnlyRelease
{
    internal static Dictionary<string,string> Compile(JsonObject registry)
    {
        var releaseId=registry.Text("profile");
        var entryScope=registry.Text("entryScope");
        var services=registry.Obj("services");
        var scopes=services.ToDictionary(p=>p.Key,p=>p.Value!.Text("gatewayScope"));
        var business=scopes.Keys.Where(k=>k!="generic").Single();
        var workload=services.Obj(business);
        var audience=workload.Text("audience");
        var scope=scopes[business];
        Require(entryScope=="generic.read" && services.Obj("generic").Obj("requiredClaims").Count==0 &&
            audience==business+"-mcp" && scope.StartsWith(business+".",StringComparison.Ordinal) &&
            JsonNode.DeepEquals(workload["requiredClaims"],Parse("""{"pilot":"enabled"}""")),"unsupported v1 workload");
        var entries=registry.Items("tools").OrderBy(t=>t.Text("publicName"),StringComparer.Ordinal).ToArray();
        var projection=entries.Single(t=>t.Text("publicName")=="generic__describe_table").Obj("sample").Obj("result");
        var columns=projection.Items("Columns").Select(c=>c.Text("Name"));
        var tools=new JsonObject();
        var direct=new JsonArray();
        var rules=new JsonArray();
        var operations=new JsonObject();
        foreach (var item in entries)
        {
            var tool=item.Text("publicName");
            var sdk=item.Obj("sdk");
            tools.Add(tool,sdk.DeepClone());
            if (item["delegation"] is JsonObject d)
            {
                rules.Add(ObjOf(new {service=business,audience,tool,scope,from=d.Text("from"),target=d.Text("target"),
                    to=d.Text("to"),workloadKeyRef="WORKLOAD_KEY"}));
                continue;
            }
            var resource=item.Text("resource");
            var operation=item.Text("operation");
            var descriptor=ObjOf(new {tool,resource,operation,scopes=new[]{entryScope}});
            if (operation=="row.get") descriptor["key"]=sdk["inputSchema"]!["required"]![0]!.DeepClone();
            direct.Add(descriptor);
            if (operation=="metadata") continue;
            Require(projection.Text("Schema")=="public" && resource=="public."+projection.Text("Name"),"missing projection");
            operations.Add(operation,new JsonArray("role:authenticated"));
        }
        var tables=new JsonObject { [projection.Text("Name")]=ObjOf(new {columns,metadataScopes=new[]{"role:authenticated"},operations}) };
        var files=new Dictionary<string,string>
        {
            ["delegation.json"]=Pretty(new {releaseId,entryScope,direct,rules}),
            ["generic.json"]=Pretty(new {releaseId,tables,views=new JsonObject()}),
            ["workbuddy.json"]=Pretty(new {releaseId,scopes=new[]{"openid",scope},tools=tools.Select(p=>p.Key),
                retryOnSession404=entries.Where(t=>t["retryOnSession404"]!.GetValue<bool>()).Select(t=>t.Text("publicName"))}),
            ["identity-plan.json"]=Pretty(new {releaseId,client="desktop",defaultScopes=new[]{entryScope},optionalScopes=new[]{scope},
                resource=new[]{"https://mcp.example.invalid/mcp"},exchangeOnly=new[]{new {audience,scope,requiredClaims=workload["requiredClaims"]}}})
        };
        Manifests.Route(files,scopes,tools,scopes.Values.Order(StringComparer.Ordinal).ToArray());
        files.Add("policies.yaml",Manifests.Policies([business]));
        files.Add("kustomization.yaml",Manifests.Shadow(files));
        files.Add("manifest.json",Pretty(new {releaseId,registrySha256=Digest(registry),sha256=files.ToDictionary(p=>p.Key,p=>Sha(p.Value))}));
        return files;
    }
}
