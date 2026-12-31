using System.Text.Json;
using System.Text.Json.Nodes;
using static Canonical;

public sealed class LabTests
{
    [Fact]
    public void LabPublicKeysMatchSignerRequirements()
    {
        static JsonObject PublicKeys(int bits)
        {
            using var rsa=System.Security.Cryptography.RSA.Create(bits);
            var pub=rsa.ExportParameters(false);
            return JsonSerializer.SerializeToNode(new { keys=new[] { new { kid="lab-1",kty="RSA",alg="RS256",use="sig",
                n=System.Buffers.Text.Base64Url.EncodeToString(pub.Modulus!),
                e=System.Buffers.Text.Base64Url.EncodeToString(pub.Exponent!) } } })!.AsObject();
        }
        var valid=PublicKeys(3072);
        ClusterTarget.ValidatePublicKeys(valid);
        Assert.Throws<InvalidDataException>(()=>ClusterTarget.ValidatePublicKeys(PublicKeys(2048)));
        foreach (var (field,value) in new[] { ("d","rejected"),("kid","other"),("alg","other"),("use","enc"),("n","!") })
        {
            var invalid=valid.DeepClone().AsObject();
            invalid["keys"]![0]![field]=value;
            Assert.Throws<InvalidDataException>(()=>ClusterTarget.ValidatePublicKeys(invalid));
        }
        valid["keys"]!.AsArray().Add(valid["keys"]![0]!.DeepClone());
        Assert.Throws<InvalidDataException>(()=>ClusterTarget.ValidatePublicKeys(valid));
    }

    private static string Repository()
    {
        for (var path = new DirectoryInfo(AppContext.BaseDirectory); path != null; path = path.Parent)
            if (File.Exists(Path.Combine(path.FullName, "GenericMcp.slnx"))) return path.FullName;
        throw new DirectoryNotFoundException();
    }

    private static List<LabStep> Plan(string profile, string ns)
    {
        var images = new JsonObject();
        foreach (var name in LabEvidence.Images)
            images[name] = "offline/" + name + "@sha256:" + Digest(name);
        var items = new JsonArray();
        foreach (var name in new[] { "generic", "order", "delegation", "gateway" })
        {
            var containers = new JsonArray();
            string[] names = name == "generic" ? ["generic", "postgrest"] : [name];
            foreach (var app in names)
                containers.Add(JsonSerializer.SerializeToNode(new
                {
                    name = app, image = images.Text(app == "gateway" ? "router" : app),
                    env = new[] { new { name = profile == "m4" ? "OAUTH_DISCOVERY_ENABLED" : "PORTAL_ENABLED", value = "true" } }
                }));
            items.Add(JsonSerializer.SerializeToNode(new
            {
                kind = "Deployment", metadata = new { name },
                spec = new { replicas = name is "delegation" or "gateway" ? 2 : 1, template = new { spec = new { containers } } }
            }));
        }
        return LabPlan.Build(profile, ns, images, items, Repository());
    }

    [Theory]
    [InlineData("m0")]
    [InlineData("m1")]
    [InlineData("m2")]
    [InlineData("m3")]
    [InlineData("m4")]
    public async Task WholePlan(string profile)
    {
        var ns = $"mcp-verify-{profile}-12345678";
        var plan = Plan(profile, ns);
        var target = new LabSimulation(Repository());
        await LabRun.Run(target, profile, ns, plan, TestContext.Current.CancellationToken);
        Assert.True(target.Cleaned);
        Assert.Equal(plan.Count - 1, target.Trace.Count);
        Assert.DoesNotContain("__LAB_", Encode(target.Trace));
        Assert.Equal(profile is "m3" or "m4" ? 2 : 0, plan.Count(p => p.Action == "configure"));
        var clients = LabRealm.Create(profile).Items("clients");
        Assert.Equal(profile == "m4", clients.Any(c => c.Text("clientId") == "mcp-native"));
    }

