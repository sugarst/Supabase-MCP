using System.Text.Json.Nodes;
using static Canonical;

try
{
    if (args is ["trial",var export,var stageHash])
    {
        Console.WriteLine(Encode(Trial.Run(export,stageHash)));
        return 0;
    }
    if (args is [var command,var liveMode,var liveInputs,var bundleDir,"--approved",var approved,
        "--lab",var labFile,"--lab-sha256",var labDigest,..] &&
        (command=="verify-lab" && args.Length==10 || command=="execute" && args is [..,"--kubeconfig",_] && args.Length==12))
    {
        var images=Read(Path.Combine(liveInputs,"images.json"));
        var lab=ClusterTarget.Approve(labFile,labDigest,liveMode,approved,images);
        var ns="mcp-verify-"+liveMode+"-"+Guid.NewGuid().ToString("N")[..8];
        var items=LabDeployment.Render(liveMode,bundleDir,images,approved);
        var plan=LabPlan.Build(liveMode,ns,images,items);
        ClusterTarget.ValidatePlan(lab,plan);
        if (command=="verify-lab")
        {
            Console.WriteLine(Encode(Candidate.ObjOf(new {offlineOnly=true,approved,labDigest,planSha256=LabPlan.Approval(plan)})));
            return 0;
        }
        var target=new ClusterTarget(lab,Path.GetFullPath(args[11]),LabProcess.Bind("kubectl"));
        using var stop=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;stop.Cancel();};
        Console.Error.WriteLine("Disposable namespace "+ns);
        await LabRun.Run(target,liveMode,ns,plan,stop.Token);
        Console.WriteLine(Encode(Candidate.ObjOf(new {ns,approved,labDigest,cleaned=true,receipt=target.ReceiptDigest})));
        return 0;
    }
    if (args is ["simulate",var mode,var inputs,var archive,"--approved",var archiveHash])
    {
        var name="mcp-verify-"+mode+"-00000000";
        LabEvidence.Owner(mode,name);
        var images=Read(Path.Combine(inputs,"images.json"));
        LabEvidence.Digests(images);
        var items=LabDeployment.Render(mode,archive,images,archiveHash);
        var plan=LabPlan.Build(mode,name,images,items);
        var target=new LabSimulation();
        using var cancel=new CancellationTokenSource();
        Console.CancelKeyPress+=(_,e)=>{e.Cancel=true;cancel.Cancel();};
        await LabRun.Run(target,mode,name,plan,cancel.Token);
        Console.WriteLine(Encode(Candidate.ObjOf(new {offlineOnly=true,profile=mode,planSha256=LabPlan.Approval(plan),cleaned=target.Cleaned,steps=target.Trace})));
        return 0;
    }
    if (args is ["report",var profile,var folder,var savedNamespace])
    {
        var result=LabEvidence.Verify(profile,folder,savedNamespace);
        Console.WriteLine(Encode(new JsonObject {["profile"]=profile,["sha256"]=Digest(result),["offlineOnly"]=true}));
        return 0;
    }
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
        foreach (var metric in new[]{"direct","order","read"})
            results.Add(metric,Read(Path.Combine(args.Length==2 ? args[1] : "artifacts/p2lab",metric+".json")));
        var failures = Benchmarks.Assess(results);
        Console.WriteLine(Encode(new JsonObject { ["failures"]=failures }));
        return failures.Count==0 ? 0 : 1;
    }
    Console.Error.WriteLine("verify-lab PROFILE INPUTS ARCHIVE --approved HASH --lab LAB --lab-sha256 HASH");
    Console.Error.WriteLine("execute PROFILE INPUTS ARCHIVE --approved HASH --lab LAB --lab-sha256 HASH --kubeconfig PATH");
    Console.Error.WriteLine("GenericMcp.K3s.Runner simulate PROFILE INPUTS ARCHIVE --approved SHA256 | report PROFILE INPUTS NAMESPACE");
    Console.Error.WriteLine("inspect BUNDLE [APPROVED_HASH] | gate [directory] | window < probe.log | realm < synthetic.json > lab.json");
    Console.Error.WriteLine("stage BUNDLE --approved HASH --platform LOCKS --evidence SNAPSHOTS --destination NEW_DIR | verify-stage DIR STAGE_HASH | trial DIR STAGE_HASH");
    return 2;
}
catch (Exception error)
{
    Console.Error.WriteLine(error is InvalidDataException ? error.Message : "Invalid or incomplete lab evidence.");
    return 1;
}
