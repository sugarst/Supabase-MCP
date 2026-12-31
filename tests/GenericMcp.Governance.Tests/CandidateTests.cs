using System.Text.Json.Nodes;
using static Canonical;

public sealed class CandidateTests
{
    [Fact]
    public void CatalogTransitionBindsBothSnapshotsAndCleanupToOneObject()
    {
        static string Hash(string v) => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(v)));
        var original = Parse("""
            {"kind":"ConfigMap","metadata":{"namespace":"lab","name":"catalog-live","uid":"stable","resourceVersion":"10"},
             "data":{"delegation.json":"p1","generic.json":"g1"}}
            """);
        var before = Parse("""{"environment":"lab","services":{}}""");
        before["active"] = Hash("p1");
        var after = before.DeepClone().AsObject();
        after["active"] = Hash("p2");
        var desired = original.DeepClone().AsObject();
        desired["data"] = Parse("""{"delegation.json":"p2","generic.json":"g2"}""");
        var objects = new JsonArray(desired);
        var snapshot = new JsonArray(original);
        var delivery = Parse("""
            {"record":{},"inPlace":{"added":[],"removed":[]},"runtime":{"batches":[{"resources":{}}]}}
            """);
        delivery["runtime"]!["batches"]![0]!["resources"]!["items"] = objects;
        delivery["record"]!["genericSha256"] = Hash("g2");
        delivery["inPlace"]!["priorProjection"] = Hash("g1");
        after["platform"] = Observation.Platform(after, objects);
        var patch = Ledger.CatalogPatch(snapshot, before, after, delivery);
        var plan = new JsonObject { ["catalogPatch"] = patch };
        var live = original.DeepClone().AsObject();
        live["data"] = patch[5]!["value"]!.DeepClone();
        Assert.Equal("p1", live.Obj("data").Text("previous-delegation.json"));
        Assert.Throws<InvalidDataException>(() => Ledger.FinalCatalog(plan, live));
        live["metadata"]!["resourceVersion"] = "11";
        var final = Ledger.FinalCatalog(plan, live);
        Assert.True(JsonNode.DeepEquals(desired["data"], final));
        var cleanup = Ledger.ReplaceCatalog(live, final);
        Assert.Equal("11", cleanup[3]!.Text("value"));
        Assert.True(JsonNode.DeepEquals(live["data"], cleanup[4]!["value"]));
        live["data"]!["previous-generic.json"] = "drift";
        Assert.Throws<InvalidDataException>(() => Ledger.FinalCatalog(plan, live));
        var large = new string('x', 1048575);
        desired["data"]!["generic.json"] = large;
        delivery["record"]!["genericSha256"] = Hash(large);
        after["platform"] = Observation.Platform(after, objects);
        Assert.Contains("capacity", Assert.Throws<InvalidDataException>(() =>
            Ledger.CatalogPatch(snapshot, before, after, delivery)).Message);
    }

    [Fact]
    public void PlatformChangeRequiresFreshAuthorizationAndMinimalGrants()
    {
        var access = Parse("""{"desktop":true,"pat":true,"unselectedDenied":4,"missingRead":403}""");
        var platform = Parse("""{"old":403,"stale":409,"reauthorized":true,"revoked":401}""");
        Observation.BusinessAccess(access, platform);
        foreach (var key in access.Select(p => p.Key))
        {
            var altered = access.DeepClone().AsObject();
            altered.Remove(key);
            Assert.Throws<InvalidDataException>(() => Observation.BusinessAccess(altered, platform));
        }
        foreach (var key in platform.Select(p => p.Key))
        {
            var altered = platform.DeepClone().AsObject();
            if (key == "reauthorized") altered[key] = false;
            else altered[key] = 200;
            Assert.Throws<InvalidDataException>(() => Observation.BusinessAccess(access, altered));
        }
    }

    [Fact]
    public void RolloutRequiresObservationsDuringBothChangesAndFinalRevocation()
    {
        var metrics = Parse("""{"orders":8,"stock":8,"revoked":401,"samples":[]}""");
        var samples = metrics["samples"]!.AsArray();
        foreach (var phase in new[] { "promote","promote","during-promote","rollback","rollback","during-rollback","verified","verified" })
            samples.Add(new JsonObject { ["phase"]=phase, ["start"]=samples.Count * 10d, ["elapsed"]=5d });
        Observation.RolloutMetrics(metrics);
        foreach (var key in new[] { "orders","stock","revoked" })
        {
            var altered = metrics.DeepClone().AsObject();
            altered[key] = 200;
            Assert.Throws<InvalidDataException>(() => Observation.RolloutMetrics(altered));
        }
        foreach (var index in new[] { 2, 5 })
        {
            var altered = metrics.DeepClone().AsObject();
            altered["samples"]![index]!["phase"] = "verified";
            Assert.Throws<InvalidDataException>(() => Observation.RolloutMetrics(altered));
        }
        samples[3]!["start"] = 1d;
        Assert.Throws<InvalidDataException>(() => Observation.RolloutMetrics(metrics));
    }

    [Fact]
    public void RevocationRequiresBothIndependentControlsAndAuditRecovery()
    {
        var race = Parse("""{"stale":401,"blocked":403,"patHint":false,"inventory":true,"generic":true}""");
        var audit = Parse("""
            {
                "metrics":{"gap":"0123456789abcdef0123456789abcdef","restored":true},
                "exception":{"trace":"0123456789abcdef0123456789abcdef","attempts":1}
            }
            """);
        Observation.RevocationMetrics(race, audit);
        race["stale"] = 403;
        Observation.RevocationMetrics(race, audit);
        foreach (var (key, value) in race)
        {
            var altered = race.DeepClone().AsObject();
            if (key is "stale" or "blocked") altered[key] = 503;
            else altered[key] = !value!.GetValue<bool>();
            Assert.Throws<InvalidDataException>(() => Observation.RevocationMetrics(altered, audit));
        }
        audit.Obj("metrics")["restored"] = false;
        Assert.Throws<InvalidDataException>(() => Observation.RevocationMetrics(race, audit));
        audit.Obj("metrics")["restored"] = true;
        audit.Obj("exception")["attempts"] = 2;
        Assert.Throws<InvalidDataException>(() => Observation.RevocationMetrics(race, audit));
        audit.Obj("exception")["attempts"] = 1;
        audit.Obj("exception")["trace"] = "abcdef0123456789abcdef0123456789";
        Assert.Throws<InvalidDataException>(() => Observation.RevocationMetrics(race, audit));
        foreach (var invalid in new[] { "", "sample-trace" })
        {
            audit.Obj("metrics")["gap"] = invalid;
            audit.Obj("exception")["trace"] = invalid;
            Assert.Throws<InvalidDataException>(() => Observation.RevocationMetrics(race, audit));
        }
    }

    [Theory]
    [InlineData("m4-isolated",false,true)]
    [InlineData("supabase-mcp",false,false)]
    [InlineData("m4-isolated",true,false)]
    public void SyntheticApprovalOnlyAppliesToTheM4Rehearsal(string environment,bool bound,bool allowed)
    {
        var plan = Parse("""{"identity":{"workloads":[]},"record":{},"dirty":false}""");
        plan.Obj("record")["environment"]=environment;
        if (bound) plan["runtime"]=new JsonObject();
        plan["isolation"]=Observation.Isolation([]);
        plan["planSha256"]=Digest(plan);
        var owner=Parse("""{"name":"mcp-verify-m4-0123abcd","uid":"fixture"}""");
        if (allowed) Assert.Contains("publish_catalog",ReleasePlan.M4Transaction(plan,owner));
        else Assert.Throws<InvalidDataException>(()=>ReleasePlan.M4Transaction(plan,owner));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("stale")]
    [InlineData("router")]
    [InlineData("mixed")]
    [InlineData("wrong-environment")]
    [InlineData("proof-drift")]
    [InlineData("contract")]
    [InlineData("unready")]
    [InlineData("gateway-stage")]
    [InlineData("gateway-prior")]
    public void HotActivationRequiresExactReadyReplicaSet(string mode)
    {
        var plan = Parse("""
            {"identity":{"workloads":[]},"record":{"revision":2,"environment":"test","previousManifestSha256":"prior",
             "policySha256":"p2","genericSha256":"g2"},"dirty":false,
             "inPlace":{"routeSha256":"route","priorPolicy":"p1","priorProjection":"g1","targets":{}},
             "runtime":{"foundations":{"supabase":{}},"preflight":{"requiredBeforeApply":true,"checks":["rest"]}}}
            """);
        var recipients = Parse("""{"environment":"test","previousManifestSha256":"prior","pods":[]}""");
        var pods = recipients["pods"]!.AsArray();
        foreach (var name in new[] { "generic", "delegation", "gateway" })
        {
            const int size = 2;
            plan["inPlace"]!["targets"]![name] = new JsonObject { ["replicas"] = size, ["templateSha256"] = name };
            for (var i = 0; i < size; i++)
            {
                var pod = name == "gateway" ? Parse("""{"routeSha256":"route","activePolicy":"p1","activeProjection":"g1","stagedPolicy":"p2","stagedProjection":"g2","stagedRevision":2}""") :
                    Parse("""{"activePolicy":"p1","activeProjection":"g1","stagedPolicy":"p2","stagedProjection":"g2","stagedRevision":2}""");
                if (name != "gateway") pod["stagedVerifiers"] = Digest(name);
                pod["component"] = name;
                pod["uid"] = Guid.NewGuid().ToString("D");
                pod["ready"] = true;
                pod["templateSha256"] = name;
                pods.Add(pod);
            }
        }
        plan["inPlace"]!["targets"]!["iris"] = Parse("""{"replicas":1,"templateSha256":"iris","contractSha256":"sdk"}""");
        pods.Add(new JsonObject { ["component"]="iris", ["templateSha256"]="iris", ["uid"]=Guid.NewGuid().ToString("D"),
            ["ready"]=mode!="unready", ["contractSha256"]=mode=="contract" ? "wrong" : "sdk",
            ["readinessSha256"]=Digest("evidence") });
        if (mode == "proof-drift") pods[0]!["stagedVerifiers"] = Digest("other");
        if (mode == "gateway-prior") pods[5]!["activeProjection"] = "stale";
        if (mode == "gateway-stage") pods[4]!["stagedPolicy"] = "old";
        if (mode == "missing") pods.RemoveAt(1);
        if (mode == "duplicate") pods[1]!["uid"] = pods[0]!["uid"]!.DeepClone();
        if (mode == "stale") pods[0]!["activePolicy"] = "p0";
        if (mode == "mixed") pods[2]!["stagedProjection"] = "g1";
        if (mode == "router") pods[4]!["routeSha256"] = "stale";
        if (mode == "wrong-environment") recipients["environment"] = "other";
        plan["runtimeSha256"] = Digest(plan["runtime"]);
        plan["isolation"] = Observation.Isolation([]);
        plan["planSha256"] = Digest(plan);
        var approval = new JsonObject {
            ["businessApproval"]="B/1", ["dataApproval"]="D/2", ["planSha256"]=plan.Text("planSha256"),
            ["preflight"]=new JsonObject { ["rest"]=Digest("rest") }, ["recipients"]=recipients
        };
        if (mode == "complete") Assert.Contains("publish_catalog", ReleasePlan.Activation(plan,approval));
        else Assert.Throws<InvalidDataException>(() => ReleasePlan.Activation(plan,approval));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("other-mode")]
    public void FoundationEvidenceMustCoverApprovedChecks(string mode)
    {
        var plan = Parse("""
            {"identity":{"workloads":[]},"record":{"revision":1},"dirty":false,
             "runtime":{"foundations":{"supabase":{}},"preflight":{"requiredBeforeApply":true,"checks":["rest","native-session-status"]}}}
            """);
        plan["runtimeSha256"] = Digest(plan["runtime"]);
        plan["isolation"] = Observation.Isolation([]);
        plan["planSha256"] = Digest(plan);
        var proof = new JsonObject {["rest"]=Digest("rest"), ["native-session-status"]=Digest("native")};
        if (mode == "missing") proof.Remove("rest");
        if (mode == "invalid") proof["rest"]="passed";
        if (mode == "other-mode") { proof.Remove("native-session-status"); proof["keycloak"]=Digest("events"); }
        var approval = new JsonObject {
            ["businessApproval"]="B/1", ["dataApproval"]="D/2", ["planSha256"]=plan.Text("planSha256"), ["preflight"]=proof
        };
        if (mode == "complete") Assert.DoesNotContain("preflight", ReleasePlan.Activation(plan,approval));
        else Assert.Throws<InvalidDataException>(() => ReleasePlan.Activation(plan,approval));
    }

    [Theory]
    [InlineData("unbound")]
    [InlineData("clean")]
    [InlineData("dirty")]
    [InlineData("shared")]
    [InlineData("drift")]
    [InlineData("isolation")]
    [InlineData("stale")]
    [InlineData("registry")]
    public void ActivationBindsSourceAndTwoApprovals(string mode)
    {
        var plan = Parse("""{"identity":{"workloads":[]},"record":{"revision":1}}""");
        if (mode != "unbound") plan["runtime"] = new JsonObject {["layout"]="IsolatedLab"};
        plan["registrySha256"] = Digest("approved");
        plan["dirty"] = mode == "dirty";
        plan["isolation"] = Observation.Isolation(mode == "isolation" ? ["order"] : []);
        plan["planSha256"] = Digest(plan);
        var approval = new JsonObject
        {
            ["businessApproval"] = "B/1", ["dataApproval"] = mode == "shared" ? "B/1" : "D/2",
            ["planSha256"] = mode == "stale" ? new string('0', 64) : plan.Text("planSha256")
        };
        if (mode == "registry") plan["registrySha256"] = Digest("changed");
        if (mode == "drift") plan.Obj("record")["revision"] = 2;
        var before = Digest(plan);
        if (mode == "clean") Assert.Contains("mcp_private.publish_catalog", ReleasePlan.Activation(plan, approval));
        else Assert.Throws<InvalidDataException>(() => ReleasePlan.Activation(plan, approval));
        Assert.Equal(before, Digest(plan));
    }

    [Theory]
    [InlineData("cross-tool")]
    [InlineData("cross-service")]
    [InlineData("literal")]
    [InlineData("missing")]
    [InlineData("alias")]
    [InlineData("optional")]
    public void WorkloadCredentialsAreBoundToOneTool(string mutation)
    {
        const string name="Audit__Tools__check_stock__Key";
        var entry=Parse("""
            {"name":"Audit__Tools__check_stock__Key","valueFrom":{"secretKeyRef":{"name":"inventory-proof","key":"audit-check_stock"}}}
            """);
        var bindings=new Dictionary<string,(string,string)> { [name]=("inventory","audit-check_stock") };
        var env=new Dictionary<string,JsonObject> { [name]=entry };
        Catalog.CheckProofs(env,bindings);
        var secret=entry.Obj("valueFrom").Obj("secretKeyRef");
        switch (mutation)
        {
            case "cross-tool": secret["key"]="audit-check_amount"; break;
            case "cross-service": secret["name"]="order-proof"; break;
            case "literal": entry["value"]="fixture"; break;
            case "missing": env.Clear(); break;
            case "alias": env["Audit:Tools:check_stock:Key"]=entry; break;
            case "optional": secret["optional"]=true; break;
        }
        Assert.Throws<InvalidDataException>(()=>Catalog.CheckProofs(env,bindings));
    }

    [Fact]
    public void RevisionSetIsPublishedTogether()
    {
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(parent.FullName,"releases");
            var first = new Business.Revision(1,new() { ["contract.json"]="one" });
            var second = new Business.Revision(2,new() { ["../invalid"]="two" });
            Assert.Throws<InvalidDataException>(()=>Candidate.WriteRevisions(path,[first,second]));
            Assert.Empty(parent.EnumerateFileSystemInfos());
            Candidate.WriteRevisions(path,[first,new(2,new() { ["contract.json"]="two" })]);
            Assert.Throws<InvalidDataException>(()=>Candidate.WriteRevisions(path,[first]));
            Assert.Equal("one",File.ReadAllText(Path.Combine(path,"r1","contract.json")));
            Assert.Equal("two",File.ReadAllText(Path.Combine(path,"r2","contract.json")));
        }
        finally { parent.Delete(true); }
    }

    [Fact]
    public void FailedCandidateIsNotPublished()
    {
        Assert.Throws<InvalidDataException>(() => Candidate.CheckDestination("catalog/releases/new"));
        var parent = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(parent.FullName, "candidate");
            Assert.Throws<InvalidDataException>(() => Candidate.Write(path, new() { ["ok"] = "one", ["../escape"] = "two" }));
            Assert.Empty(parent.EnumerateFileSystemInfos());
            Candidate.Write(path, new() { ["ok"] = "original" });
            Assert.Throws<InvalidDataException>(() => Candidate.Write(path, new() { ["ok"] = "other" }));
            Assert.Equal("original", File.ReadAllText(Path.Combine(path, "ok")));
        }
        finally { parent.Delete(true); }
    }
}
