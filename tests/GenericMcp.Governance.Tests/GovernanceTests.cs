using System.Text.Json;
using System.Text.Json.Nodes;
using static Canonical;

public sealed class GovernanceTests
{
    [Theory]
    [InlineData(0,0)]
    [InlineData(0x4D435031,3)]
    [InlineData(0x4D435031,2)]
    public void RejectsForeignOrUnsupportedLedger(int appId,int version)
    {
        var path=Path.GetTempFileName();
        try
        {
            using (var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var cmd=connection.CreateCommand();
                cmd.CommandText=$"CREATE TABLE journal(id INTEGER); PRAGMA application_id={appId}; PRAGMA user_version={version};";
                cmd.ExecuteNonQuery();
            }
            Assert.Throws<InvalidDataException>(()=>new Ledger(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("extra")]
    [InlineData("isolation")]
    [InlineData("release")]
    [InlineData("missing")]
    public void RejectsInvalidRegistry(string mutation)
    {
        var schema=Read(Path.Combine(AppContext.BaseDirectory,"catalog","registry.schema.json"));
        var data=Parse("""
            {"snapshots":{"discovery.json":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
             "isolation":{},"registration":{"contracts":[],"data":{"profile":{"releaseId":"empty","tables":{},"views":{}},"resources":[]},
             "releases":[{"revision":1,"services":[]}]}}
            """);
        Assert.True(Registry.Accepts(schema,schema,data));
        switch (mutation)
        {
            case "digest": data.Obj("snapshots")["discovery.json"]="invalid"; break;
            case "extra": data["extra"]=true; break;
            case "isolation": data.Obj("isolation")["test"]="unknown"; break;
            case "release": data.Obj("registration")["releases"]=new JsonArray(); break;
            case "missing": data.Remove("registration"); break;
        }
        Assert.False(Registry.Accepts(schema,schema,data));
    }

    [Fact]
    public void EvidenceImportOnlyCopiesApprovedSnapshotBytes()
    {
        var box=Directory.CreateTempSubdirectory();
        try
        {
            var source=box.CreateSubdirectory("source").FullName;
            var target=box.CreateSubdirectory("target").FullName;
            var file=Path.Combine(source,"test.json");
            File.WriteAllText(file,"{}");
            var digest=Catalog.Hash(File.ReadAllBytes(file));
            Assert.Throws<InvalidDataException>(()=>Capture.Import(source,target,"../source/test",digest));
            Assert.Throws<InvalidDataException>(()=>Capture.Import(source,target,"test",new string('f',64)));
            Capture.Import(source,target,"test",digest);
            Assert.Equal(File.ReadAllBytes(file),File.ReadAllBytes(Path.Combine(target,"test.json")));
            Assert.Throws<IOException>(()=>Capture.Import(source,target,"test",digest));
            File.WriteAllText(file,"""{"duplicate":1,"duplicate":2}""");
            Assert.Throws<JsonException>(()=>Capture.Import(source,target,"test",null));
        }
        finally { box.Delete(true); }
    }

    [Fact]
    public void ChangesPropagateToDelegatedToolsAndResources()
    {
        var before = Parse("""
            {
              "delegation.json":{
                "direct":[{"tool":"generic__read","operation":"read","resource":"public.items","scopes":["generic.read"]}],
                "rules":[{"tool":"sample__check","target":"read","scope":"sample.read","table":"items"}],
                "metadata":{"items":["approved"]}
              },
              "generic.json":{"tables":{"items":{"columns":["id"],"operations":{"read":["role:reader"]},"metadataScopes":[]}},"views":{}},
              "contracts.json":{"generic__read":{},"sample__check":{}}
            }
            """);
        var after=before.DeepClone().AsObject();
        var table=after.Obj("generic.json").Obj("tables").Obj("items");
        table.Obj("operations")["read"]=new JsonArray();
        table["columns"]!.AsArray().Add("quantity");
        after.Obj("contracts.json").Obj("sample__check")["version"]=2;
        var delta=Delivery.Difference(before,after);
        Assert.Equal("""["generic__read","sample__check"]""",Encode(delta["expanded"]));
        Assert.Equal("""["sample__check"]""",Encode(delta["contracts"]));
        Assert.Equal("""["quantity"]""",Encode(delta.Items("resources").Single()["columnsAdded"]));
        Assert.Equal("[]",Encode(delta["restricted"]));
        Assert.Equal("[]",Encode(delta["remapped"]));
    }

    [Fact]
    public void StrictCanonicalJson()
    {
        Assert.Equal("""{"a":1,"b":["中文","<traceId>","\\","\n"]}""", Encode(Parse("""{"b":["中文","<traceId>","\\","\n"],"a":1}""")));
        Assert.Throws<JsonException>(()=>Parse("""{"p":{"a":1,"a":1}}"""));
    }

    [Fact]
    public void CapacityReservesSurgeOnceAndIncludesThePlatform()
    {
        var cases = new (string[] Services,int Concurrency,int Rate)[]
        {
            ([],2,12), (["order"],4,36), (["order","inventory"],6,60),
            (["order","depotunit1","depotunit2"],6,60)
        };
        foreach (var (services,peak,perMinute) in cases)
        {
            var result=Observation.Capacity(services);
            Assert.Equal(peak,result.Number("concurrency"));
            Assert.Equal(perMinute,result.Number("perMinute"));
            Assert.Equal(result.Text("isolationSha256"),Digest(Observation.Isolation(services)));
        }
        Assert.Throws<InvalidDataException>(()=>Observation.Capacity(new[]{"order","inventory"}.Union(["third"])));
        Assert.Throws<InvalidDataException>(()=>Observation.Capacity(["order","order"]));
        var revised=Observation.Isolation([]).Obj("policy");
        revised["version"]=2;
        revised["pool"]=8;
        revised["genericPerMinute"]=84;
        string[] expanded=["order","inventory","third"];
        var approval=Digest(revised);
        Assert.Equal(6,Observation.ReviewCapacity(expanded,revised,approval).Number("peak"));
        revised["pool"]=9;
        Assert.Throws<InvalidDataException>(()=>Observation.ReviewCapacity(expanded,revised,approval));
        Assert.Throws<InvalidDataException>(()=>Observation.Capacity(expanded));
        Observation.CatalogBudget(128,400_000,600_000,1_000_000);
        Assert.Throws<InvalidDataException>(()=>Observation.CatalogBudget(129,1,1,1));
        Assert.Throws<InvalidDataException>(()=>Observation.CatalogBudget(128,400_000,600_001,1));
        Assert.Throws<InvalidDataException>(()=>Observation.CatalogBudget(128,1,1,1_000_001));
        Assert.Throws<InvalidDataException>(()=>Observation.CatalogBudget(128,int.MaxValue,1,1));
    }

    [Fact]
    public void CapacityIncludesBothToolUnits()
    {
        var isolation = Observation.Isolation(["depotunit2","depotunit1","order"]);
        Assert.Equal(4,isolation.Number("peak"));
        Assert.Equal(48,isolation.Number("rate"));
        Assert.Throws<InvalidDataException>(() => Observation.Isolation(["depotunit1"]));
        Assert.Throws<InvalidDataException>(() => Observation.Isolation(["one","two","three"]));
    }

    [Fact]
    public void ReviewedReadmissionBindsBothServiceVersionsAndDrainEvidence()
    {
        var prior=new JsonObject { ["image"]="registry.example/team/stock@sha256:"+Digest("a"),["sdk"]=Digest("one") };
        var next=new JsonObject { ["image"]="registry.example/team/stock@sha256:"+Digest("b"),["sdk"]=Digest("two") };
        var proof=new JsonObject { ["from"]=Digest(prior),["to"]=Digest(next),
            ["approval"]="independent-review",["drain"]=Digest("verified exit") };
        Ledger.CheckUpgrade(prior,next,proof);
        next["sdk"]=Digest("three");
        Assert.Throws<InvalidDataException>(()=>Ledger.CheckUpgrade(prior,next,proof));
        proof["to"]=Digest(next);
        proof["drain"]="unknown";
        Assert.Throws<InvalidDataException>(()=>Ledger.CheckUpgrade(prior,next,proof));
    }

    [Fact]
    public void SealedJournalIsBackedUpOnceAndOpenJournalCannotUpgrade()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            foreach (var pending in new[]{true,false})
            {
                var path=Path.Combine(directory.FullName,pending?"pending.db":"closed.db");
                using (var connection=new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
                {
                    connection.Open();
                    using var command=connection.CreateCommand();
                    command.CommandText="""
                        PRAGMA application_id=0x4D435031;
                        PRAGMA user_version=1;
                        CREATE TABLE journal(seq INTEGER PRIMARY KEY,id TEXT UNIQUE NOT NULL,body TEXT NOT NULL,
                            approval TEXT NOT NULL,receipt TEXT);
                        INSERT INTO journal VALUES(1,$id,$body,'fixture',$receipt);
                        """;
                    var plan=Parse("""{"seq":1,"kind":"initialization","after":{"services":{}}}""");
                    command.Parameters.AddWithValue("$id",Digest(plan));
                    command.Parameters.AddWithValue("$body",Encode(plan));
                    command.Parameters.AddWithValue("$receipt",pending ? DBNull.Value : Digest(plan["after"]));
                    command.ExecuteNonQuery();
                }
                if (pending)
                {
                    Assert.Throws<InvalidDataException>(()=>new Ledger(path));
                    Assert.False(File.Exists(path+".v1.bak"));
                    continue;
                }
                for(var i=0;i<2;i++)
                {
                    using var ledger=new Ledger(path);
                    Assert.Empty(ledger.Run(Parse("""{"action":"status"}""")).Obj("confirmed").Obj("services"));
                    Assert.True(File.Exists(path+".v1.bak"));
                }
            }
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public void JournalCannotAcceptIncompleteSnapshots()
    {
        using var ledger = new Ledger(":memory:");
        var status = Parse("""{"action":"status"}""");
        Assert.Equal("""{"active":null,"pending":null}""",Encode(ledger.Run(status)));
        var state = Parse("""{"environment":"lab","revision":1,"epoch":1,"services":{}}""");
        state["isolation"]=Observation.Isolation([]);
        foreach (var field in new[]{"active","platform","manifest"}) state[field]=Digest(field);
        var input = new JsonObject {["action"]="initialize",["approval"]="offline",["observed"]=state,["objects"]=new JsonArray()};
        Assert.Throws<InvalidOperationException>(()=>ledger.Run(input));
        Assert.Null(ledger.Run(status)["active"]);
        state["isolation"]!["peak"]=1;
        Assert.Throws<InvalidDataException>(()=>ledger.Run(input));
    }

    [Fact]
    public void UnlistedFilesBlockRelease()
    {
        var directory=Directory.CreateTempSubdirectory();
        try
        {
            var file=Path.Combine(directory.FullName,"manifest.json");
            File.WriteAllText(file,"""{"sha256":{}}""");
            var digest=Catalog.Hash(File.ReadAllBytes(file));
            File.WriteAllText(Path.Combine(directory.FullName,"unexpected.txt"),"x");
            Assert.Throws<InvalidDataException>(()=>Catalog.Verify(directory.FullName,digest));
            Assert.Throws<InvalidDataException>(()=>Catalog.Verify(directory.FullName,new string('0',64)));
        }
        finally {directory.Delete(true);}
    }
}
