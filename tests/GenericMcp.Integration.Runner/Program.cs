using System.Diagnostics;
using System.Text.Json.Nodes;
using static Canonical;

// Only use synthetic review data. No operation accepts an operator database or deploys a resource.
if (args is ["interrupt-fixture"])
{
    // Child of CheckCompetition only. Never accept a database path or open an existing journal.
    if (!Path.GetFileName(Environment.CurrentDirectory).StartsWith("mcp-rehearsal-",StringComparison.Ordinal) ||
        !Console.IsInputRedirected) return 2;
    const string db="interrupted.db";
    using (File.Open(db,FileMode.CreateNew)) { }
    var begin=Parse(await Console.In.ReadToEndAsync());
    using var isolated=new Ledger(db);
    isolated.Run(new()
    {
        ["action"]="migrate", ["approval"]="offline-rehearsal",
        ["observed"]=begin["observed"]!.DeepClone(), ["objects"]=begin["objects"]!.DeepClone()
    });
    isolated.Run(begin);
    // Simulate a writer exiting after the durable decision, without Dispose or reconciliation.
    Environment.Exit(73);
}
if (args is ["containers"] or ["containers", _] or ["phase1", _])
{
    try
    {
        var output=args[0]=="phase1" ? ContainerLab.Phase1(args[1]) : ContainerLab.Preflight(args.ElementAtOrDefault(1));
        Console.WriteLine(Encode(output));
        return 0;
    }
    catch (Exception)
    {
        Console.Error.WriteLine("Invalid or missing offline container inputs.");
        return 1;
    }
}
if (args is ["verify", _, _, _] or ["verify", _, _, _, "--b15-only"])
{
    try { Console.WriteLine(Encode(Receipts.Verify(args[1],args[2],args[3],args.Length==5))); return 0; }
    catch (Exception error)
    {
        Console.Error.WriteLine(error is InvalidDataException ? error.Message : "Incomplete or invalid governance evidence");
        return 1;
    }
}
if (args is not (["rehearse", _] or ["rehearse", _, "--compare-node"] or ["rehearse", _, "--compare-node", "--compare-python", _]))
{
    Console.Error.WriteLine("Usage: GenericMcp.Integration.Runner containers [ARTIFACTS] | phase1 DIR | rehearse review.json [--compare-node [--compare-python PYTHON]] | verify ROOT BUILDS FEED [--b15-only]");
    return 2;
}
var file = Path.GetFullPath(args[1]);
var report = Read(file);
Delivery.Review(file,report);
var temp = Directory.CreateTempSubdirectory("mcp-rehearsal-");
try
{
    var db = Path.Combine(temp.FullName,"trial.db");
    var old = Path.Combine(temp.FullName,"legacy.db");
    using var ledger = new Ledger(db);
    var images = new[]{"a","b"}.Select(k => "registry.example.invalid/mcp/order@sha256:" + Digest(k)).ToArray();
    JsonObject? live = null;
    foreach (var stage in report.Obj("profiles").Items("business"))
    {
        var original = stage.Obj("plan");
        var record = original.Obj("record");
        int revision = record.Number("revision");
        var sdk = new JsonObject();
        foreach (var workload in original.Obj("identity").Items("workloads"))
        {
            var name = workload.Text("name");
            sdk.Add(name,Digest(name));
        }
        var request = new JsonObject
        {
            ["directory"]=Path.Combine(Path.GetDirectoryName(file)!,"business",$"r{revision}"),
            ["manifest"]=record.Text("manifestSha256"), ["environment"]=record.Text("environment"),
            ["epoch"]=revision, ["sdk"]=sdk
        };
        var initial = await Render(request);
        var archive = initial.Obj("state");
        Require(archive.Text("active") == record.Text("policySha256"),"policy digest drift");
        JsonObject Run(string action, JsonObject input)
        {
            input.Add("action",action);
            input.Add("observed",live!["state"]!.DeepClone());
            input.Add("objects",live["objects"]!.DeepClone());
            var result = ledger.Run(input);
            // Exercise the public protocols on separate journals. Cross-read the committed
            // states after every transition, including the unresolved pending interval.
            if (args.Length == 5)
            {
                Require(JsonNode.DeepEquals(result,Legacy(old,input)),action+" disagrees with Python");
                var status = new JsonObject { ["action"]="status" };
                var head = ledger.Run(status);
                using var reader = new Ledger(old);
                Require(JsonNode.DeepEquals(head,reader.Run(status)) && JsonNode.DeepEquals(head,Legacy(db,status)),
                    "journal read-back disagreement");
            }
            return result;
        }
        async Task Apply(JsonObject proposed)
        {
            var plan = proposed.Obj("plan");
            var begin = new JsonObject { ["plan"]=plan.DeepClone(), ["approval"]="offline-rehearsal", ["approvedId"]=proposed.Text("id") };
            if (plan.Text("kind") == "platform") begin["candidateObjects"] = initial["objects"]!.DeepClone();
            else
            {
                // Offline Kustomize output has no Kubernetes-assigned metadata. Supply it on a
                // detached snapshot so the public begin command can exercise patch preconditions.
                live = live!.DeepClone().AsObject();
                var deployment = live.Items("objects").Single(o => o.Text("kind")=="Deployment" && o.Obj("metadata").Text("name")=="order");
                deployment.Obj("metadata")["uid"] = "offline-order";
                deployment.Obj("metadata")["resourceVersion"] = plan.Number("seq").ToString();
                begin["deployment"] = deployment.DeepClone();
            }
            var wrong = begin.DeepClone().AsObject();
            wrong["approvedId"]=Digest("not-approved");
            try
            {
                Run("begin",wrong);
                throw new InvalidOperationException("accepted wrong approval");
            }
            catch (InvalidDataException e) when (e.Message=="approval or plan mismatch") { }
            if (plan.Number("seq")==2)
                await CheckCompetition(db,Path.Combine(temp.FullName,"competition.db"),begin,live!);
            var approved = Run("begin",begin);
            Require((approved["patch"] == null) == (plan.Text("kind")=="platform"),"unexpected patch");
            Require(Run("reconcile",new() { ["id"]=approved.Text("id") }).Text("status")=="not-applied","pending state");
            live = await Render(request,approved.Obj("after"));
            Require(Run("reconcile",new(){ ["id"]=approved.Text("id"), ["receipt"]=live.Text("renderedSha256") }).Text("status")=="active","receipt");
        }

        if (revision == 1)
        {
            live = initial;
            Run("migrate",new() { ["approval"]="offline-rehearsal" });
            foreach (int index in new[]{0,1,0})
            {
                var candidate = new JsonObject { ["service"]="order", ["image"]=images[index], ["commit"]=report.Text("sourceBase"),
                    ["version"]=index.ToString(), ["evidence"]=Digest(images[index]) };
                if (ledger.Run(new() { ["action"]="status" }).Obj("active").Number("seq")==3) candidate["rollback"]=2;
                await Apply(Run("propose", new() { ["candidate"]=candidate }));
            }
            Require(ledger.Run(new(){["action"]="status"}).Obj("active").Number("seq")==4 && live.Obj("state").Number("epoch")==1,"rollback failed");
        }
        else
        {
            Require(live!=null,"missing first revision");
            await Apply(Run("platform",new()
            {
                ["candidate"]=new JsonObject { ["candidate"]=archive.DeepClone(), ["evidence"]=original.Text("planSha256") },
                ["candidateObjects"]=initial["objects"]!.DeepClone()
            }));
        }
        var state = live!.Obj("state");
        Require(state.Obj("services").Obj("order").Text("image")==images[0] &&
            state.Obj("services").Select(x=>x.Key).ToHashSet().SetEquals(sdk.Select(x=>x.Key)) &&
            state.Text("manifest")==request.Text("manifest"),"composition mismatch");
        Require(JsonNode.DeepEquals(await Render(request),initial),"archived bundle mutated");
        Console.WriteLine($"PASS revision {revision} sequence {ledger.Run(new(){["action"]="status"}).Obj("active").Number("seq")}");
    }
    Require(live != null, "missing review stages");
    return 0;
}
finally { temp.Delete(true); }

