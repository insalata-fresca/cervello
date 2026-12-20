using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Cervello.Enrichment.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cervello.Enrichment.V2.Repo;

/// <summary>
/// <see cref="IRepoFiles"/> over the Forgejo contents REST API of <c>owner/cervello-map</c> - the SAME mechanism,
/// credentials (<see cref="IBearerProvider"/> audience <c>forgejo</c>) and configuration
/// (<c>CERVELLO_FORGEJO_BASE_URL</c> / <c>_REPO</c> / <c>_BASE_BRANCH</c>) as
/// <see cref="Adapters.ForgejoContentsPublisher"/>: create with POST (no sha), update with PUT carrying the
/// blob sha; a 409 / 422 means the sha is stale (<see cref="RepoConflictException"/>), anything else that
/// is not a success is <see cref="RepoUnavailableException"/> whose text never carries a URL or host.
/// </summary>
public sealed class ForgejoRepoFiles : IRepoFiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http;
    private readonly IBearerProvider _bearer;
    private readonly string _owner;
    private readonly string _repo;
    private readonly string _branch;
    private readonly ILogger _log;

    public ForgejoRepoFiles(HttpClient http, IBearerProvider bearer, EnrichmentConfig cfg, ILogger<ForgejoRepoFiles>? log = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _bearer = bearer ?? throw new ArgumentNullException(nameof(bearer));
        ArgumentNullException.ThrowIfNull(cfg);
        var parts = cfg.ForgejoRepo.Split('/', 2, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            throw new InvalidOperationException("CERVELLO_FORGEJO_REPO is invalid: expected 'owner/repo'.");
        _owner = parts[0];
        _repo = parts[1];
        _branch = cfg.ForgejoBaseBranch;
        _log = log ?? NullLogger<ForgejoRepoFiles>.Instance;
    }

    private string Url(string path)
    {
        var p = string.IsNullOrEmpty(path) ? "" : "/" + Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal);
        return $"/api/v1/repos/{_owner}/{_repo}/contents{p}";
    }

    private async Task<HttpRequestMessage> Request(HttpMethod method, string url, CancellationToken ct)
    {
        var bearer = await _bearer.GetBearerAsync(Adapters.ForgejoContentsPublisher.Audience, ct).ConfigureAwait(false);
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return req;
    }

    private async Task<HttpResponseMessage> Send(HttpRequestMessage req, CancellationToken ct)
    {
        try { return await _http.SendAsync(req, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) { throw new RepoUnavailableException("contents API unreachable", ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new RepoUnavailableException("contents API timed out", ex); }
    }

    /// <summary>Upper bound of listing pages followed for one directory (a 50 item page times this is far beyond any people directory).</summary>
    public const int MaxListPages = 500;

    /// <summary>
    /// The complete entries of a directory. The Forgejo contents API documents no paging for a directory (its
    /// swagger lists only <c>ref</c>) and returned a 766 entry directory whole on the live instance, but this
    /// adapter does not rely on that: when a response announces more (a <c>Link</c> header with <c>rel="next"</c>) the
    /// following pages are fetched with <c>page=N</c>, and when the server states a total
    /// (<c>X-Total-Count</c>) larger than what arrived the listing FAILS (502 git_unavailable) instead of
    /// returning a partial directory.
    /// </summary>
    public async Task<IReadOnlyList<RepoEntry>> ListAsync(string dir, CancellationToken ct)
    {
        var baseUrl = $"{Url(dir.Trim('/'))}?ref={Uri.EscapeDataString(_branch)}";
        var list = new List<RepoEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var raw = 0;
        for (var page = 1; page <= MaxListPages; page++)
        {
            using var req = await Request(HttpMethod.Get, page == 1 ? baseUrl : $"{baseUrl}&page={page}", ct).ConfigureAwait(false);
            using var res = await Send(req, ct).ConfigureAwait(false);
            if (res.StatusCode == HttpStatusCode.NotFound && page == 1) return [];
            if (!res.IsSuccessStatusCode) throw new RepoUnavailableException($"list failed: {(int)res.StatusCode}");
            var hasNext = res.Headers.TryGetValues("Link", out var links) && links.Any(l => l.Contains("rel=\"next\"", StringComparison.Ordinal));
            long? total = res.Headers.TryGetValues("X-Total-Count", out var tc) && long.TryParse(tc.FirstOrDefault(), out var t) ? t : null;
            var items = 0;
            try
            {
                using var doc = await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    if (page == 1) return [];
                    throw new RepoUnavailableException("list is incomplete");
                }
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    items++;
                    var name = e.TryGetProperty("name", out var n) ? n.GetString() : null;
                    var path = e.TryGetProperty("path", out var p) ? p.GetString() : null;
                    var sha = e.TryGetProperty("sha", out var s) ? s.GetString() : null;
                    var type = e.TryGetProperty("type", out var ty) ? ty.GetString() : "file";
                    if (name is null || path is null || sha is null) continue;
                    if (!seen.Add(path)) throw new RepoUnavailableException("list is incomplete"); // a server that ignores page= repeats itself
                    list.Add(new RepoEntry(name, path, sha, type == "dir"));
                }
            }
            catch (JsonException ex) { throw new RepoUnavailableException("list returned an unreadable body", ex); }
            raw += items;
            if (hasNext)
            {
                if (items == 0) throw new RepoUnavailableException("list is incomplete");
                continue;
            }
            if (total is { } all && all > raw) throw new RepoUnavailableException("list is incomplete");
            return list;
        }
        throw new RepoUnavailableException("list is incomplete");
    }

    public async Task<RepoFile?> ReadAsync(string path, CancellationToken ct)
    {
        using var req = await Request(HttpMethod.Get, $"{Url(path)}?ref={Uri.EscapeDataString(_branch)}", ct).ConfigureAwait(false);
        using var res = await Send(req, ct).ConfigureAwait(false);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) throw new RepoUnavailableException($"read failed: {(int)res.StatusCode}");
        WireContent? wire;
        try { wire = await res.Content.ReadFromJsonAsync<WireContent>(Json, ct).ConfigureAwait(false); }
        catch (JsonException ex) { throw new RepoUnavailableException("read returned an unreadable body", ex); }
        if (wire?.Sha is null) return null;
        if (wire.Content is { Length: > 0 } && string.Equals(wire.Encoding, "base64", StringComparison.OrdinalIgnoreCase))
        {
            try { return new RepoFile(path, wire.Sha, Convert.FromBase64String(wire.Content.Replace("\n", "", StringComparison.Ordinal))); }
            catch (FormatException ex) { throw new RepoUnavailableException("read returned an unreadable body", ex); }
        }
        if (wire.Size is null or 0) return new RepoFile(path, wire.Sha, []);
        // large file: the contents API omits the body; fetch the raw bytes.
        using var raw = await Request(HttpMethod.Get, $"/api/v1/repos/{_owner}/{_repo}/raw/{Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal)}?ref={Uri.EscapeDataString(_branch)}", ct).ConfigureAwait(false);
        using var rres = await Send(raw, ct).ConfigureAwait(false);
        if (!rres.IsSuccessStatusCode) throw new RepoUnavailableException($"read failed: {(int)rres.StatusCode}");
        return new RepoFile(path, wire.Sha, await rres.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
    }

    public async Task<RepoWriteResult> WriteAsync(string path, byte[] bytes, string? expectedSha, string message, CancellationToken ct)
    {
        var content = Convert.ToBase64String(bytes);
        object payload = expectedSha is null
            ? new { content, message, branch = _branch }
            : new { content, message, branch = _branch, sha = expectedSha };
        using var req = await Request(expectedSha is null ? HttpMethod.Post : HttpMethod.Put, Url(path), ct).ConfigureAwait(false);
        req.Content = JsonContent.Create(payload, options: Json);
        using var res = await Send(req, ct).ConfigureAwait(false);
        if (res.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity) throw new RepoConflictException(path);
        if (!res.IsSuccessStatusCode) throw new RepoUnavailableException($"write failed: {(int)res.StatusCode}");
        string sha = "", commit = "";
        try
        {
            var wire = await res.Content.ReadFromJsonAsync<WireWrite>(Json, ct).ConfigureAwait(false);
            sha = wire?.Content?.Sha ?? "";
            commit = wire?.Commit?.Sha ?? "";
        }
        catch (JsonException) { /* a successful write with an odd body is still a write */ }
        if (commit.Length == 0) commit = sha;
        _log.LogInformation("cervello v2 git write: {Action} ({Bytes} bytes)", expectedSha is null ? "create" : "update", bytes.Length);
        return new RepoWriteResult(sha, commit);
    }

    private sealed record WireContent(
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("encoding")] string? Encoding,
        [property: JsonPropertyName("size")] long? Size);

    private sealed record WireWrite(
        [property: JsonPropertyName("content")] WireSha? Content,
        [property: JsonPropertyName("commit")] WireSha? Commit);

    private sealed record WireSha([property: JsonPropertyName("sha")] string? Sha);
}
