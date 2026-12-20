using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>
/// Session notes (N1-note-save): <c>POST /v2/notes/render</c> (pure) and <c>POST /v2/notes/commit</c> (the only write).
/// A note is a markdown document written in a conversation. The bridge stores it in OpenCloud; the backend copies the
/// same bytes into the git index (<c>notes/&lt;YYYY&gt;/&lt;id&gt;.md</c>) and anchors one timeline event (<c>ev_&lt;id&gt;</c>).
/// Nothing here touches a people file. Errors and logs carry no title, text, name or path.
/// </summary>
public sealed class NoteService
{
    public const string ToolName = "cervello_note_save";
    public const int MaxTextBytes = 262144;
    public const int MaxTitleChars = 120;
    public const int MaxSummaryChars = 600;
    public const int DerivedSummaryChars = 400;
    private static readonly string[] Kinds = ["session", "note"];

    private readonly V2Env _env;
    public NoteService(V2Env env) => _env = env;

    public static string IndexPathOf(string id) => $"notes/{id[..4]}/{id}.md";
    public static string OpencloudPathOf(string id) => $"cervello/notes/{id[..4]}/{id}.md";

    // ── the deterministic pieces ────────────────────────────────────────────────────────────────

    /// <summary>The note id: date, HHMM, folded title (same shape and length rule as a transcript id).</summary>
    public static string BuildId(string at, string title)
    {
        V2Request.TryMinute(at, out var dt);
        return TranscriptIds.Build(dt, [title]);
    }

    public static string NormaliseText(string text)
    {
        var t = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return t.EndsWith('\n') ? t : t + "\n";
    }

    public static string BuildContent(string id, string kind, string at, string title, IReadOnlyList<string> people, string logged, string text) =>
        new StringBuilder("---\n")
            .Append("id: ").Append(id).Append('\n')
            .Append("type: note\n")
            .Append("kind: ").Append(kind).Append('\n')
            .Append("at: ").Append(at).Append('\n')
            .Append("title: ").Append(FrontMatter.FormatScalar(title, key: "title")).Append('\n')
            .Append("people: ").Append(FrontMatter.FormatList(people, "people")).Append('\n')
            .Append("logged: ").Append(FrontMatter.FormatScalar(logged, key: "logged")).Append('\n')
            .Append("mined: false\n")
            .Append("---\n")
            .Append("# ").Append(title).Append("\n\n")
            .Append(NormaliseText(text))
            .ToString();

