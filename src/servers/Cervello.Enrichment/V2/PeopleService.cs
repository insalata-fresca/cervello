using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>People routes (contract 6.2 to 6.4): resolve, get, upsert.</summary>
public sealed class PeopleService
{
    private readonly V2Env _env;
    public PeopleService(V2Env env) => _env = env;

    // ── POST /v2/people/resolve ─────────────────────────────────────────────────────────────────

    public async Task<JsonObject> ResolveAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var names = ReadNames(rq);
        var context = rq.Strings("context_slugs", 50, 1, 60) ?? [];
        var limit = rq.Int("limit", 1, 10) ?? 5;
        rq.RejectUnknown();

        var snapshot = await _env.People.LoadAsync(ct).ConfigureAwait(false);
        var unknown = context.Where(s => !snapshot.Exists(s)).ToList();
        if (unknown.Count > 0)
            throw V2Exception.BadRequest("unknown_person", "a context slug does not exist",
                new JsonArray(unknown.Select(s => (JsonNode)new JsonObject { ["path"] = "context_slugs", ["problem"] = "unknown person: " + s }).ToArray()));

        var co = names.Count > 1 || context.Count > 0
            ? await _env.CoOccurrenceAsync(ct).ConfigureAwait(false)
            : CoOccurrenceIndex.Empty;
        var results = NameResolver.Resolve(snapshot.People, co, names, context, limit);
        var arr = new JsonArray();
        foreach (var r in results) arr.Add(V2Json.Resolution(r));
        return new JsonObject { ["results"] = arr };
    }

    private static List<string> ReadNames(V2Request rq)
    {
        var raw = rq.Raw("names");
        if (raw is null)
            throw V2Exception.BadRequest("missing_field", "names is required", V2Exception.Problem("names", "required"));
        if (raw.Value.ValueKind != JsonValueKind.Array)
            throw V2Exception.BadRequest("invalid_field", "names must be an array", V2Exception.Problem("names", "must be an array"));
        var list = new List<string>();
        var i = 0;
        foreach (var e in raw.Value.EnumerateArray())
        {
            var s = e.ValueKind == JsonValueKind.String ? e.GetString()! : null;
            if (s is null || s.Trim().Length is < 1 or > 120 || s.Contains('\n', StringComparison.Ordinal) || s.Contains('\r', StringComparison.Ordinal))
                throw V2Exception.BadRequest("invalid_field", $"names[{i}] must be 1..120 characters on a single line", V2Exception.Problem($"names[{i}]", "1..120 characters, single line"));
            list.Add(s);
            i++;
        }
        if (list.Count is < 1 or > 20)
            throw V2Exception.BadRequest("invalid_field", "names must hold 1..20 items", V2Exception.Problem("names", "1..20 items"));
        return list;
    }

    // ── GET /v2/people/{slug} ───────────────────────────────────────────────────────────────────

    public async Task<JsonObject> GetAsync(string slug, bool includeBody, int events, CancellationToken ct)
    {
        if (events is < 0 or > 20)
            throw V2Exception.BadRequest("invalid_field", "events must be 0..20", V2Exception.Problem("events", "must be 0..20"));
        var file = PersonFiles.IsValidSlug(slug)
            ? await RepoMutator.Guard(() => _env.Repo.ReadAsync(PeopleStore.PathOf(slug), ct)).ConfigureAwait(false)
            : null;
        var text = file is null ? null : Encoding.UTF8.GetString(file.Bytes);
        var rec = text is null ? null : PersonFiles.Parse(slug, text);
        if (rec is null) throw V2Exception.NotFound("unknown_person", "no person with this slug");

        var person = new JsonObject
        {
            ["name"] = rec.Name,
            ["aliases"] = V2Json.Strings(rec.Aliases),
            ["org"] = rec.Org,
            ["role_in_my_world"] = rec.Role,
            ["title"] = rec.Title,
            ["team"] = rec.Team,
            ["reports_to"] = rec.ReportsTo,
            ["linkedin"] = rec.Linkedin,
            ["tier"] = rec.Tier ?? "dossier",
            ["tags"] = rec.Tags is null ? null : V2Json.Strings(rec.Tags),
            ["voice"] = rec.Voice,
            ["last_seen"] = rec.LastSeen,
            ["updated"] = rec.Updated,
        };

        var recent = new JsonArray();
        if (events > 0)
        {
            var all = await _env.Timeline.EventsAsync(TimelineFile.LastTwelveMonths(_env.Clock.NowLocal), ct).ConfigureAwait(false);
            foreach (var e in all.Where(e => e.People.Contains(slug, StringComparer.Ordinal))
                                 .OrderByDescending(e => e.At, StringComparer.Ordinal)
                                 .ThenByDescending(e => e.Id, StringComparer.Ordinal)
                                 .Take(events))
                recent.Add(new JsonObject { ["id"] = e.Id, ["at"] = e.At, ["kind"] = e.Kind, ["title"] = e.Title, ["source"] = e.Source });
        }

        return new JsonObject
        {
            ["slug"] = slug,
            ["person"] = person,
            ["path"] = PeopleStore.PathOf(slug),
            ["body"] = includeBody ? PersonFiles.BodyOf(text!) : null,
            ["recent_events"] = recent,
        };
    }

    // ── POST /v2/people/upsert ──────────────────────────────────────────────────────────────────

    public async Task<JsonObject> UpsertAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var slugIn = rq.String("slug", singleLine: true, maxLen: 60);
        var name = rq.String("name", singleLine: true, maxLen: 200);
        var patch = new PersonPatch
        {
            Org = rq.String("org", singleLine: true, maxLen: 200),
            Role = rq.String("role_in_my_world", singleLine: true, maxLen: 200),
            Title = rq.String("title", singleLine: true, maxLen: 200),
            Team = rq.String("team", singleLine: true, maxLen: 200),
            ReportsTo = rq.String("reports_to", singleLine: true, maxLen: 60),
            Linkedin = rq.String("linkedin", singleLine: true, maxLen: 200),
            Tier = rq.String("tier", singleLine: true, maxLen: 20),
            LastSeen = rq.String("last_seen", singleLine: true, maxLen: 10),
        };
        var aliasesAdd = rq.Strings("aliases_add", 50, 1, 200) ?? [];
        var tagsAdd = rq.Strings("tags_add", 50, 1, 200) ?? [];
        // the optional keys that appear in the contract example; absent ones are simply not read
        var bio = rq.String("bio", singleLine: true, maxLen: 600);
        var note = rq.String("note", singleLine: true, maxLen: 600);
        var source = rq.String("source", singleLine: true, maxLen: 600);
        var forceNew = rq.Bool("force_new");
        var logged = LoggedInfo.Read(rq, _env.Clock);
        var confirm = rq.Bool("confirm");
        rq.RejectUnknown();

        patch.AliasesAdd.AddRange(aliasesAdd);
        patch.TagsAdd.AddRange(tagsAdd);

        if (name is null && slugIn is null)
            throw V2Exception.BadRequest("missing_field", "name or slug is required", V2Exception.Problem("name", "name or slug is required"));
        if (slugIn is not null && !PersonFiles.IsValidSlug(slugIn))
            throw V2Exception.BadRequest("invalid_field", "slug is not a valid slug", V2Exception.Problem("slug", "must match [a-z0-9]+(-[a-z0-9]+)*, at most 60 characters"));
        if (patch.Tier is not null && patch.Tier is not ("dossier" or "network"))
            throw V2Exception.BadRequest("invalid_field", "tier must be dossier or network", V2Exception.Problem("tier", "must be dossier or network"));
        if (patch.Linkedin is not null && !patch.Linkedin.StartsWith("https://", StringComparison.Ordinal))
            throw V2Exception.BadRequest("invalid_field", "linkedin must start with https://", V2Exception.Problem("linkedin", "must start with https://"));
        if (patch.LastSeen is not null && !V2Request.TryDate(patch.LastSeen, out _))
            throw V2Exception.BadRequest("invalid_field", "last_seen must be YYYY-MM-DD", V2Exception.Problem("last_seen", "must be YYYY-MM-DD"));
        if ((bio is not null || note is not null) && source is null)
            throw V2Exception.BadRequest("missing_field", "source is required with bio or note", V2Exception.Problem("source", "required with bio or note"));
        if (source is not null && !SourceRefs.IsValid(source))
            throw V2Exception.BadRequest("source_invalid", "source is not a valid reference", V2Exception.Problem("source", "invalid reference"));
        if (patch.ReportsTo is not null && !(await ExistsAsync(patch.ReportsTo, ct).ConfigureAwait(false)))
            throw V2Exception.BadRequest("unknown_person", "reports_to does not exist", V2Exception.Problem("reports_to", "unknown person"));
        patch.Note = note;
        patch.NoteSource = source;

        for (var attempt = 1; attempt <= RepoMutator.MaxAttempts; attempt++)
        {
            var target = slugIn ?? Fold.Slug(name!);
            if (!PersonFiles.IsValidSlug(target))
                throw V2Exception.BadRequest("invalid_field", "the derived slug is not valid; pass an explicit slug", V2Exception.Problem("name", "cannot derive a valid slug"));
            var path = PeopleStore.PathOf(target);
            var current = await RepoMutator.Guard(() => _env.Repo.ReadAsync(path, ct)).ConfigureAwait(false);

            if (current is not null)
                return await UpdateAsync(target, name, slugIn is not null, bio, patch, current, confirm, logged, ct).ConfigureAwait(false);

            // create mode
            if (name is null)
                throw V2Exception.BadRequest("missing_field", "name is required to create a person", V2Exception.Problem("name", "required"));
            if (!forceNew)
            {
                var snap = await _env.People.LoadAsync(ct).ConfigureAwait(false);
                var dup = NameResolver.MatchTiers12(snap.People, name).Where(p => p.Slug != target).ToList();
                if (dup.Count > 0)
                {
                    var res = NameResolver.Resolve(snap.People, CoOccurrenceIndex.Empty, [name], [], 10)[0];
                    var cands = new JsonArray();
                    foreach (var c in res.Candidates) cands.Add(V2Json.Candidate(c));
                    return new JsonObject { ["status"] = "possible_duplicate", ["candidates"] = cands };
                }
            }

            var today = logged.Today;
            var newText = PersonFiles.Create(name, patch, bio, source, today);
            var changes = new List<FieldChange> { new("name", null, name) };
            Add("aliases", patch.AliasesAdd.Count > 0 ? patch.AliasesAdd : null);
            Add("org", patch.Org); Add("role_in_my_world", patch.Role); Add("title", patch.Title); Add("team", patch.Team);
            Add("reports_to", patch.ReportsTo); Add("linkedin", patch.Linkedin); Add("tier", patch.Tier ?? "dossier");
            Add("tags", patch.TagsAdd.Count > 0 ? patch.TagsAdd : null); Add("last_seen", patch.LastSeen);
            Add("bio", bio); Add("note", note);

            string? commit = null;
            var status = "preview";
            if (confirm)
            {
                try
                {
                    var res = await _env.Repo.WriteAsync(path, Encoding.UTF8.GetBytes(newText), null,
                        V2Env.Commit("people/upsert", target, logged.By), ct).ConfigureAwait(false);
                    commit = res.Commit;
                    status = "created";
                }
                catch (RepoConflictException) when (attempt < RepoMutator.MaxAttempts) { continue; }
                catch (RepoConflictException ex) { throw V2Exception.GitUnavailable("concurrent writes kept conflicting", null, ex); }
                catch (RepoUnavailableException ex) { throw V2Exception.GitUnavailable(inner: ex); }
            }
            return Response(status, target, "create", path, changes, newText, commit);

            void Add(string field, object? to)
            {
                if (to is not null) changes.Add(new FieldChange(field, null, to));
            }
        }
        throw V2Exception.GitUnavailable();
    }

    private async Task<JsonObject> UpdateAsync(
        string slug, string? name, bool slugExplicit, string? bio, PersonPatch patch, RepoFile current,
        bool confirm, LoggedInfo logged, CancellationToken ct)
    {
        var path = PeopleStore.PathOf(slug);
        var text = Encoding.UTF8.GetString(current.Bytes);
        var rec = PersonFiles.Parse(slug, text)
                  ?? throw V2Exception.BadRequest("invalid_field", "the stored person file is unreadable");
        if (name is not null && Fold.Slug(name) != Fold.Slug(rec.Name))
        {
            if (!slugExplicit)
                throw V2Exception.BadRequest("slug_taken", "that slug belongs to a different person; pass an explicit slug", V2Exception.Problem("slug", "taken by a different person"));
            throw V2Exception.BadRequest("name_change_not_supported", "the name cannot be changed; add an alias instead", V2Exception.Problem("name", "change not supported"));
        }
        // The body is never rewritten, so a bio cannot be applied to an existing person. A repeat of the SAME
        // request (idempotency, contract 6.4: "created then unchanged") carries a bio that is already stored
        // verbatim in the body: that is a no-op, not an error.
        if (bio is not null && !(PersonFiles.BodyOf(text) ?? "").Split('\n').Contains(bio, StringComparer.Ordinal))
            throw V2Exception.BadRequest("bio_on_existing", "the body is never rewritten; use note", V2Exception.Problem("bio", "not allowed on an existing person"));

        var (newText, changes) = PersonFiles.Patch(text, patch, logged.Today);
        var shown = changes.Where(c => c.Field != "updated").ToList();
        if (!confirm) return Response("preview", slug, "update", path, shown, null, null);

        var written = new List<string>();
        var res = await RepoMutator.UpdateAsync(_env.Repo, path,
            bytes => bytes is null ? null : ApplyPatch(bytes, patch, logged.Today),
            V2Env.Commit("people/upsert", slug, logged.By), ct, written).ConfigureAwait(false);
        return Response(res.Action == "unchanged" ? "unchanged" : "updated", slug, "update", path, shown, null, res.Commit);
    }

    private static byte[]? ApplyPatch(byte[] current, PersonPatch patch, string today)
    {
        var text = Encoding.UTF8.GetString(current);
        var (next, changes) = PersonFiles.Patch(text, patch, today);
        return changes.Count == 0 ? null : Encoding.UTF8.GetBytes(next);
    }

    private async Task<bool> ExistsAsync(string slug, CancellationToken ct) =>
        PersonFiles.IsValidSlug(slug)
        && await RepoMutator.Guard(() => _env.Repo.ReadAsync(PeopleStore.PathOf(slug), ct)).ConfigureAwait(false) is not null;

    private static JsonObject Response(string status, string slug, string mode, string path, List<FieldChange> changes, string? filePreview, string? commit)
    {
        var arr = new JsonArray();
        foreach (var c in changes)
            arr.Add(new JsonObject { ["field"] = c.Field, ["from"] = ToNode(c.From), ["to"] = ToNode(c.To) });
        var o = new JsonObject
        {
            ["status"] = status, ["slug"] = slug, ["mode"] = mode, ["path"] = path, ["changes"] = arr,
        };
        if (filePreview is not null) o["file_preview"] = filePreview;
        o["commit"] = commit;
        return o;
    }

    private static JsonNode? ToNode(object? v) => v switch
    {
        null => null,
        string s => JsonValue.Create(s),
        IEnumerable<string> list => V2Json.Strings(list),
        _ => JsonValue.Create(v.ToString()),
    };
}
