using System.Text.Json;
using System.Text.Json.Nodes;
using static Canonical;

public sealed class LabTests
{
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
                spec = new { replicas = name == "delegation" ? 2 : 1, template = new { spec = new { containers } } }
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
            var result = Parse("""
                {"restart":"preserved","recovery":"enforced","steps":["disable","enable","rapid","block","release","tenant","audit"],
                "metrics":{"internalRejected":403,"patOff":401,"disabled":403,"restored":403,"oldLink":403,"needsReverify":409,
                "afterReverify":403,"rapid":403,"rapidOldLink":403,"blocked":403,"released":403,
                "oldAfterRelease":403,"recovered":1,"tenant":403,"oldRefresh":400}}
                """);
            result["namespace"] = ns;
            result["runtimeImages"] = LabEvidence.Digests(images);
            Save("result", result);
            LabEvidence.Verify("m1", box.FullName, ns);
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
            var lab=Parse("""{"server":"https://lab.invalid","profile":"m4"}""");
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
