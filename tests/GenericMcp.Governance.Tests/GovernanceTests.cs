using System.Text.Json;
using System.Text.Json.Nodes;
using static Canonical;

public sealed class GovernanceTests
{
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
    public void CapacityIncludesBothToolUnits()
    {
        var isolation = Observation.Isolation(["depotunit2","depotunit1","order"]);
        Assert.Equal(4,isolation.Number("peak"));
        Assert.Equal(48,isolation.Number("rate"));
        Assert.Throws<InvalidDataException>(() => Observation.Isolation(["depotunit1"]));
        Assert.Throws<InvalidDataException>(() => Observation.Isolation(["one","two","three"]));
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
        var input = new JsonObject {["action"]="migrate",["approval"]="offline",["observed"]=state,["objects"]=new JsonArray()};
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
