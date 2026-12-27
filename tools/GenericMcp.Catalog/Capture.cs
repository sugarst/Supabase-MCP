using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

internal static class Capture
{
    public static async Task Run(string? source)
    {
        var local=Read("catalog/business/capture.v1.json");
        var directory=Directory.CreateDirectory(Path.GetFullPath(Path.Combine("artifacts/catalog","run-"+Guid.NewGuid().ToString("N")))).FullName;
        Console.WriteLine("MCP_CATALOG_OUTPUT="+directory);
        var tests=new List<string> { "tests/GenericMcp.Tests","tests/GenericMcp.Delegation.Tests" };
        if (source!=null)
        {
            var partners=Read("catalog/business/partners.v1.json").Items("registrations")
                .ToDictionary(o=>o.Text("service"),o=>o.Text("snapshotSha256"),StringComparer.Ordinal);
            foreach (var name in local.Select(entry=>entry.Key).Concat(partners.Keys))
                Import(source,directory,name,partners.GetValueOrDefault(name));
        }
        else
        {
            foreach (var (_,file) in local)
            {
                var solution=file!.GetValue<string>();
                Require(Regex.IsMatch(solution,@"\Asamples/[a-zA-Z0-9]+/[a-zA-Z0-9]+\.slnx\z"),"unexpected solution");
                tests.Add(solution);
            }
        }

        foreach (var project in tests)
        {
            var info=new ProcessStartInfo("dotnet") { UseShellExecute=false };
            foreach (var option in new[] { "test",project,"-c","Release","--no-restore","-warnaserror",
                "--filter","FullyQualifiedName~CatalogSnapshot" }) info.ArgumentList.Add(option);
            info.Environment["MCP_CATALOG_OUTPUT"]=directory;
            using var child=Process.Start(info)!;
            using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
            try { await child.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { child.Kill(true); throw; }
            Require(child.ExitCode==0,"snapshot capture failed");
        }
        var report=FrozenProfile.Check(directory);
        File.WriteAllText(Path.Combine(directory,"report-dotnet.json"),Encode(report)+"\n");
        Console.WriteLine("PASS SDK evidence and frozen catalog");
    }

    internal static void Import(string source,string directory,string name,string? approved)
    {
        Require(Regex.IsMatch(name,@"\A[a-z][a-z0-9]{0,23}\z"),"invalid snapshot name");
        var file=new FileInfo(Path.Combine(source,name+".json"));
        Require(file.Exists && file.LinkTarget==null && file.Length<=1048576,"invalid snapshot");
        var data=File.ReadAllBytes(file.FullName);
        Require(approved==null || approved==Catalog.Hash(data),"unapproved partner snapshot");
        Parse(new UTF8Encoding(false,true).GetString(data));
        using var target=new FileStream(Path.Combine(directory,file.Name),FileMode.CreateNew);
        target.Write(data);
    }
}