    private static readonly Regex LoggedLine = new(@"^logged: [^\n]*\n", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>Content with the frontmatter <c>logged:</c> line removed: two saves of one note differ only there.</summary>
    public static string WithoutLogged(string content)
    {
        var fm = FrontMatter.Parse(content);
        if (fm is null) return content;
        var head = content.Length - fm.Rest.Length;
        return LoggedLine.Replace(content[..head], "") + content[head..];
    }

    /// <summary>The summary shown on the timeline: markdown markers stripped, 400 characters at most, cut at a word boundary.</summary>
    public static string DeriveSummary(string text)
    {
        var s = Regex.Replace(text, @"```[^\n]*", " ");
        s = Regex.Replace(s, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
        s = Regex.Replace(s, @"(?m)^\s{0,3}(#{1,6}\s+|>+\s?|[-*+]\s+(\[[ xX]\]\s+)?|\d+[.)]\s+|[-*_]{3,}\s*$)", "");
        s = Regex.Replace(s, @"[*_~`]+", "");
        s = Regex.Replace(s, @"\s+", " ").Trim();
        if (s.Length <= DerivedSummaryChars) return s;
        var cut = s.LastIndexOf(' ', DerivedSummaryChars);
        var n = cut > 0 ? cut : DerivedSummaryChars;
        if (n > 0 && char.IsHighSurrogate(s[n - 1])) n--;
        return s[..n].TrimEnd();
    }

    private sealed record Plan(string Id, string At, string Kind, string Title, List<string> People, string Text, string Logged,
        LoggedInfo By, string Content, TimelineEvent Event)
    {
        /// <summary>Entity ids the note's event is about (contract 15.3); not part of the note id, the content or the event id.</summary>
        public List<string> About { get; init; } = [];
        public string Source => $"opencloud://{OpencloudPathOf(Id)}";
    }

    private async Task<Plan> PlanAsync(V2Request rq, string title, string text, string? summaryIn, string? idGiven, string? contentForLogged, CancellationToken ct)
    {
        var kind = rq.String("kind", singleLine: true, maxLen: 20) ?? "session";
        var people = rq.Strings("people", 30, 1, 60) ?? [];
        var aboutGiven = rq.Strings("about", AboutRefs.MaxItems, 1, AboutRefs.MaxLength) ?? [];
        var atText = rq.String("at", singleLine: true, maxLen: 16);
        var by = LoggedInfo.Read(rq, _env.Clock);
        // a commit without logged_at takes the minute the content itself records
        if (contentForLogged is not null && !rq.Has("logged_at")
            && Regex.Match(contentForLogged, @"(?m)^logged: .* @ (\d{4}-\d{2}-\d{2}T\d{2}:\d{2})$") is { Success: true } lm
            && V2Request.TryMinute(lm.Groups[1].Value, out var lat))
            by = new LoggedInfo(by.By, lat);

        if (!Kinds.Contains(kind, StringComparer.Ordinal))
            throw V2Exception.BadRequest("kind_invalid", "kind must be session or note", V2Exception.Problem("kind", "must be session or note"));
        string at;
        if (atText is null) at = by.Minute;
        else if (V2Request.TryMinute(atText, out _)) at = atText;
        else if (V2Request.TryDate(atText, out _)) at = atText + "T00:00";
        else throw V2Exception.BadRequest("invalid_field", "at must be YYYY-MM-DD or YYYY-MM-DDTHH:MM", V2Exception.Problem("at", "must be YYYY-MM-DD or YYYY-MM-DDTHH:MM"));
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxTextBytes)
            throw V2Exception.BadRequest("note_too_large", "text exceeds the maximum size",
                new JsonObject { ["max_bytes"] = MaxTextBytes, ["actual_bytes"] = bytes });

        // switch off: the people files decide who exists; switch on: the layer does (contract 9.2)
        var known = _env.Memory is null
            ? await _env.People.SlugsAsync(ct).ConfigureAwait(false)
            : await new PersonRefs(_env.Memory).ExistingAsync(people, ct).ConfigureAwait(false);
        var unknown = people.Where(p => !known.Contains(p)).ToList();
        if (unknown.Count > 0)
            throw V2Exception.BadRequest("unknown_person", "some people do not exist",
                new JsonArray(unknown.Select(s => (JsonNode)new JsonObject { ["path"] = "people", ["problem"] = "unknown person: " + s }).ToArray()));
        // without the layer no entity is known: any about ref is unknown_entity
        var about = aboutGiven.Count == 0 ? []
            : (await AboutRefs.ResolveAsync(_env.Memory, new Dictionary<string, List<string>> { ["about"] = aboutGiven }, ct).ConfigureAwait(false))["about"];

        var slugs = people.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        var id = BuildId(at, title);
        if (idGiven is not null && idGiven != id)
            throw V2Exception.BadRequest("id_mismatch", "note_id does not match title and at", V2Exception.Problem("note_id", "differs from title and at"));
        var logged = $"{by.By}:{ToolName} @ {by.Minute}";
        var content = BuildContent(id, kind, at, title, slugs, logged, text);

        var summary = summaryIn is null ? DeriveSummary(text) : TimelineFile.NormaliseBody(summaryIn);
        if (summary.Length == 0) summary = TimelineFile.NormaliseTitle(title);
        var plan = new Plan(id, at, kind, title, slugs, text, logged, by, content, null!);
        var ev = new TimelineEvent("ev_" + id, at, kind, TimelineFile.NormaliseTitle(title), slugs, plan.Source, logged, summary);
        return plan with { Event = ev, About = about };
    }

    private static JsonObject EventJson(TimelineEvent e) => new()
    {
        ["id"] = e.Id, ["at"] = e.At, ["kind"] = e.Kind, ["title"] = e.Title, ["people"] = V2Json.Strings(e.People),
        ["source"] = e.Source, ["logged"] = e.Logged, ["text"] = e.Text,
    };

    private async Task<string?> StoredAsync(string id, CancellationToken ct)
    {
        var f = await RepoMutator.Guard(() => _env.Repo.ReadAsync(IndexPathOf(id), ct)).ConfigureAwait(false);
        return f is null ? null : Encoding.UTF8.GetString(f.Bytes);
    }

    // ── POST /v2/notes/render (pure) ────────────────────────────────────────────────────────────

    public async Task<JsonObject> RenderAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var title = rq.String("title", required: true, singleLine: true, maxLen: MaxTitleChars)!;
        var text = rq.String("text", required: true)!;
        var summary = rq.String("summary", maxLen: MaxSummaryChars);
        var p = await PlanAsync(rq, title, text, summary, null, null, ct).ConfigureAwait(false);
        rq.RejectUnknown();

        var stored = await StoredAsync(p.Id, ct).ConfigureAwait(false);
        return new JsonObject
        {
            ["note_id"] = p.Id,
            ["path"] = OpencloudPathOf(p.Id),
            ["index_path"] = IndexPathOf(p.Id),
            ["at"] = p.At,
            ["kind"] = p.Kind,
            ["content"] = p.Content,
            ["event"] = EventJson(p.Event),
            ["existing"] = stored is null ? null : new JsonObject { ["same_content"] = WithoutLogged(stored) == WithoutLogged(p.Content) },
        };
    }

