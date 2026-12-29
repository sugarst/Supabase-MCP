using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GenericMcp;

internal sealed record CatalogVersion<T>(string Policy, string Projection, int Revision, T Value);

// Both files are projected from one read-only volume. A file event is not approval.
// Even a torn read must match both hashes in the same live database record.
internal sealed class CatalogFiles<T>(string directory, Func<string, string, T> parse,
    Action<CatalogVersion<T>>? validate = null)
{
    private readonly object sync = new();
    private CatalogVersion<T>? prepared;
    private CatalogVersion<T>? active;
    private long refreshAt;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private byte[] Read(string file)
    {
        using var stream = new FileStream(Path.Combine(directory, file), FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        if (stream.Length is < 2 or > 1048576) throw new InvalidDataException("Invalid catalog size.");
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("Unstable catalog.");
        return bytes;
    }

    internal CatalogVersion<T> Prepare()
    {
        lock (sync)
        {
            var policy = Read("delegation.json");
            var projection = Read("generic.json");
            var p = Convert.ToHexStringLower(SHA256.HashData(policy));
            var g = Convert.ToHexStringLower(SHA256.HashData(projection));
            if (prepared is { } known && known.Policy == p && known.Projection == g) return known;
            var options = new JsonDocumentOptions { AllowDuplicateProperties = false };
            using var a = JsonDocument.Parse(policy, options);
            using var b = JsonDocument.Parse(projection, options);
            var revision = a.RootElement.GetProperty("revision").GetInt32();
            var id = a.RootElement.GetProperty("releaseId").GetString();
            if (revision <= 0 || string.IsNullOrEmpty(id) || id != b.RootElement.GetProperty("releaseId").GetString())
                throw new InvalidDataException("Inconsistent catalog release.");
            var value = parse(Utf8.GetString(policy), Utf8.GetString(projection));
            var next = new CatalogVersion<T>(p, g, revision, value);
            validate?.Invoke(next);
            return prepared = next;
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
            headers["X-Catalog-Staged-Policy"] = prepared.Policy;
            headers["X-Catalog-Staged-Projection"] = prepared.Projection;
            headers["X-Catalog-Staged-Revision"] = prepared.Revision.ToString(System.Globalization.CultureInfo.InvariantCulture);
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
        var candidate = Candidate();
        if (candidate != null && await approved(candidate, ct))
        {
            lock (sync)
            {
                if (active != null && (candidate.Revision < active.Revision ||
                    candidate.Revision == active.Revision &&
                    (active.Projection != candidate.Projection || active.Policy != candidate.Policy)))
                    throw new InvalidOperationException("Stale catalog.");
                active = candidate;
            }
            return candidate;
        }

        var prior = Volatile.Read(ref active);
        if (prior != null && prior != candidate && await approved(prior, ct) &&
            ReferenceEquals(prior, Volatile.Read(ref active))) return prior;
        throw new InvalidOperationException("No verified active catalog.");
    }
}