    // Independent receipt fixtures, never derived from the simulator or the validator.
    private static JsonObject Receipt(string profile) => Parse(profile switch
    {
        "m0" => """
            {"status":"feasibility-only","recovery":"no-reactivation-observed",
             "steps":["linked","rotated","suspend","resume","revoked","disable","enable","contain","release","data-revoked","tenant","audit"],
             "metrics":{"keycloakTTL":75,"supabaseTTL":80,"keycloakRefreshAfterRevoke":400,
             "suspensionStatus":403,"tenantChangeStatus":403,"deniedBeforeExpiry":true,"disabledStatus":403,
             "disabledRefresh":400,"keycloakFirstStatus":403,"oldAccessAfterEnable":false,"oldMcpAfterEnable":403,
             "suspendedMcp":403,"unblockedMcp":403,"afterReverify":403,"supabaseUserAfterLogout":403,
             "supabaseRefreshAfterLogout":400,"supabaseFirstStatus":403,"keycloakDeniedMs":21,
             "supabaseDeniedMs":13,"suspensionProbeMs":5,"disabledProbeMs":12}}
            """,
        "m1" => """
            {"restart":"preserved","recovery":"enforced","steps":["disable","enable","rapid","block","release","tenant","audit"],
             "metrics":{"internalRejected":403,"patOff":401,"disabled":403,"restored":403,"oldLink":403,"needsReverify":409,
             "afterReverify":403,"rapid":403,"rapidOldLink":403,"blocked":403,"released":403,
             "oldAfterRelease":403,"recovered":1,"tenant":403,"oldRefresh":400}}
            """,
        "m2" or "m3" or "m4" => """
            {"steps":["issued","expire","sample","scoped","restart","renewed","disable","enable","clean"],
             "recovery":"verified","metrics":{"catalog":8,"rows":36,"crossPat":404,"crossOAuth":404,"direct":403,
             "wrongScope":403,"replay":403,"tokenLimit":409,"renewals":2,"rotated":401,"revoked":401,"revokedAll":401,
             "disabled":403,"recovered":1}}
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(profile))
    });

    private static void RejectMetric(string profile, string key, params JsonNode?[] values)
    {
        foreach (var value in values)
        {
            var result = Receipt(profile);
            result.Obj("metrics")[key] = value;
            Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics(profile, result));
        }
    }

    [Theory]
    [InlineData("m0")]
    [InlineData("m1")]
    [InlineData("m2")]
    [InlineData("m3")]
    [InlineData("m4")]
    public void RequireCompleteMetricsAndOrderedSteps(string profile)
    {
        var valid = Receipt(profile);
        LabEvidence.Metrics(profile, valid);
        foreach (var (key, _) in valid.Obj("metrics"))
        {
            var partial = Receipt(profile);
            partial.Obj("metrics").Remove(key);
            Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics(profile, partial));
            RejectMetric(profile, key, null, "invalid");
            if (profile != "m0") RejectMetric(profile, key, 0, 200, 429, 503);
        }
        RejectMetric(profile, "access_token", "redacted");
        RejectMetric(profile, "token", "redacted");
        foreach (var key in new[] { "steps", "recovery", "metrics" })
        {
            var partial = Receipt(profile);
            partial.Remove(key);
            Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics(profile, partial));
        }
        valid["steps"]![0] = valid["steps"]![1]!.GetValue<string>();
        Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics(profile, valid));
        var wrong = Receipt(profile);
        wrong["recovery"] = "pending";
        Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics(profile, wrong));
    }

    [Fact]
    public void M0RequiresActualDenialBeforeExpiry()
    {
        RejectMetric("m0", "deniedBeforeExpiry", false, 1);
        RejectMetric("m0", "keycloakTTL", 3600);
        RejectMetric("m0", "supabaseTTL", 3600);
        foreach (var key in new[] { "suspensionStatus", "tenantChangeStatus", "keycloakRefreshAfterRevoke",
                     "disabledStatus", "disabledRefresh", "keycloakFirstStatus", "supabaseRefreshAfterLogout",
                     "supabaseUserAfterLogout", "supabaseFirstStatus", "suspendedMcp", "unblockedMcp", "afterReverify" })
            RejectMetric("m0", key, 200, 404, 429, 503);
        foreach (var status in new[] { 400, 401, 403 })
        {
            var result = Receipt("m0");
            result.Obj("metrics")["supabaseRefreshAfterLogout"] = status;
            LabEvidence.Metrics("m0", result);
        }
    }

    [Fact]
    public void M0RequiresBoundedIntegerDurations()
    {
        foreach (var key in new[] { "keycloakDeniedMs", "supabaseDeniedMs", "suspensionProbeMs", "disabledProbeMs" })
        {
            foreach (var time in new[] { 0, 3012, 5000 })
            {
                var result = Receipt("m0");
                result.Obj("metrics")[key] = time;
                LabEvidence.Metrics("m0", result);
            }
            RejectMetric("m0", key, -1, 5001, 1.5, double.NaN, double.PositiveInfinity, "1", null);
        }
    }

    [Theory]
    [InlineData(false, "no-reactivation-observed")]
    [InlineData(true, "provider-restored-platform-denied")]
    public void M0RequiresContainmentRegardlessOfProviderRecovery(bool restored, string recovery)
    {
        var result = Receipt("m0");
        result.Obj("metrics")["oldAccessAfterEnable"] = restored;
        result["recovery"] = recovery;
        LabEvidence.Metrics("m0", result);
        result.Obj("metrics")["oldMcpAfterEnable"] = 200;
        Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics("m0", result));
        result.Obj("metrics")["oldMcpAfterEnable"] = 403;
        result["recovery"] = restored ? "no-reactivation-observed" : "provider-restored-platform-denied";
        Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics("m0", result));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(403)]
    public void M1RequiresDenialOfRefreshChainAcrossRestart(int status)
    {
        var result = Receipt("m1");
        result.Obj("metrics")["oldRefresh"] = status;
        LabEvidence.Metrics("m1", result);
        result["restart"] = "pending";
        Assert.Throws<InvalidDataException>(() => LabEvidence.Metrics("m1", result));
    }

    [Fact]
    public void SavedReceiptsBindImagesOwnerAndProbeSequence()
    {
        var box = Directory.CreateTempSubdirectory("mcp-receipt-");
        const string ns = "mcp-verify-m1-12345678";
        try
        {
            void Save(string key, JsonObject value) => File.WriteAllText(Path.Combine(box.FullName, key + ".json"), Encode(value));
            var images = new JsonObject();
            foreach (var name in LabEvidence.Images) images[name] = "offline/" + name + "@sha256:" + Digest(name);
            Save("images", images);
            Save("checks", new JsonObject { ["namespace"] = ns, ["passed"] = new JsonArray("inventory", "extension", "nonempty", "governed") });
            var result = Receipt("m1");
            result["namespace"] = ns;
            result["runtimeImages"] = LabEvidence.Digests(images);
            Save("result", result);
            LabEvidence.Verify("m1", box.FullName, ns);
            var uid=Guid.NewGuid().ToString();
            var evidence=new JsonObject { ["checks"]=Read(Path.Combine(box.FullName,"checks.json")),["result"]=result.DeepClone() };
            foreach (var receipt in evidence) receipt.Value!["uid"]=uid;
            var before=Digest(evidence);
            LabEvidence.VerifyRun("m1",ns,uid,images,evidence);
            Assert.Equal(before,Digest(evidence));
            evidence.Obj("checks")["uid"]="previous";
            Assert.Throws<InvalidDataException>(()=>LabEvidence.VerifyRun("m1",ns,uid,images,evidence));
            evidence.Remove("checks");
            Assert.Throws<InvalidDataException>(()=>LabEvidence.VerifyRun("m1",ns,uid,images,evidence));
            Assert.Throws<InvalidDataException>(() => LabEvidence.Verify("m1", box.FullName, "mcp-verify-m1-87654321"));
            foreach (var field in new[] { "namespace", "assemblySha256", "runtimeImages", "steps", "restart", "recovery", "metrics" })
            {
                var altered = result.DeepClone().AsObject();
                switch (field)
                {
                    case "runtimeImages": altered.Obj(field)["db"] = Digest("other"); break;
                    case "metrics": altered.Obj(field)["disabled"] = 200; break;
                    case "steps": altered[field]![1] = "disable"; break;
                    default: altered[field] = "different"; break;
                }
                Save("result", altered);
                Assert.Throws<InvalidDataException>(() => LabEvidence.Verify("m1", box.FullName, ns));
            }
        }
        finally { box.Delete(true); }
    }

    private const string Namespace = "mcp-verify-m4-00000000";

    [Theory]
    [InlineData("migration")]
    [InlineData("probe")]
    [InlineData("deadline")]
    [InlineData("order")]
    [InlineData("unbound")]
    [InlineData("collision")]
    [InlineData("missing")]
    public void ApprovalBindsCommandsAndFixturesAcrossRandomNamespaces(string fault)
    {
        var review=Plan("m4",Namespace);
        var plan=Plan("m4","mcp-verify-m4-12345678");
        var fixtures=new JsonObject();
        var lab=new JsonObject { ["planSha256"]=LabPlan.Approval(review),["resources"]=fixtures,["images"]=new JsonObject() };
        foreach (var step in plan.Where(x=>x.Action is "certificate" or "configuration" or "foundation" or "guard" or "fixture"))
        {
            var resource=Parse("""{"kind":"ConfigMap","apiVersion":"v1","metadata":{"name":"example"}}""");
            resource.Obj("metadata")["name"]="test-"+fixtures.Count;
            fixtures[step.Action+"/"+step.Target]=new JsonObject { ["input"]=Digest(step.Data),["objects"]=new JsonArray(resource) };
        }
        ClusterTarget.ValidatePlan(lab,plan);
        switch (fault)
        {
            case "migration": plan.First(o=>o.Action=="migrate").Data!["sha256"]=Digest("other"); break;
            case "probe": plan.First(o=>o.Action=="probe").Data!["sha256"]=Digest("other"); break;
            case "deadline": plan[1]=plan[1] with { Seconds=1 }; break;
            case "order": (plan[1],plan[2])=(plan[2],plan[1]); break;
            case "unbound": fixtures.Obj("configuration/realm")["input"]=Digest("other"); break;
            case "collision":
                fixtures.Obj("configuration/realm").Items("objects").Single().Obj("metadata")["name"]="test-0";
                break;
            case "missing": fixtures.Remove("configuration/realm"); break;
        }
        Assert.Throws<InvalidDataException>(()=>ClusterTarget.ValidatePlan(lab,plan));
    }

    [Theory]
    [InlineData("migration")]
    [InlineData("realm")]
    [InlineData("image")]
    [InlineData("replicas")]
    [InlineData("guard")]
    [InlineData("probe")]
    [InlineData("rollback")]
    [InlineData("order")]
    [InlineData("final-check")]
    [InlineData("trust")]
    public async Task RejectDriftAndCleanUp(string fault)
    {
        var plan = Plan("m4", Namespace);
        var target = new LabSimulation(Repository());
        var deployment = plan.Single(p => p.Target == "Deployment/delegation").Data!.Obj("spec");
        switch (fault)
        {
            case "migration": plan.Remove(plan.First(p => p.Action == "migrate")); break;
            case "realm": plan.Single(p => p.Target == "realm").Data!["enabled"] = false; break;
            case "image": deployment.Obj("template").Obj("spec").Items("containers").Single()["image"] = "unapproved"; break;
            case "replicas": deployment["replicas"] = 1; break;
            case "guard": plan.RemoveAll(p => p.Action == "guard"); break;
            case "probe": plan.RemoveAll(p => p.Target == "m4-client"); break;
            case "rollback": plan.Remove(plan.Last(p => p.Action == "configure")); break;
            case "order":
                int a = plan.FindIndex(p => p.Target == "m2-client");
                int b = plan.FindIndex(p => p.Target == "m4-client");
                (plan[a], plan[b]) = (plan[b], plan[a]);
                break;
            case "final-check": plan.Remove(plan.Last(p => p.Action == "check-pods")); break;
            case "trust": plan.RemoveAll(p => p.Target == "gateway-trust-unchanged"); break;
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => LabRun.Run(target, "m4", Namespace, plan, TestContext.Current.CancellationToken));
        Assert.True(target.Cleaned);
    }

    [Theory]
    [InlineData("browser")]
    [InlineData("native")]
    [InlineData("rollback")]
    [InlineData("checks")]
    [InlineData("uid")]
    [InlineData("unrelated")]
    public void LiveCollectionRequiresAllM4Receipts(string fault)
    {
        var images=new JsonObject();
        foreach (var key in LabEvidence.Images) images[key]="local/"+key+"@sha256:"+Digest(key);
        var evidence=Parse("""
            {"checks":{"passed":["inventory","extension","nonempty","governed"]},
             "native":{"anonymous":401,"restricted":7,"insufficientScope":403,"full":8,"expired":401,"renewed":200,
             "sessionEnded":403,"loggedOut":401,"rls":true,"cancelled":true,"businessTraces":4},
             "browser":{"replicas":2,"csrf":403,"cookieOnly":[401,401],"tools":2,"afterExpiry":200,
             "logout":"cookie-revoked-pat-active","lifecycle":true},
             "rollback":{"oauthTools":8,"discovery":[404,200],"gatewayTrustUnchanged":true}}
            """);
        evidence["regression"] = Receipt("m4");
        foreach (var (key,value) in evidence)
        {
            value!["namespace"]=Namespace;
            value["uid"]="current";
            if (key!="checks") value["runtimeImages"]=LabEvidence.Digests(images);
        }
        LabEvidence.VerifyRun("m4",Namespace,"current",images,evidence);
        switch (fault)
        {
            case "browser": evidence.Obj(fault)["csrf"]=200; break;
            case "native": evidence.Obj(fault)["rls"]=false; break;
            case "rollback": evidence.Obj(fault)["gatewayTrustUnchanged"]=false; break;
            case "checks": evidence.Remove(fault); break;
            case "uid": evidence.Obj("native")["uid"]="other"; break;
            case "unrelated": evidence["other"]=new JsonObject(); break;
        }
        Assert.Throws<InvalidDataException>(()=>LabEvidence.VerifyRun("m4",Namespace,"current",images,evidence));
    }

    [Fact]
    public async Task RestartIsRequiredForPersistence()
    {
        const string ns = "mcp-verify-m1-00000000";
        var plan = Plan("m1", ns);
        plan.RemoveAll(op => op.Phase == "persistence");
        var target = new LabSimulation(Repository());
        await Assert.ThrowsAsync<InvalidDataException>(() => LabRun.Run(target, "m1", ns, plan, TestContext.Current.CancellationToken));
        Assert.True(target.Cleaned);
    }

    [Fact]
    public async Task CancellationStillCleansUp()
    {
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var target = new LabSimulation(Repository()) { BeforeStep = _ => abort.Cancel() };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LabRun.Run(target, "m4", Namespace, Plan("m4", Namespace), abort.Token));
        Assert.True(target.Cleaned);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    public async Task DatabaseContainerIsLocalAndRemovedById(string mode)
    {
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var id=new string('a',64);
        var removed=false;
        var installed=false;
        Task<string> Docker(string[] cmd,string? input,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (cmd[0]=="create")
            {
                Assert.Contains("--network=none",cmd);
                Assert.Contains("--pull=never",cmd);
                return Task.FromResult(id);
            }
            Assert.Contains(id,cmd);
            if (cmd[0]=="rm") removed=true;
            if (input!=null)
            {
                Assert.Contains("mcp_identity.apply_guarded",input);
                installed=true;
                if (mode=="cancel") { stop.Cancel();token.ThrowIfCancellationRequested(); }
                if (mode=="failure") throw new InvalidOperationException();
            }
            return Task.FromResult("");
        }
        Task Run()=>DatabaseContainer.Run("test/postgres@sha256:"+id,Docker,stop.Token,Repository());
        if (mode=="cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(Run);
        else if (mode=="failure") await Assert.ThrowsAsync<InvalidOperationException>(Run);
        else await Run();
        Assert.True(installed && removed);
    }

    [Theory]
    [InlineData("target")]
    [InlineData("failure")]
    [InlineData("owner")]
    [InlineData("drift")]
    public async Task ClusterTransportBindsContextAndCleanup(string mode)
    {
        var config=Path.GetTempFileName();
        try
        {
            var lab=Parse("""{"server":"https://lab.invalid","profile":"m4","images":{}}""");
            lab["configSha256"]=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(config)));
            var uid=Guid.NewGuid().ToString();
            JsonObject? resource=null;
            bool deleted=false;
            Task<string> Kubectl(string[] args,string? input,CancellationToken stop)
            {
                Assert.Equal(config,args[1]);
                var cmd=args[2];
                if (cmd=="config") return Task.FromResult("""{"clusters":[{"cluster":{"server":"https://lab.invalid"}}]}""");
                if (cmd=="create")
                {
                    resource=Parse(input!);
                    resource.Obj("metadata")["uid"]=mode=="owner"?Guid.NewGuid().ToString():uid;
                    return Task.FromResult(uid);
                }
                if (cmd=="get") return Task.FromResult(deleted?"":Encode(resource));
                if (cmd=="delete")
                {
                    Assert.Equal(uid,Parse(input!).Obj("preconditions").Text("uid"));
                    Assert.Contains("/api/v1/namespaces/"+Namespace,args);
                    deleted=true;
                    return Task.FromResult("");
                }
                Assert.Equal("-n",cmd);
                Assert.Equal(Namespace,args[3]);
                Assert.Equal("apply",args[4]);
                throw new InvalidOperationException();
            }
            if (mode=="target") lab["server"]="https://other.invalid";
            if (mode=="drift") File.WriteAllText(config,"changed");
            var target=new ClusterTarget(lab,config,Kubectl);
            Task Run()=>LabRun.Run(target,"m4",Namespace,Plan("m4",Namespace),TestContext.Current.CancellationToken);
            if (mode=="failure") await Assert.ThrowsAsync<InvalidOperationException>(Run);
            else await Assert.ThrowsAsync<InvalidDataException>(Run);
            Assert.Equal(mode=="failure",deleted);
            Assert.Equal(mode is "failure" or "owner",resource!=null);
        }
        finally { File.Delete(config); }
    }

    private sealed class ChangedOwner : ILabTarget
    {
        public Task<string> Create(string ns, CancellationToken stop) => Task.FromResult("original");
        public Task<string> Uid(string ns, CancellationToken stop) => Task.FromResult("replacement");
        public Task Execute(string ns, string uid, LabStep op, CancellationToken stop) => throw new InvalidOperationException();
        public Task Delete(string ns, string uid, CancellationToken stop) => throw new InvalidOperationException();
    }

    [Fact]
    public async Task RefuseForeignCleanup()
    {
        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            LabRun.Run(new ChangedOwner(), "m4", Namespace, Plan("m4", Namespace), TestContext.Current.CancellationToken));
        Assert.Contains("refused cleanup", error.Message);
    }
}