static async Task CheckCompetition(string source,string path,JsonObject begin,JsonObject observed)
{
    // This disposable journal has no active transactions and only one writer at backup time.
    using (var original=new Microsoft.Data.Sqlite.SqliteConnection(
        new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource=source,Pooling=false }.ToString()))
    using (var copy=new Microsoft.Data.Sqlite.SqliteConnection(
        new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource=path,Pooling=false }.ToString()))
    {
        original.Open();
        copy.Open();
        original.BackupDatabase(copy);
    }
    var request=begin.DeepClone().AsObject();
    request["action"]="begin";
    request["observed"]=observed["state"]!.DeepClone();
    request["objects"]=observed["objects"]!.DeepClone();
    var json=Encode(request);
    var go=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<bool> Start()
    {
        using var contender=new Ledger(path);
        var input=Parse(json);
        await go.Task;
        try { contender.Run(input); return true; }
        catch (InvalidDataException e) when (e.Message=="pending or stale observation") { return false; }
    }
    var attempts=new[] { Start(),Start() };
    go.SetResult();
    Require((await Task.WhenAll(attempts)).Count(success=>success)==1,"expected exactly one pending release");
    using var reopened=new Ledger(path);
    var head=reopened.Run(new() { ["action"]="status" });
    Require(head["active"]==null && Digest(head["pending"])==begin.Text("approvedId"),"pending release lost across reopen");
    var check=new JsonObject
    {
        ["action"]="reconcile",["id"]=begin.Text("approvedId"),
        ["observed"]=observed["state"]!.DeepClone(),["objects"]=observed["objects"]!.DeepClone()
    };
    Require(reopened.Run(check).Text("status")=="not-applied","unapplied plan must remain pending");

    var info=new ProcessStartInfo("dotnet")
    {
        UseShellExecute=false, RedirectStandardInput=true, WorkingDirectory=Path.GetDirectoryName(path)!,
        StandardInputEncoding=new System.Text.UTF8Encoding(false)
    };
    info.ArgumentList.Add(typeof(Receipts).Assembly.Location);
    info.ArgumentList.Add("interrupt-fixture");
    using var child=Process.Start(info)!;
    using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        await child.StandardInput.WriteAsync(json.AsMemory(),deadline.Token);
        child.StandardInput.Close();
        await child.WaitForExitAsync(deadline.Token);
    }
    finally
    {
        if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); }
    }
    Require(child.ExitCode==73,"interruption fixture did not reach the pending decision");
    using var recovered=new Ledger(Path.Combine(info.WorkingDirectory,"interrupted.db"));
    Require(JsonNode.DeepEquals(head,recovered.Run(new() { ["action"]="status" })) &&
        recovered.Run(check).Text("status")=="not-applied","pending state lost after writer exit");
    try { recovered.Run(Parse(json)); throw new InvalidOperationException("duplicate writer after restart"); }
    catch (InvalidDataException e) when (e.Message=="pending or stale observation") { }
}

