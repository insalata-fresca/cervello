using System.Text;
using Cervello.Enrichment.V2.Repo;
using Microsoft.Extensions.Logging;

namespace Cervello.Enrichment.V2;

/// <summary>The people directory as read through the repository port (contract 5.2).</summary>
public sealed class PeopleStore
{
    public const string Dir = "map/people";
    /// <summary>Cold-cache bound (F3): person files are fetched at most this many at a time.</summary>
    public const int MaxParallelReads = 8;

    private readonly IRepoFiles _repo;
    private readonly ILogger? _log;
    private int _lastUnreadableLogged;

    public PeopleStore(IRepoFiles repo, ILogger? log = null) { _repo = repo; _log = log; }

    public static string PathOf(string slug) => $"{Dir}/{slug}.md";

    /// <summary>
    /// The slugs that exist, from the directory listing alone (no file is read): enough to validate references.
    /// Files whose name starts with <c>_</c> are not people.
    /// </summary>
    public async Task<HashSet<string>> SlugsAsync(CancellationToken ct)
    {
        var entries = await RepoMutator.Guard(() => _repo.ListAsync(Dir, ct)).ConfigureAwait(false);
        return entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".md", StringComparison.Ordinal) && !e.Name.StartsWith('_'))
                      .Select(e => e.Name[..^3]).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Read the given files with bounded parallelism; the result keeps the order of <paramref name="paths"/>.</summary>
    private async Task<RepoFile?[]> ReadManyAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var results = new RepoFile?[paths.Count];
        using var gate = new SemaphoreSlim(MaxParallelReads);
        var tasks = paths.Select(async (path, i) =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { results[i] = await RepoMutator.Guard(() => _repo.ReadAsync(path, ct)).ConfigureAwait(false); }
            finally { gate.Release(); }
        }).ToArray();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    /// <summary>The display name of each given slug (read from its file); a slug whose file is unreadable maps to itself.</summary>
    public async Task<Dictionary<string, string>> NamesAsync(IEnumerable<string> slugs, CancellationToken ct)
    {
        var distinct = slugs.Distinct(StringComparer.Ordinal).ToList();
        var files = await ReadManyAsync(distinct.Select(PathOf).ToList(), ct).ConfigureAwait(false);
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < distinct.Count; i++)
        {
            var rec = files[i] is null ? null : PersonFiles.Parse(distinct[i], Encoding.UTF8.GetString(files[i]!.Bytes));
            names[distinct[i]] = rec?.Name ?? distinct[i];
        }
        return names;
    }

    /// <summary>
    /// All people except files whose name starts with <c>_</c>. A file that cannot be read as a person (no
    /// frontmatter, no name) is skipped but COUNTED (<see cref="PeopleSnapshot.Unreadable"/>) and reported by one
    /// content-free warning carrying the count only.
    /// </summary>
    public async Task<PeopleSnapshot> LoadAsync(CancellationToken ct)
    {
        var entries = await RepoMutator.Guard(() => _repo.ListAsync(Dir, ct)).ConfigureAwait(false);
        var wanted = entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".md", StringComparison.Ordinal) && !e.Name.StartsWith('_'))
                            .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        var files = await ReadManyAsync(wanted.Select(e => e.Path).ToList(), ct).ConfigureAwait(false);
        var people = new List<PersonRecord>();
        var unreadable = 0;
        for (var i = 0; i < wanted.Count; i++)
        {
            if (files[i] is null) continue; // vanished between the listing and the read
            var rec = PersonFiles.Parse(wanted[i].Name[..^3], Encoding.UTF8.GetString(files[i]!.Bytes));
            if (rec is null) unreadable++; else people.Add(rec);
        }
        if (unreadable != Interlocked.Exchange(ref _lastUnreadableLogged, unreadable) && unreadable > 0)
            _log?.LogWarning("cervello v2: {Count} person file(s) could not be read and were skipped", unreadable);
        return new PeopleSnapshot(people, unreadable);
    }
}

public sealed class PeopleSnapshot
{
    private readonly Dictionary<string, PersonRecord> _bySlug;
    public IReadOnlyList<PersonRecord> People { get; }
    /// <summary>Person files that were listed but could not be read as a person (counted, never rewritten).</summary>
    public int Unreadable { get; }

    public PeopleSnapshot(IReadOnlyList<PersonRecord> people, int unreadable = 0)
    {
        People = people;
        Unreadable = unreadable;
        _bySlug = people.ToDictionary(p => p.Slug, StringComparer.Ordinal);
    }

    public bool Exists(string slug) => _bySlug.ContainsKey(slug);
    public PersonRecord? Get(string slug) => _bySlug.GetValueOrDefault(slug);
}
