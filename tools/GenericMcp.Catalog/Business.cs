using System.Text;
using System.Text.Json;
using GenericMcp.Core;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

internal sealed class Business
{
    internal sealed record Pair(string service,string tool,string path);
    internal sealed record Revision(int Number,Dictionary<string,string> Files);
    private sealed record Registration(string Scope,JsonObject Snapshot,JsonArray Rules);
    private readonly Dictionary<string,Registration> registrations=new(StringComparer.Ordinal);
    private readonly JsonObject contracts=new(), tables=new(), metadata=new();
    private readonly JsonArray direct=new();
    private readonly string directory;
    private readonly JsonObject? pins;
    private readonly JsonObject sequence;
    private readonly string releaseId;
    private const string Entry="generic.read";
    private const string Service="[a-z][a-z0-9]{0,23}";
    private const string Identifier="[a-z][a-z0-9_]{0,62}";
    private const string Tool="[a-z][a-z0-9_]{0,63}";
    private const string Scope=Service+@"\.[a-z]+";
    private static readonly string[] Reserved="generic gateway delegation entry cleanup routes nginx route policies kustomization postgrest psql edge constructor".Split();
    private static void Match(string text,string pattern) =>
        Require(Regex.IsMatch(text,@"\A"+pattern+@"\z",RegexOptions.CultureInvariant),"invalid registration identifier");
    private static void Fields(JsonObject obj,string fields) =>
        Require(obj.Select(p=>p.Key).ToHashSet().SetEquals(fields.Split()),"unexpected registration fields");
    private static void Distinct(string[] values) => Require(values.Length>0 && values.Distinct().Count()==values.Length,"empty or duplicate registration");
    private static JsonNode Approved(string file) => Decode(Source("catalog/business/"+file+".json"));
    private JsonNode Snapshot(string name,string? trusted=null)
    {
        var file=new FileInfo(Path.Combine(directory,name+".json"));
        Require(file.Exists && file.LinkTarget==null && file.Length<=1048576,"invalid business snapshot");
        var bytes=File.ReadAllBytes(file.FullName);
        if (trusted!=null) Require(Catalog.Hash(bytes)==trusted,"partner snapshot drift");
        var observed=Decode(new UTF8Encoding(false,true).GetString(bytes));
        if (pins!=null) Require(Catalog.Hash(bytes)==pins.Text(name+".json"),"unapproved SDK snapshot");
        else if (trusted==null)
        {
            var expected=Read("catalog/business/baseline.v1.json").Obj("snapshots");
            if (expected.ContainsKey(name+".json")) Require(Digest(observed)==expected.Text(name+".json"),"snapshot drift");
            Require(expected.ContainsKey(name+".json"),"unregistered SDK input");
        }
        return observed;
    }

    internal Business(string profile,string evidence,JsonObject? registrationFile=null)
    {
        directory=evidence;
        JsonObject input;
        if (registrationFile!=null)
        {
            Fields(registrationFile,"snapshots isolation registration");
            pins=registrationFile.Obj("snapshots");
            input=registrationFile.Obj("registration");
        }
        else
        {
            Require(profile is "inventory-only" or "business" or "partners","invalid profile");
            input=Approved(profile=="inventory-only" ? "inventory-only":"services").AsObject();
        }
        Fields(input,"contracts releases data");
        foreach (var item in Snapshot("discovery").AsArray())
        {
            var name=item!.Text("name");
            Require(name is "describe_table" or "list_tables" or "list_views","unexpected discovery tool");
            contracts.Add("generic__"+name,item!.DeepClone());
            direct.Add(ObjOf(new {tool="generic__"+name,resource="public",operation="metadata",scopes=new[]{Entry}}));
        }
        Require(direct.Count==3,"incomplete discovery profile");
        releaseId=Resources(input.Obj("data"));
        Observation.VerifySources();
        var isolation=registrationFile?.Obj("isolation") ?? Approved("isolation-services").AsObject();
        foreach (var registration in input.Items("contracts")) Register(registration,isolation,false);
        if (pins!=null)
        {
            var expected=input.Obj("data").Items("resources").Where(r=>r.ContainsKey("snapshot")).Select(r=>r.Text("snapshot"))
                .Concat(registrations.Keys).Append("discovery").Select(n=>n+".json").ToArray();
            Distinct(expected);
            Require(pins.Select(p=>p.Key).ToHashSet().SetEquals(expected) &&
                isolation.Select(p=>p.Key).ToHashSet().SetEquals(registrations.Keys),"unexpected registration evidence");
        }
        sequence=input;
        if (profile=="partners")
        {
            sequence=Approved("partners.v1").AsObject();
            Fields(sequence,"version registrations releases");
            Require(sequence.Number("version")==1 && sequence.Items("registrations").Any(),"invalid partner registry");
            foreach (var registration in sequence.Items("registrations")) Register(registration,isolation,true);
        }
    }

