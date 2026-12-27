using static Canonical;

try
{
    switch (args)
    {
        case ["release",var destination]:
            FrozenProfile.Check(ReleasePlan.Evidence,destination);
            Console.WriteLine("Recompiled and verified read-only candidate");
            break;
        case ["governed",_,_] or ["governed",_,_,"business" or "partners"] or ["governed",_,_,"partners","lifecycle"]:
            Governed.Generate(args[1],args[2],args.Length>3?args[3]:"business",args.Length==5);
            break;
        case ["rehearse"] or ["rehearse",_]:
            Console.WriteLine(ReleasePlan.Rehearse(args.Length==2 ? args[1] :
                Path.Combine(ReleasePlan.Evidence,"rehearsal-dotnet-"+Guid.NewGuid().ToString("N"))));
            break;
        case ["plan",var request]:
            Console.Write(Candidate.Pretty(ReleasePlan.Plan(Read(request))));
            break;
        case ["activation",var input,var approval]:
            Console.WriteLine(ReleasePlan.Activation(ReleasePlan.Plan(Read(input)),Read(approval)));
            break;
        case ["business"] or ["business","--inventory-only"] or ["business","--partners"]:
            var profile=args.Length==1?"business":args[1][2..];
            var evidence=Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") ?? "artifacts/catalog";
            var imageFile=Environment.GetEnvironmentVariable("MCP_CATALOG_IMAGES");
            var images=string.IsNullOrEmpty(imageFile)?null:Read(imageFile);
            var root=Path.Combine(evidence,profile+(images==null?"":"-pinned"));
            var releases=new Business(profile,evidence).Generate(images).ToArray();
            Require(!Path.Exists(root),"candidate directory already exists");
            foreach (var release in releases) Candidate.Write(Path.Combine(root,"r"+release.Number),release.Files);
            Console.WriteLine("Unapproved offline candidates: "+root);
            break;
        case ["capture"] or ["capture","--evidence",_]:
            await Capture.Run(args.Length==3 ? args[2] : null);
            break;
        case ["check"] or ["check",_] or ["check",_,"--compare-node"]:
            var output = args.Length>=2 ? args[1] : Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") ?? "artifacts/catalog";
            var report = FrozenProfile.Check(output);
            if (args.Length==3)
                Require(System.Text.Json.Nodes.JsonNode.DeepEquals(report, Read(Path.Combine(output,"report.json"))),
                    "Node and .NET catalog reports disagree");
            Console.WriteLine(Encode(report));
            break;
        case ["check-overlays"]:
            Overlays.Check();
            break;
        case ["baseline", .. var parameters]:
            var business = parameters.FirstOrDefault()=="--business-only";
            var dirs = parameters.Skip(business?1:0).ToArray();
            if (dirs.Length==0) dirs=[Environment.GetEnvironmentVariable("MCP_CATALOG_OUTPUT") ?? "artifacts/catalog"];
            foreach (var dir in dirs)
            {
                Catalog.Baseline(dir,business);
                Console.WriteLine($"F0 frozen contracts verified: {dir}");
            }
            break;
        case ["verify-bundle",var directory,var digest]:
            Catalog.Verify(directory,digest);
            Console.WriteLine("Verified release archive");
            break;
        case ["implementation",var file, ..] when args.Length <= 3:
            Console.WriteLine(Encode(Catalog.Implementation(Read(file),args.Length==3 ? Read(args[2]) : null)));
            break;
        default:
            Console.Error.WriteLine("GenericMcp.Catalog governed DIR COMMIT [business|partners [lifecycle]]");
            Console.Error.WriteLine("GenericMcp.Catalog rehearse [NEW_DIR] | plan REQUEST | activation REQUEST APPROVAL");
            Console.Error.WriteLine("GenericMcp.Catalog release NEW_DIR | business [--inventory-only|--partners]");
            Console.Error.WriteLine("GenericMcp.Catalog capture [--evidence DIR]");
            Console.Error.WriteLine("GenericMcp.Catalog check [DIR [--compare-node]] | baseline [--business-only] [DIR ...] | check-overlays | verify-bundle DIR SHA256 | implementation REQUEST [APPROVED]");
            return 2;
    }
    return 0;
}
catch (Exception e)
{
    Console.Error.WriteLine(e is InvalidDataException ? e.Message : "Catalog verification failed");
    return 1;
}
