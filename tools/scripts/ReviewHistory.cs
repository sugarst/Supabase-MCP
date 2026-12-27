#:property PublishAot=false
#:property RestorePackagesWithLockFile=false

// Read-only counterpart to tools/review-history.py. Never print input bytes or file names.
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

const string usage = "Usage: ReviewHistory.cs [--history] [--locations] [--pattern-file FILE]";
bool history = false, locations = false;
string? patternFile = null;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--history": history = true; break;
        case "--locations": locations = true; break;
        case "--pattern-file" when i + 1 < args.Length && !args[i + 1].StartsWith('-'):
            patternFile = args[++i];
            break;
        case var option when option.StartsWith("--pattern-file=", StringComparison.Ordinal):
            patternFile = option["--pattern-file=".Length..];
            break;
        case "-h" or "--help": Console.WriteLine(usage); return 0;
        default: Console.Error.WriteLine(usage); return 2;
    }
}

try
{
    // Latin1 maps each byte to one character. Fold only ASCII, as Python bytes re.I does.
    var rules = new Dictionary<string, Regex>
    {
        ["key"] = Rule(@"-----begin (?:openssh |ec |rsa |dsa |encrypted )?private key-----"),
        ["jwt"] = Rule(@"eyj[\w-]{8,}\.[\w-]{8,}\.[\w-]{8,}"),
        ["token"] = Rule(@"(?:gh[porsu]_|github_pat_|sb_secret_|xox[baprs]-)[\w-]{15,}"),
        ["uri"] = Rule(@"(?:postgres(?:ql)?|https?)://[^\s/:]+:[^@\s]{4,}@"),
        ["credential"] = Rule("""(?:password|anon[_-]?key|api[_-]?key|secret|token)\s*["']?\s*[:=]\s*["']?[a-z0-9_+/=-]{20,}"""),
        ["kube"] = Rule(@"(?:client-key-data|client-certificate-data|certificate-authority-data):\s*\S{20,}"),
        ["domain"] = Rule(@"(?<![\w.])[\w.-]+\.(?:lan|corp|internal)\b"),
        ["ip"] = Rule(@"(?<![\d.])(?:10\.\d{1,3}|192\.168|172\.(?:1[6-9]|2\d|3[01]))\.\d{1,3}\.\d{1,3}(?![\d.])"),
        ["path"] = Rule(@"[a-z]:[\\/](?:users|coderepos)[\\/]"),
        ["email"] = Rule(@"(?<![\w.+-])[\w.+-]+@[\w.-]+\.[a-z]{2,}")
    };
    if (patternFile != null)
    {
        var markers = Fold(File.ReadAllBytes(patternFile)).Split(['\r', '\n'])
            .Select(s => s.Trim(' ', '\t', '\v', '\f')).Where(s => s.Length > 0).Select(Regex.Escape).ToArray();
        if (markers.Length > 0) rules["site"] = Rule(string.Join('|', markers));
    }

    if (history && Git("rev-parse", "--is-shallow-repository").Trim() != "false")
    {
        Console.Error.WriteLine("Fetch full history before review.");
        return 1;
    }

    // Git otherwise limits the index to the current subdirectory.
    var records = history ? Git("rev-list", "--all", "--objects") :
        Git("ls-files", "--stage", "--full-name", "-z", "--", ":/");
    var kinds = new Dictionary<string, int>();
    var counts = new Dictionary<string, int>();
    using var batch = Start("cat-file", "--batch");
    var errors = batch.StandardError.BaseStream.CopyToAsync(Stream.Null);
    var stream = batch.StandardOutput.BaseStream;
    foreach (var record in records.Split(history ? '\n' : '\0', StringSplitOptions.RemoveEmptyEntries))
    {
        int separator = record.IndexOf(history ? ' ' : '\t');
        var meta = separator < 0 ? record : record[..separator];
        var path = separator < 0 ? "" : record[(separator + 1)..];
        var oid = history ? meta : meta.Split(' ')[1];
        batch.StandardInput.WriteLine(oid);
        var header = Header(stream);
        if (header.Length != 3 || header[0] != oid || !int.TryParse(header[2], out int size) || size < 0)
            throw new InvalidDataException();

        var bytes = new byte[size];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != '\n') throw new InvalidDataException();
        var kind = header[1];
        kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
        if (kind == "tree") continue;
        var data = Fold(bytes);
        if (kind == "commit")
        {
            int body = data.IndexOf("\n\n", StringComparison.Ordinal);
            data = body < 0 ? "" : data[(body + 2)..]; // Author metadata is reviewed separately.
        }
        data += "\n" + Fold(Encoding.Latin1.GetBytes(path));
        foreach (var (name, rule) in rules)
        {
            var match = rule.Match(data);
            if (!match.Success) continue;
            counts[name] = counts.GetValueOrDefault(name) + 1;
            if (locations)
                Console.WriteLine($"{name} {oid[..12]} {data.AsSpan(0, match.Index).Count('\n') + 1}");
        }
    }
    batch.StandardInput.Close();
    batch.WaitForExit();
    errors.GetAwaiter().GetResult();
    if (batch.ExitCode != 0) return batch.ExitCode;
    Console.WriteLine($"objects {Summary(kinds)} review {Summary(counts)}");
    return counts.Count == 0 ? 0 : 1;
}
catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException
    or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException or RegexMatchTimeoutException)
{
    Console.Error.WriteLine("Review incomplete. Check Git, the repository, and the optional pattern file.");
    return 1;
}

static Regex Rule(string expression) => new(expression, RegexOptions.ECMAScript, TimeSpan.FromSeconds(10));

static string Fold(byte[] data)
{
    for (int i = 0; i < data.Length; i++)
        if (data[i] is >= (byte)'A' and <= (byte)'Z') data[i] += 32;
    return Encoding.Latin1.GetString(data);
}

static string Summary(Dictionary<string, int> counts) =>
    "{" + string.Join(", ", counts.Select(pair => $"'{pair.Key}': {pair.Value}")) + "}";

static Process Start(params string[] arguments)
{
    var info = new ProcessStartInfo("git")
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true, StandardOutputEncoding = Encoding.Latin1, StandardInputEncoding = Encoding.ASCII
    };
    foreach (var arg in arguments) info.ArgumentList.Add(arg);
    var process = Process.Start(info) ?? throw new InvalidOperationException();
    process.StandardInput.NewLine = "\n";
    return process;
}

static string Git(params string[] arguments)
{
    using var process = Start(arguments);
    process.StandardInput.Close();
    var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    errors.GetAwaiter().GetResult();
    if (process.ExitCode != 0) throw new InvalidOperationException();
    return output;
}

// Do not mix a buffered text reader with the binary body on the same pipe.
static string[] Header(Stream stream)
{
    var header = new StringBuilder();
    while (header.Length < 128)
    {
        int b = stream.ReadByte();
        if (b == '\n') return header.ToString().Split(' ');
        if (b == -1) break;
        header.Append((char)b);
    }
    throw new InvalidDataException();
}