    private string Resources(JsonObject data)
    {
        Fields(data,"profile resources");
        JsonObject profile;
        if (pins!=null) profile=data.Obj("profile");
        else
        {
            var file=data.Text("profile");
            Match(file,@"[a-z][a-z0-9.-]{0,70}\.json");
            profile=Read("catalog/"+file);
        }
        Fields(profile,"releaseId tables views");
        Match(profile.Text("releaseId"),@"[a-zA-Z0-9][a-zA-Z0-9._-]{0,95}");
        var resources=data.Items("resources").ToArray();
        if (resources.Length>0) Distinct(resources.Select(r=>r.Text("table")).ToArray());
        var snapshots = resources.Where(r=>r.ContainsKey("snapshot")).Select(r=>r.Text("snapshot")).ToArray();
        if (snapshots.Length>0) Distinct(snapshots);
        Require(profile.Obj("views").Count==0 && resources.Length==profile.Obj("tables").Count,"incomplete resource registration");
        foreach (var item in resources)
        {
            Fields(item,item.ContainsKey("snapshot") ? "table snapshot read export" : "table read export");
            var table=item.Text("table");
            Match(table,Identifier);
            if (item.ContainsKey("snapshot")) Match(item.Text("snapshot"),Identifier);
            Require(table!="mcp_exposed_tables" && !tables.ContainsKey(table),"reserved or duplicate table");
            var read=item.Text("read");
            var export=item.Text("export");
            Match(read,Scope);
            Match(export,Scope);
            Require(read!=export || read==Entry,"read and export scopes must differ");
            var resource=profile.Obj("tables").Obj(table);
            Fields(resource,"columns shape metadataScopes operations");
            var columns=Strings(resource["columns"]!);
            var visible=Strings(resource["metadataScopes"]!);
            Distinct(columns);
            Distinct(visible);
            foreach (var column in columns) Match(column,Identifier);
            foreach (var scope in visible) Match(scope,Scope);
            Require(columns.Contains("id") && visible.Contains(Entry) && visible.Contains(read),"missing key or metadata permission");
            metadata.Add(table,resource["metadataScopes"]!.DeepClone());
            var operations=new JsonObject();
            var shape = resource.Obj("shape").Deserialize<ReadShape>(JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("missing column contract");
            shape.Validate(columns, resource.Obj("operations").Select(p=>p.Key));
            var evidence = item.ContainsKey("snapshot") ? Snapshot(item.Text("snapshot")) :
                new JsonArray(resource.Obj("operations").Select(p => (JsonNode)ObjOf(new
                {
                    operation = p.Key,
                    sdk = new { name = p.Key[4..]+"_"+table+(p.Key=="row.export"?"_csv":""),
                        inputSchema = shape.Arguments(p.Key), annotations = new { readOnlyHint = true } }
                })).ToArray());
            var rows=evidence as JsonArray;
            if (rows==null)
            {
                rows=new JsonArray();
                foreach (var sdk in evidence.Items("tools"))
                {
                    var binding=evidence.Obj("authorization").Obj(sdk.Text("name"));
                    if (binding.Text("operation")=="metadata") continue;
                    Require(binding.Text("resource")=="public."+table,"unexpected SDK resource");
                    rows.Add(ObjOf(new {operation=binding.Text("operation"),sdk}));
                }
            }
            Require(rows.Count>0,"empty resource");
            foreach (var observed in rows)
            {
                var op=observed!.Text("operation");
                Require(op is "row.get" or "row.list" or "row.count" or "row.export","invalid read operation");
                var sdk=observed!.Obj("sdk");
                var name=sdk.Text("name");
                Match(name,Tool);
                Require(name==op[4..]+"_"+table+(op=="row.export"?"_csv":"") &&
                    sdk["annotations"]!["readOnlyHint"]!.GetValue<bool>(),"unexpected read contract");
                var scopes=Strings(resource["operations"]![op]!);
                Distinct(scopes);
                foreach (var scope in scopes) Match(scope,Scope);
                Require(visible.All(scopes.Contains) && (op!="row.export" || scopes.Contains(export)),"scope bypass");
                var tool="generic__"+name;
                var rule=ObjOf(new {tool,operation=op,resource="public."+table,scopes});
                if (op=="row.get")
                {
                    var schema=sdk.Obj("inputSchema");
                    Require(Strings(schema["required"]!).SequenceEqual(["id"]) &&
                        schema.Obj("properties").Obj("id").Text("format")=="uuid","unexpected row key");
                    rule["key"]="id";
                }
                // Evidence verifies the binding. The published contract must match runtime discovery,
                // even if an old SDK fixture contains extra annotations or descriptions.
                var description = ObjOf(new { name, inputSchema = shape.Arguments(op), annotations = new { readOnlyHint = true } });
                contracts.Add(tool,description);
                direct.Add(rule);
                operations.Add(op,new JsonArray("role:authenticated"));
            }
            Require(operations.Count==resource.Obj("operations").Count && direct.Count<=128,"operation set mismatch");
            tables.Add(table,ObjOf(new {columns,metadataScopes=new[]{"role:authenticated"},operations,shape=resource["shape"]}));
        }
        return profile.Text("releaseId");
    }

    private void Register(JsonObject registration,JsonObject isolation,bool partner)
    {
        Fields(registration,partner?"service scope tools snapshotSha256":"service scope tools");
        var service=registration.Text("service");
        var scope=registration.Text("scope");
        Match(service,Service);
        Match(scope,Scope);
        Require(!Reserved.Contains(service) && !registrations.ContainsKey(service) && scope.StartsWith(service+".",StringComparison.Ordinal),
            "invalid service or scope");
        var unit=Regex.IsMatch(service,@"\A[a-z][a-z0-9]{0,18}unit[12]\z");
        Require(isolation.Text(service)==(unit?"tool-v1":"read-v1"),"unapproved isolation profile");
        var snapshot=Snapshot(service,partner?registration.Text("snapshotSha256"):null).AsObject();
        Require(JsonNode.DeepEquals(snapshot["workload"],ObjOf(new {service,scope})),"workload identity drift");
        var tools=registration.Items("tools").ToArray();
        Distinct(tools.Select(t=>t.Text("name")).ToArray());
        Require(snapshot.Items("tools").Count()==tools.Length && (!unit || tools.Length==1),"tool set mismatch");
        var rules=new JsonArray();
        foreach (var item in tools)
        {
            var table=item.ContainsKey("table");
            Fields(item,table?"name from target table":"name from target");
            var name=item.Text("name");
            var field=item.Text("from");
            var target=item.Text("target");
            Match(name,Tool);
            Match(field,"[A-Za-z][A-Za-z0-9_]{0,63}");
            Match(target,Tool);
            Require(!name.Contains("__") && !target.Contains("__"),"reserved tool prefix");
            var sdk=snapshot.Items("tools").Single(t=>t.Text("name")==name);
            var schema=sdk.Obj("inputSchema");
            var prop=schema.Obj("properties").Obj(field);
            var route=direct.Single(t=>t!.Text("tool")=="generic__"+target)!;
            Require(sdk["annotations"]!["readOnlyHint"]!.GetValue<bool>() && Strings(schema["required"]!).Contains(field)
                && prop.Text("type")=="string","unbound read argument");
            var to=table?"tableName":"id";
            var sample=snapshot.Obj("samples").Obj(name);
            var value=sample.Obj("arguments").Text(field);
            if (table)
                Require(target=="describe_table" && route.Text("operation")=="metadata" && value==item.Text("table") &&
                    metadata.ContainsKey(value),"unapproved metadata target");
            else
                Require(route.Text("operation")=="row.get" && route.Text("key")=="id" && prop.Text("format")=="uuid" &&
                    target=="get_"+route.Text("resource")[7..],"invalid row target");
            Require(value.Length>0 && JsonNode.DeepEquals(sample["lookup"],ObjOf(new {name=target,arguments=new JsonObject{[to]=value}})),
                "nested lookup drift");
            var boundTable = table ? value : route.Text("resource")[7..];
            Require(tables[boundTable]!["shape"]!["nested"]![service+"__"+name] is JsonArray,
                "missing business field projection");
            if (!table)
            {
                var shape = tables[boundTable]!.Obj("shape");
                var consumed = new JsonObject();
                foreach (var column in Strings(shape.Obj("nested")[service+"__"+name]!))
                    consumed.Add(column, shape.Obj("types").Text(column));
                Require(JsonNode.DeepEquals(consumed, sample["columns"]), "business projection differs from SDK facts");
            }
            var rule=ObjOf(new {service,audience=service+"-mcp",tool=service+"__"+name,scope,from=field,target,to});
            if (table) rule["table"]=value;
            rule["workloadKeyRef"]=service.ToUpperInvariant()+"_WORKLOAD_KEY";
            rules.Add(rule);
        }
        registrations.Add(service,new(scope,snapshot,rules));
    }

    internal IEnumerable<Revision> Generate(JsonObject? images)
    {
        var previous=new List<Pair>();
        var last=0;
        foreach (var stage in sequence.Items("releases"))
        {
            Fields(stage,"revision services");
            var revision=stage.Number("revision");
            Require(revision>last,"revision must increase");
            last=revision;
            var names=Strings(stage["services"]!).Order(StringComparer.Ordinal).ToArray();
            Require(names.Distinct().Count()==names.Length && names.All(registrations.ContainsKey),"unexpected release selection");
            var tools=contracts.DeepClone().AsObject();
            var pairs=new List<Pair>();
            var exchangeOnly=new JsonArray();
            var rules=new JsonArray();
            foreach (var name in names)
            {
                var registration=registrations[name];
                exchangeOnly.Add(ObjOf(new {audience=name+"-mcp",scope=registration.Scope,requiredClaims=new {pilot="enabled"}}));
                foreach (var rule in registration.Rules) rules.Add(rule!.DeepClone());
                foreach (var sdk in registration.Snapshot.Items("tools"))
                {
                    var tool=sdk.Text("name");
                    pairs.Add(new(name,tool,"/internal/"+name+"-audit/"+tool));
                    tools.Add(name+"__"+tool,sdk.DeepClone());
                }
            }
            var scopes=direct.SelectMany(t=>Strings(t!["scopes"]!)).Concat(metadata.SelectMany(p=>Strings(p.Value!)))
                .Concat(names.Select(n=>registrations[n].Scope)).Distinct().Order(StringComparer.Ordinal).ToArray();
            var optionalScopes=scopes.Where(s=>s!=Entry).ToArray();
            var id=releaseId+"-r"+revision;
            var retired=previous.Except(pairs).ToArray();
            previous=pairs;
            var directory=tools.Select(p=>p.Key).Order(StringComparer.Ordinal).ToArray();
            var workloads=names.Select(name=>new {name,certificate=name+"-tls",proof=name+"-proof",audit=pairs.Where(p=>p.service==name)});
            var isolation=Observation.Isolation(names);
            var files=new Dictionary<string,string>
            {
                ["delegation.json"]=Pretty(new {releaseId,entryScope=Entry,direct,metadata,revision,rules}),
                ["generic.json"]=Pretty(new {releaseId,tables,views=new JsonObject()}),
                ["contracts.json"]=Pretty(tools),
                ["identity-plan.json"]=Pretty(new {releaseId=id,client="desktop",defaultScopes=new[]{Entry},optionalScopes,
                    resource=new[]{"https://mcp.example.invalid/mcp"},exchangeOnly,workloads,retired}),
                ["workbuddy.json"]=Pretty(new {releaseId=id,scopes=optionalScopes.Prepend("openid"),tools=directory,retryOnSession404=directory}),
                ["prepare.sql"]=Audit(pairs,false), ["after-drain.sql"]=Audit(retired,true)
            };
            Observation.CatalogBudget(direct.Count, Encoding.UTF8.GetByteCount(files["generic.json"]),
                Encoding.UTF8.GetByteCount(files["delegation.json"]), Encoding.UTF8.GetByteCount(files["contracts.json"]));
            Manifests.Render(files,names,pairs,isolation,images);
            files.Add("manifest.json",Pretty(new {releaseId=id,sha256=files.ToDictionary(p=>p.Key,p=>Sha(p.Value))}));
            yield return new(revision,files);
        }
        Require(last>0,"empty release sequence");
    }

    private static string Audit(IEnumerable<Pair> pairs,bool remove) =>
        "begin;\n"+string.Concat(pairs.Select(p=>remove ?
            $"delete from mcp_private.audit_workloads where service='{p.service}' and tool='{p.tool}';\n":
            $"insert into mcp_private.audit_workloads(service,tool) values ('{p.service}','{p.tool}') on conflict (service,tool) do nothing;\n"))+"commit;\n";
}
