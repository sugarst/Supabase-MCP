using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericMcp;

internal sealed record CatalogVersion<T>(string Policy, string Projection, int Revision, T Value)
{
    internal IReadOnlyDictionary<string,string>? Verifiers { get; init; }
}

// Only a hash of the random service proof reaches its verifier. Each role mounts its own
// directory. Read exactly the services/tools named by the candidate, never enumerate the volume.
internal static class CatalogVerifiers
{
    internal static IReadOnlyDictionary<string,string> Load(string directory, IEnumerable<string> names)
    {
        var result = new Dictionary<string,string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[a-z][a-z0-9]{0,23}(?:__[a-z][a-z0-9_]{0,63})?\z"))
                throw new InvalidDataException("Invalid verifier name.");
            var path = Path.Combine(directory, name);
            // Kubernetes projects each Secret key through ..data. Check the opened file,
            // not the length of the symlink, and read the same generation we measured.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length != 64) throw new InvalidDataException("Invalid verifier length.");
            var bytes = new byte[64];
            stream.ReadExactly(bytes);
            var hash = Encoding.ASCII.GetString(bytes);
            if (stream.ReadByte() != -1 || !hash.All(char.IsAsciiHexDigitLower) || !unique.Add(hash))
                throw new InvalidDataException("Missing or reused verifier.");
            result.Add(name, hash);
        }
        return result;
    }

    internal static string Digest(IReadOnlyDictionary<string,string> verifiers) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(string.Concat(
            verifiers.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}\n")))));

    internal static bool Matches(string proof, string hash) =>
        proof.Length == 64 && proof.All(char.IsAsciiHexDigit) &&
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.ASCII.GetBytes(proof)), Convert.FromHexString(hash));
}

