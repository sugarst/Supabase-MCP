using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// Inspect a data-only business bundle. Do not import or run any code from the applicant.
internal sealed class Lifecycle(string directory)
{
    private const string Hex = "[a-f0-9]{64}";
    private const string Id = "[a-z][a-z0-9_]{0,63}";
    private static readonly HashSet<string> Reserved = new(("generic gateway delegation entry cleanup routes nginx route policies kustomization " +
        "postgrest edge constructor order inventory client db auth api adapter kc router relay").Split(' '));
    private readonly JsonObject hashes = new();
    internal Dictionary<string,byte[]> Members { get; } = new(StringComparer.Ordinal);
    private static bool Match(string text,string pattern) => Regex.IsMatch(text,@"\A(?:"+pattern+@")\z");
    private static void Fields(JsonObject obj,string fields) =>
        Require(obj.Select(p=>p.Key).ToHashSet().SetEquals(fields.Split(' ')),"unexpected fields");
    private static string[] Strings(JsonObject obj,string key) => obj[key]!.AsArray().Select(n=>n!.GetValue<string>()).ToArray();
    private JsonObject Load(string file)
    {
        var info = new FileInfo(Path.Combine(directory,file));
        Require(info.Exists && info.LinkTarget==null && info.Length<=1048576,"invalid bundle member");
        var bytes=File.ReadAllBytes(info.FullName);
        Members.Add(file,bytes);
        hashes.Add(file,Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return Parse(new UTF8Encoding(false,true).GetString(bytes));
    }

    public JsonObject Inspect(string? approved)
    {
        Require(new DirectoryInfo(directory).LinkTarget==null,"linked input");
        var data = Load("acceptance.json");
        var name = data.Text("service");
        int version=data.Number("version");
        var units=version==2;
        Fields(data,units?"version service isolation revisions tools rule":"version service scope isolation revisions tools rule");
        Require(version is 1 or 2 && Match(name,units?"[a-z][a-z0-9]{0,18}":"[a-z][a-z0-9]{0,23}") && !Reserved.Contains(name),"invalid service");
        Require(units ? data.Text("isolation")=="tool-v1" : data.Text("isolation")=="read-v1" &&
            data.Text("scope")==name+".check","isolation or scope");
        var revisions=data["revisions"]!.AsArray().Select(r=>r!.GetValue<int>()).ToArray();
        Require(revisions.Length==3 && revisions[0]==1 && 1<revisions[1] && revisions[1]<revisions[2],"invalid revisions");
        var tools=data.Items("tools").ToArray();
        Require(tools.Length is 1 or 2 && tools.Select(t=>t.Text("name")).Distinct().Count()==tools.Length,"tool set");
        if (units) Require(tools.Length==2 && tools.Select(t=>t.Text("unit")).ToHashSet()
            .SetEquals([name+"unit1",name+"unit2"]),"expected two independent slots");
        var rule=data["rule"]?.AsObject();
        JsonObject? selected=null;
        if (rule!=null)
        {
            Fields(rule,tools.Length==1?"expected":"tool expected");
            selected=tools.Length==1 ? tools[0] : tools.Single(t=>(units?t.Text("unit"):name)+"__"+t.Text("name")==rule.Text("tool"));
            var expected=rule.Text("expected");
            Require(Match(expected,Id) && expected!=selected.Text("expected") && expected!=selected.Text("missing"),"indistinguishable rule");
            if (!units && tools.Length==2)
                Require(tools.Select(t=>t.Text("from")).Distinct(StringComparer.OrdinalIgnoreCase).Count()==2 &&
                    tools.All(t=>t.Obj("arguments").Count==0),"dual rule UUID binding");
        }
        var workloads=new JsonObject();
        var registrations=new JsonArray();
        var images=new HashSet<string>();
        foreach (var service in units ? tools.Select(t=>t.Text("unit")) : new[]{name})
        {
            var prefix=units?service+".":"";
            var sdk=Load(prefix+"sdk.json");
            var snapshot=hashes.Text(prefix+"sdk.json");
            var local=tools.Where(t=>!units || t.Text("unit")==service).ToArray();
            var change=selected!=null && local.Contains(selected);
            var sdkTools=sdk.Items("tools").ToArray();
            Require(JsonNode.DeepEquals(sdk["workload"],new JsonObject{["service"]=service,["scope"]=service+".check"}) &&
                sdkTools.Length==local.Length && sdk.Obj("samples").Count==local.Length,"SDK workload or tool set");
            var bindings=new JsonArray();
            foreach (var tool in local)
            {
                Fields(tool,(units?"unit ":"")+"name from target arguments expected missing");
                ValidateTool(tool,sdkTools.Single(t=>t.Text("name")==tool.Text("name")),sdk.Obj("samples").Obj(tool.Text("name")));
                bindings.Add(new JsonObject { ["name"]=tool.Text("name"),["from"]=tool.Text("from"),["target"]=tool.Text("target") });
            }
            registrations.Add(new JsonObject { ["service"]=service,["scope"]=service+".check",["snapshotSha256"]=snapshot,["tools"]=bindings });
            var a=Load(prefix+"a.json");
            var domain=Proof(a,snapshot,local,change,selected);
            var builds=new JsonArray(a);
            if (change)
            {
                var b=Load(prefix+"b.json");
                Proof(b,snapshot,local,true,selected);
                var task=Load("task.json");
                Rule(a,b,task,Load("verify.json"),domain,selected!,service,local.Length==2,units);
                builds.Add(b);
            }
            if (units) foreach (var build in builds)
                Require(images.Add(build!.Text("image").Split('@')[1]),"shared unit image");
            workloads.Add(service,builds);
        }
        Require(Directory.EnumerateFileSystemEntries(directory).Select(Path.GetFileName).ToHashSet()
            .SetEquals(hashes.Select(p=>p.Key)),"unexpected input files");
        string digest=Digest(hashes);
        Require(approved==null || approved==digest,"input differs from approval");
        var releases=new JsonArray();
        foreach (var revision in revisions)
        {
            var services=new JsonArray("order");
            if (revision==revisions[1]) foreach (var key in workloads.Select(p=>p.Key)) services.Add(key);
            releases.Add(new JsonObject { ["revision"]=revision, ["services"]=services });
        }
        return new JsonObject { ["case"]=data, ["sha256"]=digest, ["hashes"]=hashes,
            ["registry"]=new JsonObject{["version"]=1,["registrations"]=registrations,["releases"]=releases},
            [units?"workloads":"builds"]=units ? workloads : workloads[name]!.DeepClone() };
    }

    private static void ValidateTool(JsonObject tool,JsonObject sdk,JsonObject sample)
    {
        var source=tool.Text("from");
        var name=tool.Text("name");
        var target=tool.Text("target");
        static bool Parameter(string key) => key!="constructor" && Match(key,"[A-Za-z][A-Za-z0-9_]{0,63}");
        Require(Match(name,Id) && !name.Contains("__") && Parameter(source) && target is "get_orders" or "get_stock_items" &&
            Match(tool.Text("expected"),Id) && Match(tool.Text("missing"),Id) && tool.Text("expected")!=tool.Text("missing"),"tool fixture");
        var schema=sdk.Obj("inputSchema");
        var props=schema.Obj("properties");
        var required=Strings(schema,"required");
        Require(sdk.Obj("annotations")["readOnlyHint"]!.GetValue<bool>() && schema.Text("type")=="object" &&
            props.Obj(source).Text("type")=="string" && props.Obj(source).Text("format")=="uuid" &&
            required.Contains(source) && required.All(props.ContainsKey),"bound UUID required");
        var args=tool.Obj("arguments");
        Require(!args.ContainsKey(source) && args.Count+1==props.Count,"unsupported arguments");
        foreach (var (key,entry) in args)
        {
            var type=props.Obj(key);
            var n=entry!.GetValue<int>();
            Require(Parameter(key) && type.Text("type")=="integer" && n>0 &&
                n>=(type["minimum"]?.GetValue<int>()??1) && n<=(type["maximum"]?.GetValue<int>()??int.MaxValue),"unsupported integer fixture");
        }
        var example=sample.Obj("arguments");
        Require(example.Count==props.Count && props.All(p=>example.ContainsKey(p.Key)) &&
            JsonNode.DeepEquals(sample["lookup"],new JsonObject{["name"]=target,["arguments"]=new JsonObject{["id"]=example[source]?.DeepClone()}}),
            "SDK nested lookup drift");
    }

    private static string Proof(JsonObject proof,string snapshot,JsonObject[] tools,bool change,JsonObject? selected)
    {
        Fields(proof,"commit image lock snapshot files");
        Require(Match(proof.Text("commit"),"[0-9a-f]{40}") && Match(proof.Text("lock"),Hex) && proof.Text("snapshot")==snapshot &&
            Match(proof.Text("image"),"[a-zA-Z0-9._:-]+/[a-zA-Z0-9_./:-]+@sha256:"+Hex),"invalid proof");
        var files=proof.Obj("files");
        Require(files.All(p=>Match(p.Key,"[A-Za-z0-9][A-Za-z0-9_.-]*") && Match(files.Text(p.Key),"sha256:"+Hex)),"file inventory");
        var domains=files.Select(p=>p.Key).Where(k=>k.EndsWith(".Domain.dll",StringComparison.Ordinal)).ToArray();
        if (tools.Length==2 && (change || domains.Length!=1))
        {
            var host=files.Single(p=>p.Key.EndsWith(".Host.dll",StringComparison.Ordinal)).Key;
            var stem=host[..^".Host.dll".Length];
            Require(Match(stem,"[A-Za-z][A-Za-z0-9_]*") &&
                domains.ToHashSet().SetEquals(tools.Select(t=>stem+"_"+t.Text("name")+".Domain.dll")),"ambiguous domains");
            return change ? stem+"_"+selected!.Text("name")+".Domain.dll" : "";
        }
        Require(domains.Length==1 && files.ContainsKey(domains[0].Replace(".Domain.dll",".Host.dll")),"missing host or domain");
        return domains[0];
    }

    private void Rule(JsonObject a,JsonObject b,JsonObject task,JsonObject result,string domain,JsonObject tool,string service,bool multi,bool unit)
    {
        Fields(task,"specVersion taskId changeClass base service tool snapshot allowedFiles capabilities");
        Fields(result,"status code changes reason taskId taskHash commit snapshot");
        var before=a.Obj("files");
        var after=b.Obj("files");
        Require(a.Text("commit")!=b.Text("commit") && a.Text("image").Split('@')[1]!=b.Text("image").Split('@')[1] &&
            a.Text("lock")==b.Text("lock") && before.Count==after.Count && before.All(p=>after.ContainsKey(p.Key)) &&
            before.Where(p=>before.Text(p.Key)!=after.Text(p.Key)).Select(p=>p.Key).SequenceEqual([domain]),"only domain changes permitted");
        var capability=task.Items("capabilities").Single();
        Require(task.Text("specVersion")==(multi?"1.1":"1.0") && task.Text("changeClass")=="R" &&
            task.Text("base")==a.Text("commit") && task.Text("service")==service && task.Text("tool")==service+"__"+tool.Text("name") &&
            capability.Count==4 && capability.Text("target")==tool.Text("target") && capability.Text("from")==tool.Text("from") &&
            capability.Text("to")=="id" && capability.Number("maxCalls")==1,"wrong task");
        Require(result.Text("status")=="PASS" && result.Number("code")==0 && result.Text("commit")==b.Text("commit") &&
            result.Text("snapshot")==a.Text("snapshot") && task.Text("snapshot")==a.Text("snapshot") &&
            result.Text("taskId")==task.Text("taskId") && result.Text("taskHash")==hashes.Text("task.json"),"unbound CLI report");
        var allowed=Strings(task,"allowedFiles");
        var changes=Strings(result,"changes");
        var stem=Regex.Escape(domain[..^".Domain.dll".Length]);
        var source=stem+(multi||unit?@"\.Domain":@"\.(Domain|Tests)")+@"/[A-Za-z][A-Za-z0-9_]*\.cs";
        Require(Match(task.Text("taskId"),"[A-Za-z0-9_-]{1,64}") && allowed.Distinct().Count()==allowed.Length &&
            changes.Distinct().Count()==changes.Length && changes.All(allowed.Contains) && allowed.All(name=>Match(name,source)) &&
            changes.Any(file=>Match(file,stem+@"\.Domain/\w+\.cs")),"unapproved source change");
    }
}
