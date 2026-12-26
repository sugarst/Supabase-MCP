using System.Text.Json.Nodes;
using static Canonical;

try
{
    if (args is ["stage",var bundle,"--approved",var digest,"--platform",var platform,"--evidence",var evidence,"--destination",var dest])
    {
        Console.WriteLine(Stage.Create(bundle,digest,platform,evidence,dest));
        return 0;
    }
    if (args is ["verify-stage",var tree,var expected])
    {
        Stage.Verify(tree,expected);
        Console.WriteLine("Verified offline platform and approved registration");
        return 0;
    }
    if (args is ["realm"] && Console.IsInputRedirected && Console.IsOutputRedirected)
    {
        var values = Decode(Console.In.ReadToEnd()).AsArray();
        Require(values.Count == 2,"two values required");
        Console.WriteLine(Encode(Realm.Create(values[0]!.GetValue<string>(),values[1]!.GetValue<string>())));
        return 0;
    }
    if (args is ["inspect", var directory, ..] && args.Length <= 3)
    {
        var data = new Lifecycle(directory).Inspect(args.Length==3 ? args[2] : null);
        Console.WriteLine(Encode(new JsonObject { ["case"]=data["case"]!.DeepClone(),
            ["sha256"]=data.Text("sha256"), ["files"]=data["hashes"]!.DeepClone() }));
        return 0;
    }
    if (args is ["window"])
    {
        Console.WriteLine(Encode(Benchmarks.Window(Console.In.ReadToEnd().Split('\n'))));
        return 0;
    }
    if (args is ["gate"] or ["gate",_])
    {
        var results = new JsonObject();
        foreach (var mode in new[]{"direct","order","read"})
            results.Add(mode,Read(Path.Combine(args.Length==2 ? args[1] : "artifacts/p2lab",mode+".json")));
        var failures = Benchmarks.Assess(results);
        Console.WriteLine(Encode(new JsonObject { ["failures"]=failures }));
        return failures.Count==0 ? 0 : 1;
    }
    Console.Error.WriteLine("GenericMcp.K3s.Runner inspect BUNDLE [APPROVED_HASH] | gate [directory] | window < probe.log | realm < synthetic.json > lab.json");
    Console.Error.WriteLine("stage BUNDLE --approved HASH --platform LOCKS --evidence SNAPSHOTS --destination NEW_DIR | verify-stage DIR STAGE_HASH");
    return 2;
}
catch (Exception)
{
    Console.Error.WriteLine("Invalid or incomplete lab evidence.");
    return 1;
}
