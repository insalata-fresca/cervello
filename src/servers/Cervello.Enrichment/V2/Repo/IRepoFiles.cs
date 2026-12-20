namespace Cervello.Enrichment.V2.Repo;

/// <summary>One entry of a directory listing: a file (<c>file</c>) or a sub-directory (<c>dir</c>) with its git blob sha.</summary>
public sealed record RepoEntry(string Name, string Path, string Sha, bool IsDirectory);

/// <summary>A file read from the repository: its bytes and git blob sha.</summary>
public sealed record RepoFile(string Path, string Sha, byte[] Bytes);

/// <summary>Result of one write: the new blob sha and the commit sha (empty when the store has none).</summary>
public sealed record RepoWriteResult(string Sha, string Commit);

/// <summary>The expected blob sha no longer matches (or the file appeared / disappeared): re-read and re-apply.</summary>
public sealed class RepoConflictException(string path) : Exception($"sha conflict on {path}");

/// <summary>The store could not be reached or refused (maps to 502 git_unavailable). The message never carries a host or URL.</summary>
public sealed class RepoUnavailableException(string reason, Exception? inner = null) : Exception(reason, inner);

/// <summary>
/// Port for reading and writing files of <c>owner/cervello-map</c> main (decision A3). Writes are conditional on
/// the blob sha the caller read: <c>expectedSha == null</c> means "create, the file must not exist".
/// </summary>
public interface IRepoFiles
{
    /// <summary>Entries of a directory (empty when it does not exist). Not recursive.</summary>
    Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct);

    /// <summary>The file, or null when absent.</summary>
    Task<RepoFile?> ReadAsync(string path, CancellationToken ct);

    /// <summary>Create (<paramref name="expectedSha"/> null) or update by sha; throws <see cref="RepoConflictException"/> on a mismatch.</summary>
    Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct);
}
