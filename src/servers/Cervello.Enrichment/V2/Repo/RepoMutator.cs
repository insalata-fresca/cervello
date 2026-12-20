using System.Text.Json.Nodes;

namespace Cervello.Enrichment.V2.Repo;

public sealed record MutateResult(string Action, string? Commit);

/// <summary>Read-modify-write of one file with the A3 retry: up to 3 attempts on a sha conflict, then 502 git_unavailable.</summary>
public static class RepoMutator
{
    public const int MaxAttempts = 3;

    /// <summary>
    /// <paramref name="apply"/> receives the current bytes (null when absent) and returns the new bytes, or
    /// null when nothing must change. It may run more than once (on a conflict) and must be pure.
    /// </summary>
    public static async Task<MutateResult> UpdateAsync(
        IRepoFiles repo, string path, Func<byte[]?, byte[]?> apply, string message, CancellationToken ct,
        IReadOnlyList<string>? alreadyWritten = null)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            try
            {
                var current = await repo.ReadAsync(path, ct).ConfigureAwait(false);
                var next = apply(current?.Bytes);
                if (next is null) return new MutateResult("unchanged", null);
                if (current is not null && current.Bytes.AsSpan().SequenceEqual(next)) return new MutateResult("unchanged", null);
                var res = await repo.WriteAsync(path, next, current?.Sha, message, ct).ConfigureAwait(false);
                return new MutateResult(current is null ? "created" : "updated", res.Commit);
            }
            catch (RepoConflictException) when (attempt < MaxAttempts) { /* re-read and re-apply */ }
            catch (RepoConflictException ex) { throw V2Exception.GitUnavailable("concurrent writes kept conflicting", Written(alreadyWritten), ex); }
            catch (RepoUnavailableException ex) { throw V2Exception.GitUnavailable(details: Written(alreadyWritten), inner: ex); }
        }
        throw V2Exception.GitUnavailable();
    }

    /// <summary>Wrap a read-side repository failure as 502 git_unavailable.</summary>
    public static async Task<T> Guard<T>(Func<Task<T>> read, IReadOnlyList<string>? alreadyWritten = null)
    {
        try { return await read().ConfigureAwait(false); }
        catch (RepoUnavailableException ex) { throw V2Exception.GitUnavailable(details: Written(alreadyWritten), inner: ex); }
    }

    private static JsonNode? Written(IReadOnlyList<string>? written)
    {
        if (written is null || written.Count == 0) return null;
        var arr = new JsonArray();
        foreach (var p in written) arr.Add(p);
        return new JsonObject { ["written"] = arr };
    }
}
