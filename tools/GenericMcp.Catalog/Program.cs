using static Canonical;

try
{
    switch (args)
    {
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
