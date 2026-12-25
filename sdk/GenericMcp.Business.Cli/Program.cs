using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

// The trust anchor is the caller's approved task and verifier, never a file from the candidate.
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) {
    PropertyNameCaseInsensitive = false, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true
};
string? id = null, commit = null, taskHash = null, snapshot = null;
string[] changes = [];
int Report(int code, string reason)
{
    string status = code switch { 0 => "PASS", 2 => "REJECTED", _ => "BLOCKED" };
    Console.WriteLine(JsonSerializer.Serialize(new { status, code, reason, taskId = id, taskHash, commit, changes, snapshot }));
    return code;
}

try
{
    if (args is not ["verify","--task",var file,"--format","json"])
        return Report(4,"Usage: mcpbiz verify --task FILE --format json");
    var bytes = File.ReadAllBytes(file);
    taskHash = Hash(bytes);
    var task = JsonSerializer.Deserialize<Work>(bytes, options) ?? throw new JsonException();
    id = task.TaskId;
    if (task.SpecVersion is not ("1.0" or "1.1") || task.ChangeClass != "R" ||
        !Regex.IsMatch(task.Base, @"\A[a-f0-9]{40}\z") ||
        !Regex.IsMatch(task.Service, @"\A[a-z][a-z0-9]{0,23}\z") ||
        !Regex.IsMatch(task.TaskId, @"\A[A-Za-z0-9_-]{1,64}\z") ||
        !Regex.IsMatch(task.Snapshot, @"\A[a-f0-9]{64}\z"))
        return Report(3,"AI007: invalid or unsupported task");
    if (!Regex.IsMatch(task.Tool, @"\A[a-z][a-z0-9]*__[a-z][a-z0-9_]*\z") || task.AllowedFiles.Length == 0)
        return Report(2,"AI006: invalid task tool or files");
    if (task.Capabilities is not [{ MaxCalls: 1, To: "id" }] ||
        string.IsNullOrWhiteSpace(task.Capabilities[0].From) || !Regex.IsMatch(task.Capabilities[0].Target, @"\Aget_[a-z][a-z0-9_]*\z"))
        return Report(3,"AI007: only one approved lookup is supported");
    var root = Directory.GetCurrentDirectory();
    string Git(params string[] a) => Run(root, "git", a).TrimEnd('\r','\n');
    if (Git("rev-parse","--show-prefix") != "" || Git("status","--porcelain","--untracked-files=all") != "")
        return Report(2,"AI001: require clean committed consumer root");
    commit = Git("rev-parse","HEAD");
    Git("merge-base","--is-ancestor",task.Base,commit);
    var allowed = task.AllowedFiles.ToHashSet(StringComparer.Ordinal);
    if (allowed.Count != task.AllowedFiles.Length || allowed.Any(p =>
        !Regex.IsMatch(p, @"\A[A-Za-z][A-Za-z0-9_]*\.(Domain|Tests)/[A-Za-z][A-Za-z0-9_]*\.cs\z")))
        return Report(2,"AI001: invalid path");
    var raw = Git("diff","--no-renames","--name-status","-z",task.Base,commit).Split('\0',StringSplitOptions.RemoveEmptyEntries);
    changes = raw.Where((_,i) => i%2 == 1).ToArray();
    if (changes.Length == 0 || !changes.Any(p => p.Contains(".Domain/"))) return Report(2,"AI001: missing rule");
    for (int i = 0; i < raw.Length; i += 2)
    {
        var path = raw[i+1];
        if (!allowed.Contains(path) || raw[i] != (path.Contains(".Domain/") ? "M" : "A") ||
            !Git("ls-tree",commit,"--",path).StartsWith("100644 blob ",StringComparison.Ordinal))
            return Report(2,"AI001: disallowed change");
    }

    // Export committed files only. Ignored MSBuild configuration, bin and obj cannot enter the build.
    var box = Directory.CreateTempSubdirectory("mcpbiz-").FullName;
    try
    {
        var zip = Path.Combine(box,"source.zip");
        Git("archive","--format=zip","--output="+zip,commit);
        ZipFile.ExtractToDirectory(zip, box);
        var solution = Path.GetFileName(Directory.GetFiles(box,"*.slnx").Single());
        var project = Path.GetFileNameWithoutExtension(solution);
        Suite? suite = null;
        if (task.SpecVersion == "1.1")
        {
            suite = Suite.Load(box, options, task);
            var selected = suite.Selected(task);
            if (allowed.Any(p => !p.StartsWith(project+"_"+selected.Name+".Domain/",StringComparison.Ordinal)))
                return Report(2,"AI001: R must stay inside the selected tool's domain");
        }
        else if (changes.Any(p => !p.StartsWith(project+".Domain/",StringComparison.Ordinal) &&
                             !p.StartsWith(project+".Tests/",StringComparison.Ordinal)))
            return Report(2,"AI001: unrelated project");
        // Run the approved tests first, without loading any candidate test code into their process.
        var extraTests = changes.Where(p => p.StartsWith(project+".Tests/",StringComparison.Ordinal))
            .ToDictionary(p => Path.Combine(box,p), p => File.ReadAllBytes(Path.Combine(box,p)));
        foreach (var path in extraTests.Keys) File.Delete(path);
        var evidence = Directory.CreateDirectory(Path.Combine(box,"observed")).FullName;
        Run(box,"dotnet",["restore",solution,"--locked-mode"]);
        Run(box,"dotnet",["build",solution,"-c","Release","--no-restore","-warnaserror"]);
        string[] domains = suite == null ? [project+".Domain"] :
            suite.Tools.Select(t => project+"_"+t.Name+".Domain").ToArray();
        foreach (var domain in domains)
        using (var stream = File.OpenRead(Path.Combine(box,domain,"bin","Release","net10.0",domain+".dll")))
        using (var pe = new PEReader(stream))
        {
            var meta = pe.GetMetadataReader();
            if (meta.GetString(meta.GetAssemblyDefinition().Name) != domain ||
                meta.AssemblyReferences.Any(r => meta.GetString(meta.GetAssemblyReference(r).Name) != "System.Runtime") ||
                meta.MethodDefinitions.Any(m => !meta.GetMethodDefinition(m).GetImport().Module.IsNil))
                return Report(2,"AI003: unapproved assembly or native import");
            foreach (var handle in meta.TypeReferences)
            {
                var type = meta.GetTypeReference(handle);
                string ns = meta.GetString(type.Namespace), name = meta.GetString(type.Name);
                // Roslyn emits DebuggableAttribute.DebuggingModes even in a Release assembly.
                if (ns == "" && name == "DebuggingModes" && type.ResolutionScope.Kind == HandleKind.TypeReference &&
                    meta.GetString(meta.GetTypeReference((TypeReferenceHandle)type.ResolutionScope).Name) == "DebuggableAttribute") continue;
                if (name.EndsWith("Attribute", StringComparison.Ordinal) && ns.StartsWith("System",StringComparison.Ordinal)) continue;
                if (ns != "System" || name is not ("Object" or "String" or "Boolean" or "Int32" or "Decimal" or
                    "Math" or "Guid" or "ArgumentException" or "ArgumentOutOfRangeException" or "InvalidOperationException"))
                    return Report(2,"AI003: unapproved domain type "+ns+"."+name);
            }
        }
        Run(box,"dotnet",["test",solution,"-c","Release","--no-build","--no-restore"],evidence);
        var observed = File.ReadAllBytes(Path.Combine(evidence,task.Service+".json"));
        snapshot = Hash(observed);
        if (snapshot != task.Snapshot) return Report(2,"AI004: SDK snapshot differs");
        using var doc = JsonDocument.Parse(observed, new JsonDocumentOptions {AllowDuplicateProperties=false});
        if (suite != null) suite.Verify(doc.RootElement);
        else
        {
            var sample = doc.RootElement.GetProperty("samples").EnumerateObject().Single();
            var lookup = sample.Value.GetProperty("lookup");
            var binding = task.Capabilities.Single();
            if (doc.RootElement.GetProperty("workload").GetProperty("service").GetString() != task.Service ||
                task.Tool != task.Service+"__"+sample.Name || lookup.GetProperty("name").GetString() != binding.Target ||
                !sample.Value.GetProperty("arguments").TryGetProperty(binding.From,out var value) ||
                value.GetGuid() != lookup.GetProperty("arguments").GetProperty(binding.To).GetGuid())
                return Report(3,"AI007: undeclared capability");
        }
        if (extraTests.Count != 0)
        {
            foreach (var test in extraTests) File.WriteAllBytes(test.Key,test.Value);
            var supplemental = Directory.CreateDirectory(Path.Combine(box,"supplemental")).FullName;
            Run(box,"dotnet",["test",solution,"-c","Release","--no-restore","-warnaserror"],supplemental);
        }
        return Report(0,"locked restore, compiled domain and contract verified");
    }
    finally { Directory.Delete(box,true); }
}
catch (JsonException) { return Report(2,"AI006: invalid JSON contract"); }
catch (InvalidDataException e) { return Report(2,e.Message); }
catch (Exception e) { return Report(4,"AI007: incomplete evidence ("+e.GetType().Name+")"); }

