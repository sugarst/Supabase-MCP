using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

// Reproduce the synthetic M4 sequence. No credentials, network, SQL execution or cluster writes.
internal static class Governed
{
    internal static void Generate(string output,string commit,string profile,bool lifecycle,TextWriter? log=null)
    {
        Require(Regex.IsMatch(commit,@"\A[0-9a-f]{40}\z") && profile is "business" or "partners" &&
            (!lifecycle || profile=="partners"),"invalid lab input");
        var root=Path.GetFullPath(output);
        CheckDestination(root);
        JsonObject Load(string key)=>Read(Path.Combine(root,key+".json"));
        var owner=Load("owner");
        Require(Regex.IsMatch(owner.Text("name"),@"\Amcp-verify-m4-[a-f0-9]{8}\z") && !string.IsNullOrWhiteSpace(owner.Text("uid")),
            "expected a disposable M4 owner");
        var images=Load("images");
        var refs=Load("refs");
        var sdk=Load("locks");
        var proofs=Load("proofs");
        string Pin(string image)
        {
            Observation.Image(image);
            return image.Split('@')[1];
        }
        var required=new List<string>{"a","inventory","generic"};
        if (!lifecycle) required.Add("b");
        if (profile=="partners" && !lifecycle) required.Add("partner");
        foreach (var key in required)
            Require(Pin(refs.Text(key))==proofs.Obj(key).Text("digest") &&
                Regex.IsMatch(proofs.Obj(key).Text("commit"),@"\A[a-f0-9]{40}\z"),"unverified image proof");
        Require(JsonNode.DeepEquals(proofs["a"],proofs["order"]) && Pin(images.Text("delegation"))==proofs.Obj("delegation").Text("digest"),
            "wrong platform proof");
        if (!lifecycle)
        {
            var a=proofs.Obj("a");
            var b=proofs.Obj("b");
            var files=a.Obj("files");
            Require(a.Text("commit")!=b.Text("commit") && a.Text("digest")!=b.Text("digest") &&
                files.Select(p=>p.Key).ToHashSet().SetEquals(b.Obj("files").Select(p=>p.Key)) &&
                files.Where(p=>!JsonNode.DeepEquals(p.Value,b["files"]![p.Key])).Select(p=>p.Key).SequenceEqual(["OrderMcp.Domain.dll"]),
                "unexpected change between builds");
        }

        var pins=new JsonObject();
        foreach (var key in new[]{"generic","delegation","gateway","edge","postgrest","psql","inventory","order"})
            pins.Add(key,Pin(key switch
            {
                "generic" or "inventory"=>refs.Text(key), "order"=>refs.Text("a"),
                "gateway"=>images.Text("router"), "psql"=>images.Text("db"), _=>images.Text(key)
            }));
        var registry=Read("catalog/business/partners.v1.json");
        if (lifecycle)
        {
            var trial=Load("lifecycle");
            Require(JsonNode.DeepEquals(trial["registry"],registry),"changed registration");
            var services=trial["workloads"]?.AsObject() ?? new JsonObject { [trial.Obj("case").Text("service")]=trial["builds"]!.DeepClone() };
            foreach (var (name,versions) in services)
            {
                var initial=versions![0]!;
                var row=registry.Items("registrations").Single(r=>r.Text("service")==name);
                Require(initial.Text("lock")==sdk.Text(name) && row.Text("snapshotSha256")==initial.Text("snapshot"),"workload proof drift");
                pins.Add(name,Pin(initial.Text("image")));
            }
        }
        else if (profile=="partners") pins.Add("partner",Pin(refs.Text("partner")));

        var revisions=profile=="business"?[1,2,4]:registry.Items("releases").Select(r=>r.Number("revision")).ToArray();
        JsonObject? previous=null;
        const string environment="m4-isolated";
        var missing=false;
        for (var i=0;i<revisions.Length;i++)
        {
            var revision=revisions[i];
            var directory=Path.Combine(root,"r"+revision);
            var planPath=Path.Combine(root,$"plan-{revision}.json");
            if (profile=="business" && revision==4) pins["order"]=Pin(images.Text("order"));
            var visibility=revision==1?new JsonObject {["stock_items"]=true}:new JsonObject();
            var request=ObjOf(new {directory,revision,previous,environment,profile,visibility});
            var prior=File.Exists(planPath)?Read(planPath):null;
            if (prior!=null)
                Require(profile=="partners" && !lifecycle && !missing,"only an uninterrupted partner prefix can be resumed");
            else
            {
                missing=true;
                var build=new Business(profile,ReleasePlan.Evidence).Generate(pins).Single(r=>r.Number==revision);
                Write(directory,build.Files);
            }
            var plan=ReleasePlan.Build(request,pins,prior?.Obj("plan").Obj("record").Text("sourceCommit")??commit,false);
            var sql=ReleasePlan.Activation(plan,ObjOf(new {planSha256=plan.Text("planSha256"),
                businessApproval="lab-business-"+owner.Text("name"),dataApproval="lab-data-"+owner.Text("name")}));
            var manifest=plan.Obj("record").Text("manifestSha256");
            var locks=plan.Obj("identity").Items("workloads").ToDictionary(w=>w.Text("name"),w=>sdk.Text(w.Text("name")));
            var archive=ObjOf(new {directory,manifest,environment,epoch=i+1,sdk=locks});
            var result=Catalog.Implementation(archive);
            var state=result.Obj("state");
            Require(state.Text("active")==plan.Obj("record").Text("policySha256"),"policy mismatch");
            previous=ObjOf(new {directory,manifestSha256=manifest});
            var record=ObjOf(new {owner,archive,plan,sql,renderedSha256=result.Text("renderedSha256"),state});
            if (prior!=null) Require(JsonNode.DeepEquals(prior,record),"partner prefix drift");
            else
            {
                using var outputFile=new FileStream(planPath,FileMode.CreateNew);
                outputFile.Write(Encoding.UTF8.GetBytes(Pretty(record)));
            }
            (log??Console.Out).WriteLine($"PASS verified immutable platform archive {revision} {manifest}");
        }
    }
}
