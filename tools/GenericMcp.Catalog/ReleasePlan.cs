using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;
using static Candidate;

internal static class ReleasePlan
{
    internal static string Evidence => Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") ?? "artifacts/catalog";

    private static string Git(params string[] args)
    {
        var info=new ProcessStartInfo("git"){UseShellExecute=false,RedirectStandardOutput=true};
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process=Process.Start(info)!;
        var output=process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(30000)) { process.Kill(true); throw new TimeoutException(); }
        Require(process.ExitCode==0,"cannot verify repository state");
        return output.GetAwaiter().GetResult().Trim();
    }

    internal static string Rehearse(string directory)
    {
        CheckDestination(directory);
        Require(!Path.Exists(directory),"rehearsal directory already exists");
        var commit=Git("rev-parse","HEAD");
        var profiles=new JsonObject();
        var images=new JsonObject();
        foreach (var name in new[]{"generic","delegation","gateway","postgrest","psql","edge","inventory","order"})
            images[name]="sha256:"+Sha("offline-rehearsal/"+name);
        foreach (var profile in new[]{"inventory-only","business"})
        {
            var stages=new JsonArray();
            JsonObject? previous=null;
            string? prior=null;
            foreach (var release in new Business(profile,Evidence).Generate(images))
            {
                var dir=Path.Combine(directory,profile,"r"+release.Number);
                Write(dir,release.Files);
                var hash=Sha(release.Files["manifest.json"]);
                var bundle=Catalog.Verify(dir,hash);
                stages.Add(Delivery.Build(dir,bundle,hash,previous,prior,profile,release.Number,commit,"rehearsal",true));
                previous=bundle;
                prior=hash;
            }
            profiles[profile]=stages;
        }
        var report=Path.Combine(directory,"review.json");
        using var file=new FileStream(report,FileMode.CreateNew);
        file.Write(System.Text.Encoding.UTF8.GetBytes(Pretty(new {offlineOnly=true,sourceBase=commit,profiles})));
        return report;
    }

    private static void Fields(JsonObject obj,string fields) =>
        Require(obj.Select(p=>p.Key).ToHashSet().SetEquals(fields.Split()),"unexpected request fields");

    internal static JsonObject Plan(JsonObject request)
    {
        var file=Environment.GetEnvironmentVariable("MCP_CATALOG_IMAGES") ?? throw new InvalidDataException("image lock required");
        var images=Read(file);
        foreach (var (key,item) in images)
            Require(Regex.IsMatch(key,@"\A[a-z][a-z0-9]{0,23}\z") && Regex.IsMatch(item!.GetValue<string>(),@"\Asha256:[a-f0-9]{64}\z"),
                "invalid image lock");
        var commit=Git("rev-parse","HEAD");
        var dirty=Git("status","--porcelain","--untracked-files=normal").Length>0;
        var plan=Build(request,images,commit,dirty);
        Require(commit==Git("rev-parse","HEAD") && (dirty || Git("status","--porcelain","--untracked-files=normal").Length==0),
            "source tree changed");
        return plan;
    }

    internal static JsonObject Build(JsonObject request,JsonObject images,string commit,bool dirty)
    {
        var profile=request.Text("profile");
        var standalone = request.ContainsKey("runtime");
        Fields(request,"profile revision directory previous environment visibility"+
            (profile=="registered"?" registry registrySha256":"")+(standalone?" runtime":""));
        var revision=request.Number("revision");
        var directory=request.Text("directory");
        var compiler=profile=="registered"
            ? Registry.Load(request.Text("registry"),request.Text("registrySha256"),Evidence)
            : new Business(profile,Evidence);
        var builds=compiler.Generate(images).ToArray();
        var index=Array.FindIndex(builds,b=>b.Number==revision);
        Require(index>=0,"unregistered revision");
        var hash=Sha(builds[index].Files["manifest.json"]);
        var current=Catalog.Verify(directory,hash);
        JsonObject? previous=null;
        string? prior=null;
        if (request["previous"]!=null)
        {
            var predecessor=request.Obj("previous");
            Fields(predecessor,"directory manifestSha256");
            prior=predecessor.Text("manifestSha256");
            previous=Catalog.Verify(predecessor.Text("directory"),prior);
        }
        if (profile=="registered" && index>0)
            Require(prior==Sha(builds[index-1].Files["manifest.json"]),"unexpected registration predecessor");
        var stage=Delivery.Build(directory,current,hash,previous,prior,profile,revision,commit,request.Text("environment"),dirty,
            request.Obj("visibility"),profile=="registered"?request.Text("registrySha256"):null,
            standalone ? request.Obj("runtime") : null, request["previous"]?["directory"]?.GetValue<string>());
        var plan=stage.Obj("plan");
        if (profile=="partners")
        {
            var original=Read("catalog/business/services.json").Items("contracts").Select(c=>c.Text("service")).ToHashSet();
            var names=plan.Obj("identity").Items("workloads").Select(w=>w.Text("name"));
            Require(index==0 ? previous==null && names.All(original.Contains) :
                previous?.Obj("delegation.json").Number("revision")==builds[index-1].Number,"partner transition out of sequence");
            if (previous!=null)
            {
                var changes=plan.Obj("changes");
                foreach (var key in new[]{"expanded","restricted","remapped","contracts","resources"})
                    Require(changes[key]!.AsArray().Count==0,"retained tool changed");
                Require(Strings(changes["added"]!).Concat(Strings(changes["removed"]!)).All(t=>!original.Contains(t.Split("__")[0])) &&
                    JsonNode.DeepEquals(current["generic.json"],previous["generic.json"]) && request.Obj("visibility").Count==0,
                    "unexpected partner change");
                foreach (var name in names.Intersect(previous.Obj("identity-plan.json").Items("workloads").Select(w=>w.Text("name"))))
                    Require(plan.Obj("images").Text(name)==plan.Obj("previousImages").Text(name),"unrelated image changed");
            }
        }
        return plan;
    }

    // The trusted release job observes the full ready Pod set (including unchanged
    // router instances). It must re-read that set before submitting the activation.
    private static void CheckRecipients(JsonObject plan, JsonObject evidence)
    {
        var change = plan.Obj("inPlace");
        var record = plan.Obj("record");
        Fields(evidence,"environment previousManifestSha256 pods");
        Require(evidence.Text("environment") == record.Text("environment") &&
            evidence.Text("previousManifestSha256") == record.Text("previousManifestSha256"), "wrong active release");
        var targets = change.Obj("targets");
        var pods = evidence.Items("pods").ToArray();
        var ids = new HashSet<Guid>();
        Require(pods.Length == targets.Sum(t => t.Value!.AsObject().Number("replicas")), "unexpected replica count");
        foreach (var (name, spec) in targets)
        {
            var selected = pods.Where(p => p.Text("component") == name).ToArray();
            Require(selected.Length == spec!.AsObject().Number("replicas"), "missing component acknowledgement");
            string? verifierSet = null;
            foreach (var pod in selected)
            {
                var business = spec!.AsObject().ContainsKey("contractSha256");
                Fields(pod,"component uid ready templateSha256 " + (business ? "contractSha256 readinessSha256" :
                    (name == "gateway" ? "routeSha256 " : "stagedVerifiers ") + "activePolicy activeProjection " +
                    "stagedPolicy stagedProjection stagedRevision"));
                Require(Guid.TryParseExact(pod.Text("uid"), "D", out var uid) && uid != Guid.Empty && ids.Add(uid) &&
                    pod["ready"]!.GetValue<bool>() && pod.Text("templateSha256") == spec.AsObject().Text("templateSha256"),
                    "unready, stale or duplicate recipient");
                if (business)
                {
                    Require(pod.Text("contractSha256") == spec.AsObject().Text("contractSha256"),
                        "business contract mismatch");
                    Observation.Hash(pod.Text("readinessSha256"));
                    continue;
                }
                if (name != "gateway")
                {
                    var digest = pod.Text("stagedVerifiers");
                    Observation.Hash(digest);
                    verifierSet ??= digest;
                    Require(digest == verifierSet, "inconsistent workload proof replicas");
                }
                Require((name != "gateway" || pod.Text("routeSha256") == change.Text("routeSha256")) &&
                    pod.Text("activePolicy") == change.Text("priorPolicy") &&
                    pod.Text("activeProjection") == change.Text("priorProjection") &&
                    pod.Text("stagedPolicy") == record.Text("policySha256") &&
                    pod.Text("stagedProjection") == record.Text("genericSha256") &&
                    pod.Number("stagedRevision") == record.Number("revision"), "inconsistent catalog acknowledgement");
            }
        }
    }

    // The caller supplies a recomputed plan. This function only renders the transaction.
    internal static string Activation(JsonObject proposal,JsonObject approval)
    {
        var bound = proposal["runtime"]?["foundations"] != null;
        Require(bound || proposal["runtime"]?["layout"]?.ToString() == "IsolatedLab",
            "unbound catalog is review-only");
        var reload = proposal.ContainsKey("inPlace");
        Fields(approval,"planSha256 businessApproval dataApproval" + (bound ? " preflight" : "") +
            (reload ? " recipients" : ""));
        if (reload)
        {
            Require(bound, "unbound catalog update");
            CheckRecipients(proposal, approval.Obj("recipients"));
        }
        if (bound)
        {
            // Evidence is supplied by the trusted release job. No cluster access here.
            var runtime = proposal.Obj("runtime");
            var checks = runtime.Obj("preflight");
            var evidence = approval.Obj("preflight");
            Require(Digest(runtime) == proposal.Text("runtimeSha256") && checks["requiredBeforeApply"]!.GetValue<bool>() &&
                evidence.Count > 0 && evidence.Select(p => p.Key).ToHashSet().SetEquals(Strings(checks["checks"]!)),
                "missing foundation preflight evidence");
            foreach (var (name, _) in evidence) Observation.Hash(evidence.Text(name));
        }
        return RenderTransaction(proposal,approval);
    }

    // The isolated M4 rehearsal owns its own manifests. Never accept its synthetic
    // approvals through the activation command or for a deployable runtime.
    internal static void RequireM4Owner(JsonObject owner) =>
        Require(Regex.IsMatch(owner.Text("name"),@"\Amcp-verify-m4-[a-f0-9]{8}\z") && !string.IsNullOrWhiteSpace(owner.Text("uid")),
            "expected a disposable M4 owner");

    internal static string M4Transaction(JsonObject proposal, JsonObject owner)
    {
        RequireM4Owner(owner);
        Require(!proposal.ContainsKey("runtime") && proposal.Obj("record").Text("environment") == "m4-isolated",
            "expected an isolated M4 rehearsal");
        return RenderTransaction(proposal,ObjOf(new {planSha256=proposal.Text("planSha256"),
            businessApproval="lab-business-"+owner.Text("name"),dataApproval="lab-data-"+owner.Text("name")}));
    }

    private static string RenderTransaction(JsonObject proposal, JsonObject approval)
    {
        var plan=proposal.DeepClone().AsObject();
        var digest=plan.Text("planSha256");
        plan.Remove("planSha256");
        var names=plan.Obj("identity").Items("workloads").Select(w=>w.Text("name"));
        Require(!plan["dirty"]!.GetValue<bool>() && Digest(plan)==digest && approval.Text("planSha256")==digest &&
            JsonNode.DeepEquals(plan["isolation"],Observation.Isolation(names)),"unapproved or stale plan");
        foreach (var key in new[]{"businessApproval","dataApproval"})
            Require(Regex.IsMatch(approval.Text(key),@"\A[A-Za-z0-9._/-]{1,96}\z"),"invalid approval reference");
        Require(approval.Text("businessApproval")!=approval.Text("dataApproval"),"separate approvals required");
        var record=plan.Obj("record");
        foreach (var key in new[]{"planSha256","businessApproval","dataApproval"}) record.Add(key,approval[key]!.DeepClone());
        var json=Encode(record);
        Require(!json.Contains('\'') && !json.Contains('\\'),"invalid SQL literal");
        return "begin;\nselect mcp_private.publish_catalog('"+json+"'::jsonb);\ncommit;";
    }
}
