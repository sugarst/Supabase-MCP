using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Canonical;

// Build a disposable offline tree. Never run the submitted bundle or import its build settings.
internal static class Stage
{
    private const string Out = "artifacts/m4";
    private const string Source = Out+"/source.json";
    private static readonly string[] Inputs =
    [
        "Directory.Build.props","Directory.Build.targets","Directory.Packages.props","global.json","NuGet.Config","LICENSE","NOTICE",
        "catalog","deploy/k3s","docs/migrations","tests/GenericMcp.K3s.Runner","tests/GenericMcp.Integration.Runner",
        "tests/GenericMcp.Delegation.Tests/entry-contract.json","tests/k3s/lifecycle-client.mjs",
        ":(exclude)deploy/k3s/provision.py",":(exclude)deploy/k3s/Provision.cs",
        "tools/GenericMcp.Catalog/*.cs","tools/GenericMcp.Catalog/*.csproj","tools/GenericMcp.Catalog/packages.lock.json",
        "tools/workbuddy/Start-WorkBuddy.ps1","tools/workbuddy/relay.mjs","tools/workbuddy/discover.mjs","tools/workbuddy/oauth.mjs",
        "tools/GenericMcp.Governance","tools/GenericMcp.Release","samples/OrderExtension/OrderExtension.targets",
        "samples/InventoryMcp/database","samples/OrderExtension/database","src/GenericMcp.Host/appsettings.json"
    ];

    private static string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { RedirectStandardOutput=true, UseShellExecute=false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process=Process.Start(info)!;
        var output=process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(60000)) { process.Kill(true); throw new TimeoutException(); }
        Require(process.ExitCode==0,"git archive failed");
        return output.GetAwaiter().GetResult().Trim();
    }

    internal static JsonObject Fingerprint(string root)
    {
        var hashes=new JsonObject();
        void Visit(string folder)
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                var attr=File.GetAttributes(path);
                Require(!attr.HasFlag(FileAttributes.ReparsePoint),"linked platform input");
                if (attr.HasFlag(FileAttributes.Directory)) { Visit(path); continue; }
                var name=Path.GetRelativePath(root,path).Replace('\\','/');
                if (name==Source) continue;
                using var file=File.OpenRead(path);
                hashes.Add(name,Convert.ToHexStringLower(SHA256.HashData(file)));
            }
        }
        Visit(root);
        return hashes;
    }

    internal static void Verify(string root,string expected)
    {
        var source=Path.Combine(root,Source);
        Require(new DirectoryInfo(root).LinkTarget==null && new FileInfo(source).LinkTarget==null,"linked stage");
        var files=Fingerprint(root);
        var record=Read(source);
        Require(Digest(record)==expected && JsonNode.DeepEquals(files,record["files"]),"changed platform inputs");
        var data=new Lifecycle(Path.Combine(root,Out,"input")).Inspect(record.Text("approved"));
        Require(JsonNode.DeepEquals(Read(Path.Combine(root,Out,"lifecycle.json")),data),"changed registration");
    }

    internal static string Create(string bundle,string approved,string platform,string evidence,string destination)
    {
        var input=new Lifecycle(bundle);
        var data=input.Inspect(approved);
        var revision=Git("rev-parse","--verify","HEAD");
        Require(Regex.IsMatch(revision,@"\A[0-9a-f]{40}\z"),"invalid revision");
        destination=Path.GetFullPath(destination);
        var parent=Path.GetDirectoryName(destination);
        Require(Directory.Exists(parent) && !Path.Exists(destination),"expected new destination");
        var temp=Directory.CreateDirectory(Path.Combine(parent!,".staging-"+Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var zip=Path.Combine(temp,"platform.zip");
            Git(["archive","--format=zip","--output="+zip,revision,"--",..Inputs]);
            ZipFile.ExtractToDirectory(zip,temp);
            File.Delete(zip);
            var output=Directory.CreateDirectory(Path.Combine(temp,Out)).FullName;
            var control=Directory.CreateDirectory(Path.Combine(output,"evidence")).FullName;
            var applicant=Directory.CreateDirectory(Path.Combine(output,"input")).FullName;
            foreach (var (file,bytes) in input.Members) File.WriteAllBytes(Path.Combine(applicant,file),bytes);
            void CopyJson(string from,string to,string name)
            {
                var path=Path.Combine(from,name+".json");
                Require(new FileInfo(path).LinkTarget==null,"linked control input");
                var target=Path.Combine(to,name+".json");
                File.Copy(path,target);
                Decode(File.ReadAllText(target));
            }
            foreach (var key in new[] { "images","refs","proofs","locks" }) CopyJson(platform,output,key);
            foreach (var key in new[] { "delegation","discovery","generic-extended","generic","inventory","order","stock" })
                CopyJson(evidence,control,key);
            var registry=Path.Combine(temp,"catalog","business");
            var profiles=Path.Combine(registry,"isolation-services.json");
            var isolation=Read(profiles);
            var locks=Path.Combine(output,"locks.json");
            var hashes=Read(locks);
            static void Save(string path,JsonNode value) => File.WriteAllText(path,Encode(value)+"\n");
            var single=data.Obj("case").Text("service");
            var workloads=data["workloads"]?.AsObject() ?? new JsonObject { [single]=data["builds"]!.DeepClone() };
            foreach (var (service,builds) in workloads)
            {
                var prefix=data["workloads"]==null?"":service+".";
                // Never overwrite a platform snapshot even when the applicant reuses its name.
                using (var target=new FileStream(Path.Combine(control,service+".json"),FileMode.CreateNew))
                    target.Write(input.Members[prefix+"sdk.json"]);
                isolation[service]=data.Obj("case").Text("isolation");
                hashes[service]=builds![0]!.Text("lock");
            }
            Save(profiles,isolation);
            Save(locks,hashes);
            Save(Path.Combine(registry,"partners.v1.json"),data.Obj("registry"));
            Save(Path.Combine(output,"lifecycle.json"),data);
            var source=new JsonObject { ["platform"]=revision, ["approved"]=approved, ["files"]=Fingerprint(temp) };
            Save(Path.Combine(temp,Source),source);
            var digest=Digest(source);
            Verify(temp,digest);
            Directory.Move(temp,destination);
            return digest;
        }
        finally { if (Directory.Exists(temp)) Directory.Delete(temp,true); }
    }
}
