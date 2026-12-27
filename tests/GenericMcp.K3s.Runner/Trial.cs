using System.Text.Json.Nodes;
using static Canonical;
using static Candidate;

// Read a previously approved export. Generated files and the ledger never enter that tree.
internal static class Trial
{
    internal static JsonObject Run(string directory,string hash)
    {
        directory=Path.GetFullPath(directory);
        Stage.Verify(directory,hash);
        var root=Environment.CurrentDirectory;
        var prior=Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT");
        var work=Directory.CreateTempSubdirectory("mcp-trial-");
        try
        {
            Environment.CurrentDirectory=directory;
            var input=Path.Combine(directory,"artifacts","m4");
            var source=Read(Path.Combine(input,"source.json"));
            var data=Read(Path.Combine(input,"lifecycle.json"));
            foreach (var file in new[]{"images","refs","proofs","locks","lifecycle"})
                File.Copy(Path.Combine(input,file+".json"),Path.Combine(work.FullName,file+".json"));
            File.WriteAllText(Path.Combine(work.FullName,"owner.json"),
                """{"name":"mcp-verify-m4-00000000","uid":"offline-only"}""");
            Environment.SetEnvironmentVariable("MCP_CATALOG_OUTPUT",Path.Combine(input,"evidence"));
            Governed.Generate(work.FullName,source.Text("platform"),"partners",true,TextWriter.Null);
            var history=Exercise(work.FullName,data);
            Stage.Verify(directory,hash);
            return ObjOf(new {offlineOnly=true,stage=hash,steps=history});
        }
        finally
        {
            Environment.CurrentDirectory=root;
            Environment.SetEnvironmentVariable("MCP_CATALOG_OUTPUT",prior);
            work.Delete(true);
        }
    }

    internal static void CheckPatch(JsonObject deployment,JsonObject approved,string service)
    {
        var containers=deployment.Obj("spec").Obj("template").Obj("spec").Items("containers").ToList();
        var before=containers.Single(c=>c.Text("name")==service);
        var path=$"/spec/template/spec/containers/{containers.IndexOf(before)}/";
        var metadata=deployment.Obj("metadata");
        var after=approved.Obj("after").Obj("services").Obj(service);
        var expected=new[]
        {
            new {op="test",path="/metadata/uid",value=metadata.Text("uid")},
            new {op="test",path="/metadata/resourceVersion",value=metadata.Text("resourceVersion")},
            new {op="test",path=path+"name",value=service},
            new {op="test",path=path+"image",value=before.Text("image")},
            new {op="replace",path=path+"image",value=after.Text("image")}
        };
        Require(JsonNode.DeepEquals(approved["patch"],System.Text.Json.JsonSerializer.SerializeToNode(expected)),
            "patch exceeds approved scope");
    }

    private static JsonArray Exercise(string directory,JsonObject data)
    {
        using var ledger=new Ledger(":memory:");
        var history=new JsonArray();
        var workloads=data["workloads"]?.AsObject() ?? new JsonObject { [data.Obj("case").Text("service")]=data["builds"]!.DeepClone() };
        JsonObject? live=null;
        JsonObject Status()=>ledger.Run(new() {["action"]="status"});
        JsonObject Run(string action,JsonObject request)
        {
            request.Add("action",action);
            request.Add("observed",live!["state"]!.DeepClone());
            request.Add("objects",live["objects"]!.DeepClone());
            return ledger.Run(request);
        }

        foreach (var release in data.Obj("registry").Items("releases"))
        {
            var revision=release.Number("revision");
            var row=Read(Path.Combine(directory,$"plan-{revision}.json"));
            var archive=row.Obj("archive");
            var initial=Catalog.Implementation(archive);
            Require(JsonNode.DeepEquals(initial["state"],row["state"]) && initial.Text("renderedSha256")==row.Text("renderedSha256"),
                "archive changed during trial");
            void Apply(JsonObject proposal)
            {
                var plan=proposal.Obj("plan");
                var begin=ObjOf(new {plan,approval="offline-only",approvedId=proposal.Text("id")});
                var platform=plan.Text("kind")=="platform";
                if (platform) begin.Add("candidateObjects",initial["objects"]!.DeepClone());
                else
                {
                    var deployment=live!.Items("objects").Single(o=>o.Text("kind")=="Deployment" &&
                        o.Obj("metadata").Text("name")==plan.Text("service"));
                    deployment.Obj("metadata")["uid"]="trial-"+plan.Text("service");
                    deployment.Obj("metadata")["resourceVersion"]=plan.Number("seq").ToString();
                    begin["deployment"]=deployment.DeepClone();
                }
                var approved=Run("begin",begin);
                var id=approved.Text("id");
                Require((approved["patch"]==null)==platform && Digest(Status()["pending"])==id &&
                    Run("reconcile",ObjOf(new {id})).Text("status")=="not-applied","lost pending state");
                if (!platform) CheckPatch(begin.Obj("deployment"),approved,plan.Text("service"));
                live=Catalog.Implementation(archive,approved.Obj("after"));
                Require(Run("reconcile",ObjOf(new {id,receipt=live.Text("renderedSha256")})).Text("status")=="active" &&
                    Status()["pending"]==null,"incomplete reconciliation");
                history.Add(ObjOf(new {revision,action=plan.Text("kind"),sequence=plan.Number("seq")}));
            }
            if (live==null)
            {
                live=initial;
                Run("initialize",ObjOf(new {approval="offline-only"}));
                history.Add(ObjOf(new {revision,action="initialize",sequence=1}));
            }
            else Apply(Run("platform",ObjOf(new {candidate=new {candidate=initial["state"],evidence=row.Obj("plan").Text("planSha256")},
                candidateObjects=initial["objects"]})));

            var services=live.Obj("state").Obj("services");
            Require(services.Select(p=>p.Key).ToHashSet().SetEquals(Strings(release["services"]!)),"retirement failed");
            foreach (var (service,builds) in workloads)
            {
                if (!services.ContainsKey(service)) continue;
                var versions=builds!.AsArray();
                var original=live.Obj("state").DeepClone();
                // The offline renderer uses a synthetic registry. Restore the exact prior
                // reference, after binding its digest to the approved build A.
                var baseline=services.Obj(service).Text("image");
                Require(baseline.Split('@')[1]==versions[0]!.Text("image").Split('@')[1],"wrong initial build");
                if (versions.Count==1) continue;
                var start=Status().Obj("active").Number("seq");
                foreach (var index in new[]{1,0})
                {
                    var build=versions[index]!;
                    var candidate=ObjOf(new {service,image=index==0?baseline:build.Text("image"),commit=build.Text("commit"),
                        version="trial-"+index,evidence=Digest(build)});
                    if (index==0) candidate["rollback"]=start;
                    Apply(Run("propose",ObjOf(new {candidate})));
                    foreach (var (other,state) in services)
                        if (other!=service) Require(JsonNode.DeepEquals(state,live["state"]!["services"]![other]),"unrelated service changed");
                }
                Require(JsonNode.DeepEquals(original,live["state"]),"rollback drift");
            }
        }
        Require(live!.Obj("state").Obj("services").Count==1 && live!["state"]!["services"]!["order"]!=null,"missing final withdrawal");
        return history;
    }
}
