#!/usr/bin/env -S dotnet run --file
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false
#:include ../Command.cs

using System.Formats.Tar;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const string repo = "infra/generic-mcp-docs";
var here = Command.Here();
var root = Path.GetFullPath(Path.Combine(here, "../.."));
var output = Path.Combine(root, "artifacts", "docs");
var archive = Path.Combine(output, "candidate.tar");
var target = Path.Combine(output, "target.json");
var registry = Env("MCP_REGISTRY", "registry.example.invalid");
var origin = Env("MCP_DOCS_ORIGIN", "https://mcp.example.invalid");
var api = Env("MCP_EXPECTED_API", "");
string[] identity = [origin, registry, api];
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
if (args is not (["prepare"] or ["watch"] or ["publish", _] or ["inspect"]))
{
    Console.Error.WriteLine("Usage: Release.cs prepare|watch|inspect|publish APPROVED_VERSION");
    return 2;
}
try
{
    Host(origin);
    Host("https://" + registry);
    if (api != "") Host(api);
    if (args[0] == "watch")
    {
        string? previous = null;
        while (!stop.IsCancellationRequested)
        {
            var snapshot = string.Join('\n', Inputs().Order(StringComparer.Ordinal)
                .Select(path => path + File.GetLastWriteTimeUtc(path).Ticks));
            if (snapshot != previous)
            {
                try { await Candidate(true); }
                catch (Exception) when (!stop.IsCancellationRequested) { Console.Error.WriteLine("Local build failed. Waiting for edits."); }
                previous = snapshot;
            }
            await Task.Delay(3000, stop.Token);
        }
    }
    else await Candidate(args[0] == "prepare");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error is InvalidDataException ? error.Message : "Release failed. Inspect the local candidate and deployment state.");
    return 1;
}

static string Env(string key, string? fallback = null) => Environment.GetEnvironmentVariable(key) ?? fallback
    ?? throw new InvalidDataException($"Missing {key}");
