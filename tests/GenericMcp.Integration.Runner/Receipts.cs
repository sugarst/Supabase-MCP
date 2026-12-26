using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using static Canonical;
using static System.Text.Json.Nodes.JsonNode;

// Read only, including the ledger. Never use an externally supplied receipt as an instruction.
internal static class Receipts
{
    private static string Hash(string file)
    {
        using var stream=File.OpenRead(file);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    private static void Fault(JsonObject record,string fault,JsonObject platform,JsonObject images)
    {
        var after=platform.Obj("after");
        Require(record.Text("recovery")=="verified" && record.Text("fault")==fault &&
            record.Text("platform")==after.Text("platform") && DeepEquals(record["policy"],after["isolation"]) &&
            DeepEquals(record["runtimeImages"],images) && DeepEquals(record["businessPods"],platform["businessPods"]),"fault scope");
        var (tool,lookup)=fault=="order"?("check_order","get_orders"):("check_stock","get_stock_items");
        var metrics=record.Obj("metrics");
        var burst=metrics.Items("burst").ToArray();
        var waves=record["summary"]!.AsArray();
        Require(waves.Count==2 && burst.Length==16 && burst[8]["ms"]!.GetValue<double>()>=4000,"fault samples");
        for (int i=0;i<2;i++)
        {
            var outcomes=burst.Skip(8*i).Take(8).Select(r=>r.Text("outcome")).ToArray();
            Require(outcomes.Count(v=>v=="aborted")==1-i &&
                outcomes.All(v=>v=="aborted" || v.StartsWith("error-",StringComparison.Ordinal)),"burst outcomes");
            var entries=waves[i]!.AsArray().Select(e=>e!.AsObject()).ToArray();
            var counts=entries.ToDictionary(e=>(e.Text("service"),e.Text("tool"),e.Text("outcome")),e=>e.Number("n"));
            Require(entries.Length==3 && entries.All(e=>e.Number("n")==e.Number("traces")) &&
                counts[(fault,tool,"rate_limited")]==7 && counts[(fault,tool,"cancelled")]==1 &&
                counts[("generic",lookup,"cancelled")]==1,"audit trace counts");
        }
        foreach (var (key,percentile,limit) in new[]{("samples","readP95",500),("checks","controlP95",2000)})
        {
            var values=metrics[key]!.AsArray().Select(v=>v!.GetValue<double>()).Order().ToArray();
            Require(values.Length==20 && values[0]>0 && values[18]==metrics[percentile]!.GetValue<double>() && values[18]<=limit,"p95 budget");
        }
    }

    public static JsonObject Verify(string root,string builds,string feed,bool b15)
    {
        JsonObject Load(string file) => Read(Path.Combine(root,file+".json"));
        var packages=Read(Path.Combine(builds,"packages.json"));
        var files=Directory.GetFiles(feed,"*.nupkg");
        Require(packages.Count==9 && files.Length==9 && files.All(f=>packages.Text(Path.GetFileName(f))==Hash(f)),"feed drift");
        var refs=Load("refs");
        var proofs=Load("proofs");
        foreach (var key in new[]{"a","b","inventory"})
        {
            var proof=proofs.Obj(key);
            var published=Directory.GetFiles(Path.Combine(builds,key)).Where(f=>Path.GetFileName(f)!="web.config" &&
                !f.EndsWith(".staticwebassets.endpoints.json",StringComparison.Ordinal)).ToArray();
            Require(refs.Text(key).EndsWith("@"+proof.Text("digest"),StringComparison.Ordinal) &&
                proof.Text("commit")==File.ReadAllText(Path.Combine(builds,key+".commit")).Trim() &&
                proof.Obj("files").Count==published.Length && published.All(f=>proof.Obj("files").Text(Path.GetFileName(f))=="sha256:"+Hash(f)),"image proof");
        }
        var a=proofs.Obj("a").Obj("files");
        var b=proofs.Obj("b").Obj("files");
        Require(a.Count==b.Count && a.All(p=>b.ContainsKey(p.Key)) && a.Where(p=>a.Text(p.Key)!=b.Text(p.Key)).Select(p=>p.Key)
            .SequenceEqual(["OrderMcp.Domain.dll"]) && Hash(Path.Combine(builds,"evidence-a/order.json"))==
            Hash(Path.Combine(builds,"evidence-b/order.json")),"domain boundary");
        var locks=Load("locks");
        foreach (var (key,project) in new[]{("order","OrderMcp"),("inventory","InventoryMcp")})
            Require(locks.Text(key)==Hash(Path.Combine(builds,project,project+".Host","packages.lock.json")),"consumer lock drift");

        var owner=Load("plan-2").Obj("owner");
        var baseline=Load("access").Obj("baseline");
        Require(baseline.Number("revision")==2 && baseline.Number("epoch")==2 &&
            new[]{1,2,4}.All(r=>DeepEquals(Load("plan-"+r)["owner"],owner)),"initial ownership");
        Observation.State(baseline);
        var required=new List<string>{"roll","platform","isolation","isolation-inventory"};
        if (!b15) required.AddRange(["native","browser","audit-gap","race"]);
        Require(required.All(k=>Load(k).Text("namespace")==owner.Text("name")),"namespace mismatch");
        var images=Load("images");
        images["generic"]=refs.Text("generic");
        images["inventory"]=refs.Text("inventory");
        images["order"]=refs.Text("a");
        var observed=new JsonObject();
        foreach (var (name,_) in images) observed[name]=images.Text(name).Split('@')[1];
        Require(images.Count==11 && observed.Text("delegation")==proofs.Obj("delegation").Text("digest") &&
            observed.Text("generic")==proofs.Obj("generic").Text("digest"),"runtime image drift");
        var roll=Load("roll");
        var platform=Load("platform");
        var metrics=roll.Obj("metrics");
        var windows=roll.Items("windows").ToArray();
        Require(DeepEquals(roll["baseline"],baseline) && metrics.Number("orders")==8 && metrics.Number("stock")==8 &&
            windows.Select(w=>w.Text("stage")).SequenceEqual(["promote","rollback"]),"rollout samples");
        var rows=new JsonArray();
        var plans=new Dictionary<int,JsonObject>();
        string? previous=null;
        using (var db=new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource=Path.Combine(root,"rules.db"),Mode=SqliteOpenMode.ReadOnly,Pooling=false }.ToString()))
        {
            db.Open();
            using var command=db.CreateCommand();
            command.CommandText="SELECT seq,id,body,receipt FROM journal ORDER BY seq";
            using var reader=command.ExecuteReader();
            while (reader.Read())
            {
                var seq=reader.GetInt32(0);
                var id=reader.GetString(1);
                var body=reader.GetString(2);
                var receipt=reader.GetString(3);
                var plan=Canonical.Parse(body);
                Require(seq==plans.Count+1 && plan.Number("seq")==seq && Digest(plan)==id && receipt.Length==64 &&
                    plan["previous"]?.ToString()==previous && (seq==1 || DeepEquals(plan["before"],plans[seq-1]["after"])),"journal chain");
                rows.Add(new JsonArray(seq,id,body,receipt));
                plans.Add(seq,plan);
                previous=id;
            }
        }
        foreach (var (window,key) in windows.Zip(new[]{"b","a"}))
        {
            var sample=metrics.Items("samples").Single(s=>s.Text("phase")=="during-"+window.Text("stage"));
            double start=sample["start"]!.GetValue<double>(), elapsed=sample["elapsed"]!.GetValue<double>();
            Require(start>=window["start"]!.GetValue<double>() && elapsed>=0 && start+elapsed<=window["end"]!.GetValue<double>(),"rolling window");
            var plan=plans[window.Number("seq")];
            var expected=baseline.DeepClone().AsObject();
            expected.Obj("services").Obj("order")["image"]=refs.Text(key);
            Require(Digest(plan)==window.Text("plan") && plan.Text("evidence")==Digest(proofs[key]) &&
                plan.Text("commit")==proofs.Obj(key).Text("commit") && plan.Text("service")=="order" &&
                DeepEquals(plan["after"],expected),"rollout journal mismatch");
        }
        var after=platform.Obj("after");
        Observation.State(after);
        Require(DeepEquals(plans[windows[0].Number("seq")]["before"],baseline) &&
            plans[windows[1].Number("seq")].Text("kind")=="rollback" && plans[plans.Count].Text("kind")=="platform" &&
            previous==platform.Text("plan") && DeepEquals(plans[plans.Count]["after"],after) &&
            DeepEquals(after["services"],baseline["services"]) && after.Number("revision")==4 && after.Number("epoch")==3 &&
            after.Text("active")!=baseline.Text("active") &&
            Load("plan-4").Obj("state").Obj("services").Obj("order").Text("image").Split('@')[1]!=observed.Text("order") &&
            DeepEquals(platform["metrics"],Canonical.Parse("""{"old":403,"stale":409,"reauthorized":true,"revoked":401}""")),"platform transition");
        if (!b15)
        {
            var race=Load("race");
            var next=race["before"]!.DeepClone().AsObject();
            Require(next.Number("epoch")==3,"unexpected race epoch");
            next["epoch"]=4;
            var browser=Load("browser");
            var native=Load("native");
            Require(DeepEquals(next,race["after"]) && race.Obj("metrics").Number("blocked")==403 &&
                rows.All(row=>row![1]!.ToString()!=race.Text("rejected")) && Load("audit-gap").Obj("exception").Number("attempts")==1 &&
                !race.Obj("metrics")["patHint"]!.GetValue<bool>() && browser["stockCheck"]!.GetValue<bool>() &&
                browser.Number("stockRead")==403 && browser.Number("stockExport")==403 && native.Number("businessTraces")==4 &&
                native.Number("insufficientScope")==403 && DeepEquals(observed,native["runtimeImages"]) &&
                DeepEquals(observed,browser["runtimeImages"]),"identity or race checks");
        }
        Fault(Load("isolation"),"order",platform,observed);
        Fault(Load("isolation-inventory"),"inventory",platform,observed);
        var results=new JsonObject();
        foreach (var key in required.Concat(["access","proofs","locks"])) results[key]=Hash(Path.Combine(root,key+".json"));
        return new JsonObject { ["scope"]=b15?"B15":"full", ["owner"]=owner.DeepClone(), ["images"]=observed,
            ["packages"]=Digest(packages), ["journal"]=Digest(rows), ["results"]=results };
    }
}