    // ── POST /v2/notes/commit (the only write) ──────────────────────────────────────────────────

    public async Task<JsonObject> CommitAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var id = rq.String("note_id", required: true, singleLine: true, maxLen: 120)!;
        var content = rq.String("content", required: true)!;
        var title = rq.String("title", required: true, singleLine: true, maxLen: MaxTitleChars)!;
        var summary = rq.String("summary", maxLen: MaxSummaryChars);
        var tool = rq.String("tool", required: true, singleLine: true, maxLen: 40)!;
        var text = ExtractText(content, title);
        var p = await PlanAsync(rq, title, text ?? "", summary, id, content, ct).ConfigureAwait(false);
        rq.RejectUnknown();

        if (tool != ToolName)
            throw V2Exception.BadRequest("invalid_field", "tool is not valid", V2Exception.Problem("tool", "must be " + ToolName));
        if (text is null || !string.Equals(p.Content, content, StringComparison.Ordinal))
            throw V2Exception.BadRequest("content_mismatch", "content does not agree with the request", V2Exception.Problem("content", "differs from what title, kind, people, at and logged_by produce"));

        if (_env.Memory is not null) return await CommitLayerAsync(p, content, ct).ConfigureAwait(false);

        // PLAN before WRITING: read both targets, refuse a conflict, then write.
        var indexPath = IndexPathOf(id);
        var month = p.At[..7];
        var monthPath = TimelineFile.PathOf(month);
        var current = await RepoMutator.Guard(() => _env.Repo.ReadAsync(indexPath, ct)).ConfigureAwait(false);
        if (current is not null && WithoutLogged(Encoding.UTF8.GetString(current.Bytes)) != WithoutLogged(content))
            throw Conflict();
        var tl = await RepoMutator.Guard(() => _env.Repo.ReadAsync(monthPath, ct)).ConfigureAwait(false);
        if (tl is not null && TimelineFile.Upsert(Encoding.UTF8.GetString(tl.Bytes), month, p.Event, p.By.Today).action == "updated")
            throw Conflict();

        var written = new List<string>();
        var wrote = new List<JsonObject>();
        var message = V2Env.Commit("notes/commit", id, p.By.By);
        var idx = await RepoMutator.UpdateAsync(_env.Repo, indexPath, cur =>
        {
            if (cur is null) return Encoding.UTF8.GetBytes(content);
            if (WithoutLogged(Encoding.UTF8.GetString(cur)) != WithoutLogged(content)) throw Conflict();
            return null;
        }, message, ct, written).ConfigureAwait(false);
        Record(indexPath, idx);

        var action = "unchanged";
        var res = await RepoMutator.UpdateAsync(_env.Repo, monthPath, cur =>
        {
            var (next, a) = TimelineFile.Upsert(cur is null ? null : Encoding.UTF8.GetString(cur), month, p.Event, p.By.Today);
            if (a == "updated") throw Conflict();
            action = a;
            return a == "unchanged" ? null : Encoding.UTF8.GetBytes(next);
        }, message, ct, written).ConfigureAwait(false);
        Record(monthPath, res);

        var any = wrote.Any(w => w["action"]!.GetValue<string>() != "unchanged");
        return new JsonObject
        {
            ["status"] = any ? "committed" : "unchanged",
            ["note_id"] = id,
            ["path"] = OpencloudPathOf(id),
            ["index_path"] = indexPath,
            ["event"] = new JsonObject { ["id"] = p.Event.Id, ["action"] = res.Action == "unchanged" ? "unchanged" : action },
            ["wrote"] = new JsonArray(wrote.ToArray<JsonNode?>()),
        };