static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

static string Run(string cwd, string command, string[] arguments, string? output = null)
{
    var info = new ProcessStartInfo(command) { WorkingDirectory=cwd, UseShellExecute=false,
        RedirectStandardOutput=true, RedirectStandardError=true };
    foreach (var arg in arguments) info.ArgumentList.Add(arg);
    if (output != null) info.Environment["MCP_CATALOG_OUTPUT"] = output;
    using var p = Process.Start(info) ?? throw new InvalidOperationException();
    var stdout = p.StandardOutput.ReadToEndAsync();
    var stderr = p.StandardError.ReadToEndAsync();
    if (!p.WaitForExit(180000)) { p.Kill(true); throw new TimeoutException(); }
    Task.WaitAll(stdout, stderr);
    if (p.ExitCode != 0)
    {
        if (arguments[0]=="restore") throw new InvalidOperationException();
        throw new InvalidDataException(stdout.Result.Contains("AI003") ? "AI003: forbidden API" : "AI006: "+arguments[0]+" failed");
    }
    return stdout.Result;
}

internal sealed record Work(string SpecVersion, string TaskId, string ChangeClass, string Base, string Service,
    string Tool, string Snapshot, string[] AllowedFiles, Capability[] Capabilities);
internal sealed record Capability(string Target, string From, string To, int MaxCalls);
