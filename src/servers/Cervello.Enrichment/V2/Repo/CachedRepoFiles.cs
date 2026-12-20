using System.Collections.Concurrent;

namespace Cervello.Enrichment.V2.Repo;

/// <summary>
/// Decorator implementing decision A3's read cache: file bytes cached by blob sha (a sha never changes
/// content), directory listings cached for a short TTL (default 30 s) and invalidated after the backend's
/// own writes. A read resolves the file's current sha from the (cached) parent listing, so an external edit
/// is seen within one TTL.
/// </summary>
public sealed class CachedRepoFiles : IRepoFiles
{
    private readonly IRepoFiles _inner;
    private readonly TimeSpan _ttl;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, byte[]> _bySha = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTime at, IReadOnlyList<RepoEntry> entries)> _lists = new(StringComparer.Ordinal);

    public CachedRepoFiles(IRepoFiles inner, TimeSpan? ttl = null, Func<DateTime>? now = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ttl = ttl ?? TimeSpan.FromSeconds(30);
        _now = now ?? (() => DateTime.UtcNow);
    }

    public async Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct)
    {
        var key = dir.Trim('/');
        if (_lists.TryGetValue(key, out var hit) && _now() - hit.at < _ttl) return hit.entries;
        var entries = await _inner.ListAsync(dir, ct).ConfigureAwait(false);
        _lists[key] = (_now(), entries);
        return entries;
    }

    public async Task<RepoFile?> ReadAsync(string path, CancellationToken ct)
    {
        var slash = path.LastIndexOf('/');
        var dir = slash < 0 ? "" : path[..slash];
        var name = slash < 0 ? path : path[(slash + 1)..];
        var listing = await ListAsync(dir, ct).ConfigureAwait(false);
        var entry = listing.FirstOrDefault(e => !e.IsDirectory && e.Name == name);
        if (entry is null) return null;
        if (_bySha.TryGetValue(entry.Sha, out var cached)) return new RepoFile(path, entry.Sha, cached);
        var file = await _inner.ReadAsync(path, ct).ConfigureAwait(false);
        if (file is null) { Invalidate(path); return null; }
        _bySha[file.Sha] = file.Bytes;
        return file;
    }

    public async Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct)
    {
        try
        {
            var result = await _inner.WriteAsync(path, bytes, expectedSha, message, ct).ConfigureAwait(false);
            _bySha[result.Sha] = bytes;
            return result;
        }
        finally
        {
            // own write (or a conflict that proves the cache is stale): the parent listing is no longer trusted
            Invalidate(path);
        }
    }

    private void Invalidate(string path)
    {
        var slash = path.LastIndexOf('/');
        _lists.TryRemove(slash < 0 ? "" : path[..slash], out _);
    }
}