        void Record(string path, MutateResult r)
        {
            var o = new JsonObject { ["path"] = path, ["action"] = r.Action };
            if (r.Action != "unchanged") { o["commit"] = r.Commit; written.Add(path); }
            wrote.Add(o);
        }
    }

    /// <summary>
    /// Switch on (contract 9.1, <c>cervello_note_save</c>): the git index copy is still written (D4); the anchoring event
    /// <c>ev_&lt;id&gt;</c> and its participants go to the layer in one change-set, and the month timeline file is not touched (D5).
    /// </summary>
    private async Task<JsonObject> CommitLayerAsync(Plan p, string content, CancellationToken ct)
    {
        var memory = _env.Memory!;
        var refs = new PersonRefs(memory);
        var indexPath = IndexPathOf(p.Id);
        var current = await RepoMutator.Guard(() => _env.Repo.ReadAsync(indexPath, ct)).ConfigureAwait(false);
        if (current is not null && WithoutLogged(Encoding.UTF8.GetString(current.Bytes)) != WithoutLogged(content))
            throw Conflict();

        var written = new List<string>();
        var wrote = new List<JsonObject>();
        var idx = await RepoMutator.UpdateAsync(_env.Repo, indexPath, cur =>
        {
            if (cur is null) return Encoding.UTF8.GetBytes(content);
            if (WithoutLogged(Encoding.UTF8.GetString(cur)) != WithoutLogged(content)) throw Conflict();
            return null;
        }, V2Env.Commit("notes/commit", p.Id, p.By.By), ct, written).ConfigureAwait(false);
        var entry = new JsonObject { ["path"] = indexPath, ["action"] = idx.Action };
        if (idx.Action != "unchanged") entry["commit"] = idx.Commit;
        wrote.Add(entry);

        var warnings = new List<string>();
        var entities = new List<string>();
        foreach (var given in p.People)
        {
            if (PersonRefs.IsSlug(given) && !warnings.Contains("slug_deprecated")) warnings.Add("slug_deprecated");
            entities.Add(await refs.EntityAsync(given, ct).ConfigureAwait(false) ?? throw V2Exception.Internal());
        }
        var plan = new NotePlan(p.Id, p.Kind, p.At, p.Title, p.Event.Text, content, ToolName, p.By, entities);
        // step 1: the base save, exactly as before 15.3; step 2: the about links in their own change-set
        var batch = LayerBatches.Note(plan);
        var answer = LayerBatches.RequireCommitted(
            await memory.RememberAsync(batch, p.By.Context(ToolName), ct).ConfigureAwait(false));
        wrote.Add(LayerBatches.LayerWrote(answer));
        var links = await LayerLinks.WriteAsync(memory, LayerLinks.Request(batch, [new EventLinks(p.Event.Id, p.About)], true),
            p.By.Context(ToolName), ct).ConfigureAwait(false);
        if (links.Wrote) wrote.Add(LayerLinks.Wrote(links));

        var any = wrote.Any(w => w["action"]!.GetValue<string>() != "unchanged");
        var result = new JsonObject
        {
            ["status"] = any ? "committed" : "unchanged",
            ["note_id"] = p.Id,
            ["path"] = OpencloudPathOf(p.Id),
            ["index_path"] = indexPath,
            ["event"] = new JsonObject { ["id"] = p.Event.Id, ["action"] = LayerLinks.ActionFor(answer, 0, links) },
            ["wrote"] = new JsonArray(wrote.ToArray<JsonNode?>()),
        };
        if (warnings.Count > 0) result["warnings"] = V2Json.Strings(warnings);
        return result;
    }

    private static V2Exception Conflict() =>
        new(409, "conflict", "id_conflict", "a note with this id already exists with different content; nothing was written");

    /// <summary>The text of a note file: what follows the frontmatter and the <c># title</c> heading; null when the shape is wrong.</summary>
    private static string? ExtractText(string content, string title)
    {
        var fm = FrontMatter.Parse(content);
        if (fm is null) return null;
        var head = "# " + title + "\n\n";
        return fm.Rest.StartsWith(head, StringComparison.Ordinal) ? fm.Rest[head.Length..] : null;
    }
}