JsonObject Legacy(string path, JsonObject input)
{
    var info = new ProcessStartInfo(args[4])
    {
        RedirectStandardInput=true, RedirectStandardOutput=true, UseShellExecute=false,
        StandardInputEncoding=new System.Text.UTF8Encoding(false)
    };
    info.ArgumentList.Add("-X");
    info.ArgumentList.Add("utf8");
    info.ArgumentList.Add(Path.GetFullPath("tools/business_release.py"));
    info.ArgumentList.Add(path);
    using var process = Process.Start(info)!;
    var output = process.StandardOutput.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try
    {
        process.StandardInput.WriteAsync(Encode(input).AsMemory(),timeout.Token).GetAwaiter().GetResult();
        process.StandardInput.Close();
        process.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException) { process.Kill(true); throw; }
    Require(process.ExitCode==0,"legacy journal comparison failed");
    return Parse(output.GetAwaiter().GetResult());
}

async Task<JsonObject> Render(JsonObject input, JsonObject? approved=null)
{
    var rendered = Catalog.Implementation(input,approved);
    if (args.Length == 2) return rendered;
    // During transition the existing offline renderer remains the independent comparison source.
    var info = new ProcessStartInfo("node") { RedirectStandardOutput=true, UseShellExecute=false };
    info.ArgumentList.Add(Path.GetFullPath("tools/GenericMcp.Catalog/implementation.mjs"));
    foreach (var (name, data) in new[] { ("request.json",input), ("approved.json",approved) })
    {
        if (data == null) continue;
        var path = Path.Combine(temp.FullName,name);
        File.WriteAllText(path,Encode(data));
        info.ArgumentList.Add(path);
    }
    using var process = Process.Start(info)!;
    var stdout = process.StandardOutput.ReadToEndAsync();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    try { await process.WaitForExitAsync(timeout.Token); }
    catch (OperationCanceledException) { process.Kill(true); throw; }
    Require(process.ExitCode==0,"renderer failed");
    var result = Parse(await stdout);
    Observation.Live(result.Obj("state"),result["objects"]!.AsArray());
    Require(JsonNode.DeepEquals(rendered,result),"C# and Node renderers disagree");
    return rendered;
}
