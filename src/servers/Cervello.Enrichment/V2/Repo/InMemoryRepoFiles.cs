using System.Security.Cryptography;
using System.Text;

namespace Cervello.Enrichment.V2.Repo;

/// <summary>
/// In-memory <see cref="IRepoFiles"/> fake: git blob shas, conditional writes, an ordered write log, and
/// failure / conflict injection for tests. Also usable as the store of a fake-mode host.
/// </summary>
public sealed class InMemoryRepoFiles : IRepoFiles
{
    private readonly object _gate = new();
    private readonly SortedDictionary<string, byte[]> _files = new(StringComparer.Ordinal);
    private int _commitCounter;

    /// <summary>Every successful write, in order: (path, action, message).</summary>
    public List<(string Path, string Action, string Message)> Writes { get; } = [];

    /// <summary>When set, the next <c>n</c> writes throw <see cref="RepoUnavailableException"/> (a Forgejo outage).</summary>
    public int FailWritesAfter { get; set; } = -1;

    /// <summary>When > 0, the next <c>n</c> writes throw <see cref="RepoConflictException"/> (a concurrent writer).</summary>
    public int ConflictNextWrites { get; set; }

    public int ListCalls { get; private set; }
    public int ReadCalls { get; private set; }

    public static string BlobSha(byte[] bytes)
    {
        var header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        var all = new byte[header.Length + bytes.Length];
        header.CopyTo(all, 0);
        bytes.CopyTo(all, header.Length);
        return Convert.ToHexString(SHA1.HashData(all)).ToLowerInvariant();
    }

    public void Seed(string path, string text) { lock (_gate) _files[path] = Encoding.UTF8.GetBytes(text); }
    public void Seed(string path, byte[] bytes) { lock (_gate) _files[path] = bytes; }

    public string? Text(string path)
    {
        lock (_gate) return _files.TryGetValue(path, out var b) ? Encoding.UTF8.GetString(b) : null;
    }

    public IReadOnlyList<string> Paths()
    {
        lock (_gate) return _files.Keys.ToList();
    }

    public Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct)
    {
        lock (_gate)
        {
            ListCalls++;
            var trimmed = dir.Trim('/');
            var prefix = trimmed.Length == 0 ? "" : trimmed + "/";
            var seenDirs = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<RepoEntry>();
            foreach (var (p, b) in _files)
            {
                if (!p.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var rest = p[prefix.Length..];
                var slash = rest.IndexOf('/');
                if (slash < 0) result.Add(new RepoEntry(rest, p, BlobSha(b), false));
                else
                {
                    var d = rest[..slash];
                    if (seenDirs.Add(d)) result.Add(new RepoEntry(d, prefix + d, "tree", true));
                }
            }
            return Task.FromResult<IReadOnlyList<RepoEntry>>(result);
        }
    }

    public Task<RepoFile?> ReadAsync(string path, CancellationToken ct)
    {
        lock (_gate)
        {
            ReadCalls++;
            return Task.FromResult(_files.TryGetValue(path, out var b) ? new RepoFile(path, BlobSha(b), b) : null);
        }
    }

    public Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct)
    {
        lock (_gate)
        {
            if (FailWritesAfter == 0) throw new RepoUnavailableException("injected outage");
            if (FailWritesAfter > 0) FailWritesAfter--;
            if (ConflictNextWrites > 0) { ConflictNextWrites--; throw new RepoConflictException(path); }
            var exists = _files.TryGetValue(path, out var cur);
            if (expectedSha is null && exists) throw new RepoConflictException(path);
            if (expectedSha is not null && (!exists || BlobSha(cur!) != expectedSha)) throw new RepoConflictException(path);
            _files[path] = bytes;
            Writes.Add((path, exists ? "update" : "create", message));
            return Task.FromResult(new RepoWriteResult(BlobSha(bytes), $"c{++_commitCounter:D6}"));
        }
    }
}
