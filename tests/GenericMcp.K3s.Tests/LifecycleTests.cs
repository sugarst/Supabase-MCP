using System.Security.Cryptography;
using System.Text.Json.Nodes;
using static Canonical;

public sealed class LifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyApprovedDataCrossesTheBoundary(bool units)
    {
        var box = Directory.CreateTempSubdirectory("mcp-f4-");
        try
        {
            string Save(string name,JsonNode value)
            {
                var file = Path.Combine(box.FullName,name);
                File.WriteAllText(file,Encode(value));
                return Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file)));
            }
            var tools=new JsonArray();
            var input=new JsonObject {["version"]=units?2:1, ["service"]="example", ["isolation"]=units?"tool-v1":"read-v1",
                ["revisions"]=new JsonArray(1,12,77),["tools"]=tools,["rule"]=null};
            if (!units) input["scope"]="example.check";
            foreach (var slot in units ? new[]{1,2} : new[]{0})
            {
                var service=units?"exampleunit"+slot:"example";
                var prefix=units?service+".":"";
                var tool=Parse("""{"from":"sku","target":"get_stock_items","arguments":{},"expected":"visible","missing":"not_visible"}""");
                var name="check"+slot;
                tool["name"]=name;
                if (units) tool["unit"]=service;
                tools.Add(tool);
                var contract=Parse("""
                    {"annotations":{"readOnlyHint":true},"inputSchema":{"type":"object","required":["sku"],"properties":{"sku":{"type":"string","format":"uuid"}}}}
                    """);
                contract["name"]=name;
                var lookup=Parse("""{"arguments":{"sku":"x"},"lookup":{"name":"get_stock_items","arguments":{"id":"x"}}}""");
                var sdk=new JsonObject {["workload"]=new JsonObject{["service"]=service,["scope"]=service+".check"},
                    ["tools"]=new JsonArray(contract), ["samples"]=new JsonObject{[name]=lookup}};
                var snapshot=Save(prefix+"sdk.json",sdk);
                var hash=new string('a',64);
                var proof=new JsonObject {["commit"]=new string('a',40), ["lock"]=hash, ["snapshot"]=snapshot,
                    ["image"]="registry.invalid/example@sha256:"+new string((char)('a'+slot),64),
                    ["files"]=new JsonObject{["Example.Host.dll"]="sha256:"+hash,["Example.Domain.dll"]="sha256:"+hash}};
                Save(prefix+"a.json",proof);
            }
            Save("acceptance.json",input);
            JsonObject Check(string? approval=null) => new Lifecycle(box.FullName).Inspect(approval);
            var approved=Check().Text("sha256");
            var registration=Check(approved).Obj("registry");
            Assert.Equal(units?2:1,registration.Items("registrations").Count());
            var releases=registration.Items("releases").ToArray();
            Assert.Equal([1,12,77], releases.Select(r=>r.Number("revision")));
            Assert.Equal(["order"], releases[0]["services"]!.AsArray().Select(s=>s!.ToString()));
            var expected=registration.Items("registrations").Select(r=>r.Text("service")).Prepend("order");
            Assert.Equal(expected.Order(), releases[1]["services"]!.AsArray().Select(s=>s!.ToString()).Order());
            Assert.True(JsonNode.DeepEquals(releases[0]["services"],releases[2]["services"]));
            VerifyExport(box,approved);
            Assert.Throws<InvalidDataException>(()=>Check(new string('f',64)));
            input["revisions"]![1]=2;
            Save("acceptance.json",input);
            Assert.Throws<InvalidDataException>(()=>Check(approved));
            input["revisions"]![1]=1;
            Save("acceptance.json",input);
            Assert.Throws<InvalidDataException>(()=>Check());
            input["revisions"]![1]=12;
            Save("acceptance.json",input);
            File.WriteAllText(Path.Combine(box.FullName,"extra.cs"),"");
            Assert.Throws<InvalidDataException>(()=>Check());
        }
        finally { box.Delete(true); }
    }

    private static void VerifyExport(DirectoryInfo bundle,string approved)
    {
        var tree=Directory.CreateTempSubdirectory("mcp-f4-stage-");
        try
        {
            var output=tree.CreateSubdirectory("artifacts/m4");
            var input=output.CreateSubdirectory("input");
            foreach (var file in bundle.GetFiles()) file.CopyTo(Path.Combine(input.FullName,file.Name));
            var data=new Lifecycle(input.FullName).Inspect(approved);
            File.WriteAllText(Path.Combine(output.FullName,"lifecycle.json"),Encode(data));
            var source=new JsonObject { ["approved"]=approved, ["files"]=Stage.Fingerprint(tree.FullName) };
            var path=Path.Combine(output.FullName,"source.json");
            File.WriteAllText(path,Encode(source));
            var id=Digest(source);
            Stage.Verify(tree.FullName,id);
            File.WriteAllText(Path.Combine(tree.FullName,"unexpected.cs"),"");
            Assert.Throws<InvalidDataException>(()=>Stage.Verify(tree.FullName,id));
            source["files"]=Stage.Fingerprint(tree.FullName);
            File.WriteAllText(path,Encode(source));
            Assert.Throws<InvalidDataException>(()=>Stage.Verify(tree.FullName,id));
        }
        finally { tree.Delete(true); }
    }
}
