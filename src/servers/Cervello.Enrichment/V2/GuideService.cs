using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>
/// <c>GET /v2/guide/{task}</c> (contract 6.1): <c>guide/&lt;task&gt;.md</c> of <c>owner/cervello-map</c> through the
/// repository port, with the built-in text (embedded resource) when the file is absent or the store fails.
/// A git failure is never an error here: the answer is the built-in text.
/// </summary>
public sealed class GuideService
{
    public static readonly string[] Tasks = ["ingest", "recall", "people"];
    private readonly IRepoFiles _repo;

    public GuideService(IRepoFiles repo) => _repo = repo;

    public static string Builtin(string task)
    {
        var asm = typeof(GuideService).Assembly;
        using var s = asm.GetManifestResourceStream($"Cervello.Enrichment.V2.Guides.{task}.md")
                      ?? throw new InvalidOperationException($"embedded guide '{task}' is missing");
        using var r = new StreamReader(s, new UTF8Encoding(false));
        return r.ReadToEnd();
    }

    public async Task<JsonObject> GetAsync(string task, CancellationToken ct)
    {
        if (!Tasks.Contains(task, StringComparer.Ordinal))
            throw V2Exception.NotFound("unknown_task", "unknown guide task; use ingest, recall or people");
        try
        {
            var file = await _repo.ReadAsync($"guide/{task}.md", ct).ConfigureAwait(false);
            if (file is not null)
                return Answer(task, file.Sha.Length >= 7 ? file.Sha[..7] : file.Sha, "git", new UTF8Encoding(false).GetString(file.Bytes));
        }
        catch (Exception ex) when (ex is RepoUnavailableException or HttpRequestException)
        {
            // fall through to the built-in text: a guide is never an error
        }
        return Answer(task, "builtin", "builtin", Builtin(task));
    }

    private static JsonObject Answer(string task, string version, string source, string text) =>
        new() { ["task"] = task, ["version"] = version, ["source"] = source, ["text"] = text };
}
