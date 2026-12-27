#!/usr/bin/env -S dotnet run --file
#:property PublishAot=false
#:property RestorePackagesWithLockFile=false
#:include ../Command.cs

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

const string secret = "generic-mcp-data";
const string prefix = "postgresql://mcp_gateway:";
const string suffix = "@supabase-db.supabase.svc.cluster.local:5432/postgres?sslmode=verify-full&sslrootcert=/etc/generic-mcp/ca/root-ca.crt";
var here = Command.Here();
var (operation, config) = args switch
{
    ["--kubeconfig", var file, var action] => (action, file),
    [var action, "--kubeconfig", var file] => (action, file),
    _ => ("", "")
};
if (operation is not ("secret" or "database" or "storage") || !File.Exists(config))
{
    Console.Error.WriteLine("Usage: Provision.cs --kubeconfig FILE secret|database|storage");
    return 2;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
Task<string> Kube(string[] options, string? input = null) =>
    Command.Run("kubectl", ["--kubeconfig", Path.GetFullPath(config), "-n", "supabase", .. options], input, 90, cancel: stop.Token);
Task Execute(string script) =>
    Kube(["exec", "-i", "supabase-db-0", "-c", "db", "--", "psql", "-XAtq",
        "-v", "ON_ERROR_STOP=1", "-U", "supabase_admin", "postgres"], script);
static string RandomText(int bytes) => Convert.ToBase64String(RandomNumberGenerator.GetBytes(bytes))
    .TrimEnd('=').Replace('+', '-').Replace('/', '_');
string Sql(string name) => File.ReadAllText(Path.Combine(here, name)).ReplaceLineEndings("\n");

try
{
    switch (operation)
    {
        case "secret":
            if (!string.IsNullOrWhiteSpace(await Kube(["get", "secret", secret, "--ignore-not-found", "-o", "name"])))
                throw new InvalidDataException("Runtime secret already exists, refusing rotation");
            await Kube(["create", "-f", "-"], JsonSerializer.Serialize(new
            {
                apiVersion = "v1", kind = "Secret", metadata = new { name = secret },
                stringData = new { postgrest = prefix + RandomText(36) + suffix, confirmation = RandomText(48) }
            }));
            break;
        case "database":
            var encoded = (await Kube(["get", "secret", secret, "-o", "jsonpath={.data.postgrest}"])).Trim();
            var uri = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            var match = Regex.Match(uri, @"\A" + Regex.Escape(prefix) + "([A-Za-z0-9_-]{48})" + Regex.Escape(suffix) + @"\z");
            if (!match.Success) throw new InvalidDataException("Unexpected runtime database URI");
            var script = Regex.Replace(Sql("unified.sql"), @"(?m)^\\ir (.+)$", include =>
            {
                var body = Sql(include.Groups[1].Value);
                var boundary = new Regex(@"(?m)^(begin|commit);[ \t]*$");
                var markers = boundary.Matches(body);
                if (markers.Count != 2 || markers[0].Groups[1].Value != "begin" || markers[1].Groups[1].Value != "commit")
                    throw new InvalidDataException("Unexpected migration transaction boundaries");
                return boundary.Replace(body, "");
            });
            await Execute("\\set mcp_gateway_password " + match.Groups[1].Value + "\n" + script);
            break;
        case "storage":
            await Execute(Sql("storage.sql"));
            break;
    }
    Console.WriteLine($"{operation} complete");
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Provisioning interrupted or timed out. Check the target state before retrying.");
    return 1;
}
catch (Exception e)
{
    Console.Error.WriteLine(e is InvalidDataException ? e.Message : "Provisioning failed. Verify prerequisites, Secret and database state.");
    return 1;
}