// Both files are projected from one read-only volume. A file event is not approval.
// Even a torn read must match both hashes in the same live database record.
internal sealed class CatalogFiles<T>(string directory, Func<string, string, T> parse,
    Action<CatalogVersion<T>>? validate = null, Func<T,IReadOnlyDictionary<string,string>>? verifiers = null)
{
    private readonly object sync = new();
    private CatalogVersion<T>? prepared;
    private CatalogVersion<T>? previous;
    private int requiredRevision;
    private string? requiredPolicy, requiredProjection;
    private CatalogVersion<T>? active;
    private long refreshAt;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private static byte[] Read(string root, string file)
    {
        using var stream = new FileStream(Path.Combine(root, file), FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        if (stream.Length is < 2 or > 1048576) throw new InvalidDataException("Invalid catalog size.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Unstable catalog.");
        return bytes;
    }

    private CatalogVersion<T> Load(string root, string prefix, CatalogVersion<T>? cached)
    {
        var policy = Read(root, prefix + "delegation.json");
        var projection = Read(root, prefix + "generic.json");
        var p = Convert.ToHexStringLower(SHA256.HashData(policy));
        var g = Convert.ToHexStringLower(SHA256.HashData(projection));
        if (cached is { } known && known.Policy == p && known.Projection == g)
        {
            if (verifiers != null && CatalogVerifiers.Digest(verifiers(known.Value)) != CatalogVerifiers.Digest(known.Verifiers!))
                throw new InvalidDataException("Verifier set changed under the same revision.");
            return known;
        }
        var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
        using var a = JsonDocument.Parse(policy, options);
        using var b = JsonDocument.Parse(projection, options);
        var revision = a.RootElement.GetProperty("revision").GetInt32();
        var id = a.RootElement.GetProperty("releaseId").GetString();
        if (revision <= 0 || string.IsNullOrEmpty(id) || id != b.RootElement.GetProperty("releaseId").GetString())
            throw new InvalidDataException("Inconsistent catalog release.");
        var value = parse(Utf8.GetString(policy), Utf8.GetString(projection));
        var next = new CatalogVersion<T>(p, g, revision, value) { Verifiers = verifiers?.Invoke(value) };
        if (active?.Policy == p && verifiers != null &&
            CatalogVerifiers.Digest(active.Verifiers!) != CatalogVerifiers.Digest(next.Verifiers!))
            throw new InvalidDataException("Active proofs cannot be replaced in place.");
        validate?.Invoke(next);
        return next;
    }

    internal CatalogVersion<T> Prepare()
    {
        lock (sync)
        {
            // Pin Kubernetes' atomic projection. A retired generation may disappear during a
            // read. In that case fail this refresh rather than combining files across updates.
            var volume = new DirectoryInfo(Path.Combine(directory, "..data"));
            var root = volume.LinkTarget == null ? directory : volume.ResolveLinkTarget(true)!.FullName;
            var next = Load(root, "", prepared);
            CatalogVersion<T>? prior = null;
            if (File.Exists(Path.Combine(root, "transition.json")) ||
                File.Exists(Path.Combine(root, "previous-delegation.json")) ||
                File.Exists(Path.Combine(root, "previous-generic.json")))
            {
                prior = Load(root, "previous-", previous ?? active);
                using var manifest = JsonDocument.Parse(Read(root, "transition.json"),
                    new JsonDocumentOptions { AllowDuplicateProperties = false });
                var pair = manifest.RootElement;
                if (prior.Revision >= next.Revision ||
                    pair.GetProperty("previousPolicy").GetString() != prior.Policy ||
                    pair.GetProperty("previousProjection").GetString() != prior.Projection ||
                    pair.GetProperty("policy").GetString() != next.Policy ||
                    pair.GetProperty("projection").GetString() != next.Projection)
                    throw new InvalidDataException("Inconsistent catalog transition.");
            }
            previous = prior;
            prepared = next;
            return next;
        }
    }

    internal void Report(IHeaderDictionary headers, CatalogVersion<T> current)
    {
        headers["X-Catalog-Policy"] = current.Policy;
        headers["X-Catalog-Projection"] = current.Projection;
        headers["X-Catalog-Revision"] = current.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (sync)
        {
            if (prepared == null) return;
            if (prepared.Verifiers != null)
                headers["X-Catalog-Staged-Verifiers"] = CatalogVerifiers.Digest(prepared.Verifiers);
            headers["X-Catalog-Staged-Policy"] = prepared.Policy;
            headers["X-Catalog-Staged-Projection"] = prepared.Projection;
            headers["X-Catalog-Staged-Revision"] = prepared.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    // Only the Gateway uses a signed request as evidence that propagation is behind.
    internal void RequireRevision(int revision, string policy, string projection)
    {
        lock (sync)
        {
            if (revision <= requiredRevision) return;
            // A signed request may reach an idle replica before its next polling tick.
            // Refresh once on a newer head, never retry an already dispatched request.
            if (prepared == null || prepared.Revision < revision) refreshAt = 0;
            requiredRevision = revision;
            requiredPolicy = policy;
            requiredProjection = projection;
        }
    }

    private bool MatchesHead(CatalogVersion<T> version) =>
        version.Revision > requiredRevision || version.Revision == requiredRevision &&
        version.Policy == requiredPolicy && version.Projection == requiredProjection;

    internal void ReportStaged(IHeaderDictionary headers)
    {
        lock (sync)
        {
            var next = Candidate();
            // A verified active version may keep serving after a bad refresh, but cannot
            // acknowledge a candidate. A signed request for a missing newer head fences it.
            var serving = next == null ? active : previous ?? next;
            // A staged future version cannot prove we can serve the signed head.
            // During a transition only the exact prior or the exact activated pair qualifies.
            if (next != null && previous != null && requiredRevision != 0)
            {
                serving = requiredRevision == next.Revision ? next : previous;
                if (serving.Revision != requiredRevision)
                    throw new InvalidDataException("Missing signed catalog during transition.");
            }
            if (serving == null || !MatchesHead(serving) ||
                active != null && (next ?? serving).Revision < active.Revision)
                throw new InvalidDataException("No prepared directory.");
            Report(headers, active != null && active.Revision > serving.Revision ? active : serving);
        }
    }

    private CatalogVersion<T>? Candidate()
    {
        lock (sync)
        {
            if (Environment.TickCount64 < refreshAt) return prepared;
            refreshAt = Environment.TickCount64 + 500;
            try { return Prepare(); }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Only an independently revalidated current version can continue to serve.
                prepared = null;
                return null;
            }
        }
    }

    internal async Task<CatalogVersion<T>> ResolveAsync(
        Func<CatalogVersion<T>, CancellationToken, Task<bool>> approved, CancellationToken ct)
    {
        CatalogVersion<T>? candidate, initial;
        lock (sync)
        {
            candidate = Candidate();
            initial = previous;
        }
        if (candidate == null || !await approved(candidate, ct))
        {
            if (initial != null && initial != candidate && await approved(initial, ct))
                candidate = initial;
            else
            {
                var prior = Volatile.Read(ref active);
                if (prior != null && prior != candidate && await approved(prior, ct) &&
                    ReferenceEquals(prior, Volatile.Read(ref active))) candidate = prior;
                else throw new InvalidOperationException("No verified active catalog.");
            }
        }
        lock (sync)
        {
            if (!MatchesHead(candidate) ||
                requiredRevision != 0 && prepared != null && previous == null && candidate.Revision < prepared.Revision ||
                active != null && (candidate.Revision < active.Revision ||
                candidate.Revision == active.Revision &&
                (active.Projection != candidate.Projection || active.Policy != candidate.Policy ||
                 verifiers != null && !ReferenceEquals(active, candidate) &&
                 CatalogVerifiers.Digest(active.Verifiers!) != CatalogVerifiers.Digest(candidate.Verifiers!))))
                throw new InvalidOperationException("Stale catalog.");
            active = candidate;
        }
        return candidate;
    }
}