static string Host(string value)
{
    if (!Regex.IsMatch(value, @"\Ahttps://[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?(?::[0-9]{1,5})?\z")
        || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Port <= 0
        || uri.Host.Split('.').Any(label => label.Length is 0 or > 63 || label.StartsWith('-') || label.EndsWith('-')))
        throw new InvalidDataException("Expected an HTTPS origin without credentials or path");
    return uri.Host;
}
static string Hash(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
IEnumerable<string> Inputs() => Directory.EnumerateFiles(root, "*.md")
    .Concat(Directory.EnumerateFiles(Path.Combine(root, "docs"), "*.md", SearchOption.AllDirectories))
    .Concat(new[] { "LICENSE", "NOTICE", "third-party.csv", "deploy/k3s/README.md", "templates/README.md",
        "src/GenericMcp.Core/README.md", "src/GenericMcp.Tools/Generated/README.md" }.Select(p => Path.Combine(root, p)));

Task<string> Run(string name, params string[] arguments) =>
    Command.Run(name, arguments, seconds: 600, cwd: root, capture: false, cancel: stop.Token);

async Task Build()
{
    Environment.SetEnvironmentVariable("MCP_DOCS_GATEWAY", "1");
    if (OperatingSystem.IsWindows()) await Run("cmd.exe", "/d", "/c", "npm.cmd", "--prefix", "site", "test");
    else await Run("npm", "--prefix", "site", "test");
    var temp = Directory.CreateDirectory(Path.Combine(output, Guid.NewGuid().ToString("N"))).FullName;
    try
    {
        var dist = Path.Combine(temp, "dist");
        var site = Path.Combine(root, "site", "dist-gateway");
        foreach (var file in Directory.EnumerateFiles(site, "*", SearchOption.AllDirectories))
        {
            var dest = Path.Combine(dist, Path.GetRelativePath(site, file));
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(file, dest);
        }
        foreach (var name in new[] { "LICENSE", "NOTICE", "THIRD_PARTY_NOTICES.md", "third-party.csv" })
            File.Copy(Path.Combine(root, name), Path.Combine(dist, name), true);
        File.Copy(Path.Combine(here, "nginx.conf"), Path.Combine(temp, "nginx.conf"));
        var id = Path.Combine(temp, "image-id");
        await Run("docker", "build", "--platform=linux/amd64", "--provenance=false", "--network=none",
            "--iidfile", id, "-f", Path.Combine(here,"Dockerfile"), temp);
        var image = File.ReadAllText(id).Trim();
        await Run("docker", "run", "--rm", "--read-only", "--network=none", "--cap-drop=ALL",
            "--tmpfs", "/tmp:rw,noexec,nosuid", image, "-t");
        var tar = Path.Combine(temp, "image.tar");
        await Run("docker", "save", "-o", tar, image);
        File.Move(tar, archive, true);
        File.WriteAllText(target, JsonSerializer.Serialize(identity));
    }
    finally { Directory.Delete(temp, true); }
}

async Task Candidate(bool prepare)
{
    if (prepare) await Build();
    if (JsonSerializer.Deserialize<string[]>(File.ReadAllText(target))?.SequenceEqual(identity) != true)
        throw new InvalidDataException("Target changed. Prepare a new candidate.");
    var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
    using (var reader = new TarReader(File.OpenRead(archive)))
    {
        while (reader.GetNextEntry() is { } entry)
        {
            if (entry.DataStream == null || (entry.Name != "index.json" && !entry.Name.StartsWith("blobs/sha256/"))) continue;
            using var bytes = new MemoryStream();
            await entry.DataStream.CopyToAsync(bytes, stop.Token);
            entries.Add(entry.Name, bytes.ToArray());
        }
    }
    byte[] Blob(string digest)
    {
        if (!Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z")
            || !entries.TryGetValue("blobs/sha256/" + digest[7..], out var bytes) || "sha256:" + Hash(bytes) != digest)
            throw new InvalidDataException("Image digest mismatch");
        return bytes;
    }
    var reference = JsonSerializer.Deserialize<JsonElement>(entries["index.json"]).GetProperty("manifests").EnumerateArray().Single();
    var digest = reference.GetProperty("digest").GetString()!;
    var manifest = Blob(digest);
    var image = JsonSerializer.Deserialize<JsonElement>(manifest);
    var layers = image.GetProperty("layers").EnumerateArray().Prepend(image.GetProperty("config"))
        .Select(item => item.GetProperty("digest").GetString()!).ToArray();
    foreach (var id in layers) Blob(id);
    var resources = File.ReadAllText(Path.Combine(here, "resources.yaml")).ReplaceLineEndings("\n")
        .Replace("IMAGE_DIGEST", digest).Replace("REGISTRY_HOST", registry).Replace("DOCS_HOST", Host(origin))
        + $"\n# origin {origin} api {api}\n";
    var version = Hash(Encoding.UTF8.GetBytes(resources))[..16];
    Console.WriteLine($"Image: {digest} Version: {version}");
    if (args[0] != "publish") return;
    if (args[1] != version) throw new InvalidDataException("Candidate changed. Review and approve the new version first.");
    if (api == "" || new[] { origin, "https://" + registry, api }.Any(url => Host(url).EndsWith(".invalid")))
        throw new InvalidDataException("Configure the target before preparing a release");
    foreach (var key in new[] { "MCP_GATEWAY_CA", "MCP_HARBOR_CA", "MCP_HARBOR_PASSWORD_FILE", "MCP_KUBECONFIG" })
        if (!File.Exists(Env(key))) throw new InvalidDataException($"Missing local file for {key}");
    if (string.IsNullOrWhiteSpace(Env("MCP_HARBOR_USER"))) throw new InvalidDataException("Missing Harbor user");
    Task<string> Kube(string[] options, string? input = null) => Command.Run("kubectl",
        ["--kubeconfig", Env("MCP_KUBECONFIG"), "--namespace=supabase", "--request-timeout=120s", .. options],
        input, 150, root, cancel: stop.Token);
    if (await Kube(["config", "view", "--minify", "-o", "jsonpath={.clusters[0].cluster.server}"]) != api)
        throw new InvalidDataException("Unexpected Kubernetes API endpoint");
    await Kube(["apply", "--dry-run=server", "-f", "-"], resources);
    await Upload(version, digest, reference.GetProperty("mediaType").GetString()!, manifest, layers, Blob);
    await Kube(["apply", "-f", "-"], resources);
    await Kube(["rollout", "status", "deployment/generic-mcp-docs", "--timeout=100s"]);
    await Run("node", Path.Combine(here, "verify.mjs"), Env("MCP_GATEWAY_CA"));
}

async Task Upload(string version, string digest, string mediaType, byte[] manifest, string[] layers, Func<string,byte[]> blob)
{
    var chain = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };
    chain.CustomTrustStore.ImportFromPemFile(Env("MCP_HARBOR_CA"));
    using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
    handler.SslOptions.CertificateChainPolicy = chain;
    var host = new Uri("https://" + registry);
    using var client = new HttpClient(handler) { BaseAddress = host, Timeout = TimeSpan.FromSeconds(120) };
    async Task<HttpResponseMessage> Request(HttpMethod method, string path, int[] expected,
        byte[]? bytes = null, string? contentType = null)
    {
        var url = new Uri(host, path);
        if (url.Authority != host.Authority || url.Scheme != "https" || url.UserInfo != "")
            throw new InvalidDataException("Unexpected Harbor location");
        using var request = new HttpRequestMessage(method, url);
        if (bytes != null)
        {
            request.Content = new ByteArrayContent(bytes);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType!);
        }
        var response = await client.SendAsync(request, stop.Token);
        if (expected.Contains((int)response.StatusCode)) return response;
        response.Dispose();
        throw new InvalidDataException($"Harbor {method} HTTP {(int)response.StatusCode}");
    }
    var password = File.ReadAllText(Env("MCP_HARBOR_PASSWORD_FILE")).Trim();
    client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(Env("MCP_HARBOR_USER") + ":" + password)));
    using var auth = await Request(HttpMethod.Get, $"/service/token?service=harbor-registry&scope=repository:{repo}:pull,push", [200]);
    client.DefaultRequestHeaders.Authorization = new("Bearer", (await auth.Content.ReadFromJsonAsync<JsonElement>(stop.Token)).GetProperty("token").GetString());
    var prefix = $"/v2/{repo}/";
    foreach (var id in layers)
    {
        using var exists = await Request(HttpMethod.Head, prefix + "blobs/" + id, [200, 404]);
        if (exists.IsSuccessStatusCode) continue;
        using var session = await Request(HttpMethod.Post, prefix + "blobs/uploads/", [202]);
        var location = new Uri(host, session.Headers.Location!);
        if (!location.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal) || location.Fragment != "")
            throw new InvalidDataException("Unexpected Harbor upload location");
        using var upload = await Request(HttpMethod.Put, location.AbsoluteUri + (location.Query == "" ? "?" : "&") + "digest=" + id,
            [201], blob(id), "application/octet-stream");
    }
    var path = prefix + "manifests/" + version;
    using var publish = await Request(HttpMethod.Put, path, [201], manifest, mediaType);
    client.DefaultRequestHeaders.Accept.ParseAdd(mediaType);
    using var result = await Request(HttpMethod.Head, path, [200]);
    if (result.Headers.GetValues("Docker-Content-Digest").Single() != digest)
        throw new InvalidDataException("Harbor returned a different image digest");
}
