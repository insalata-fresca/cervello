using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>What one operation created, for its result entry.</summary>
internal sealed class Created
{
    public List<string> Entities { get; } = new();
    public List<string> Mentions { get; } = new();
}

internal sealed partial class LedgerWriter
{
    // ── references (4.1 EntityRef) ───────────────────────────────────────────────────────
    private async Task<Ref> ResolveRef(WriteState st, JsonNode node, string path, bool allowMention, Created created, List<EvSpec> evidence, string? basisForNew = null)
    {
        Ref r;
        string? declaredRef = null;
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) r = await ResolveString(st, s, path);
        else if (node is JsonObject o)
        {
            declaredRef = Check.Str(o, "ref", path, false, 2, 41, Check.RefName);
            if (o.ContainsKey("key")) r = await ResolveKey(st, o, path, created);
            else if (o.ContainsKey("new")) r = await ResolveNew(st, o, path, created, evidence);
            else if (o.ContainsKey("mention")) r = ResolveMention(st, o, path, created);
            else throw Check.Bad("invalid_field", path, "an entity reference is an id, a $ref, a slug, or an object with key, new or mention");
        }
        else throw Check.Bad("invalid_field", path, "an entity reference is an id, a $ref, a slug, or an object");
        if (r.Type == RefType.Statement) throw Check.Bad("invalid_field", path, "a statement is not an entity");
        if (r.Type == RefType.Mention && !allowMention) throw Check.Bad("invalid_field", path, "a mention is not allowed here");
        if (declaredRef is not null)
        {
            if (st.Refs.ContainsKey(declaredRef)) throw Check.Bad("invalid_field", path + ".ref", "a ref is defined twice");
            st.Refs[declaredRef] = r;
        }
        return r;
    }

    private async Task<Ref> ResolveString(WriteState st, string s, string path)
    {
        if (s.StartsWith('$'))
            return st.Refs.TryGetValue(s, out var known) ? known : throw Check.Bad("unknown_reference", path, "a $ref is used before it is defined");
        if (Wire.TryParse(s, Wire.Entity, out var e))
            return await st.EntityKind(e) is { } k ? new Ref(RefType.Entity, e, k) : throw Check.Bad("unknown_entity", path, "no such entity");
        if (Wire.TryParse(s, Wire.Mention, out var m))
            return await st.MentionExists(m) ? new Ref(RefType.Mention, m) : throw Check.Bad("unknown_entity", path, "no such mention");
        if (s.Length is > 0 and <= 200 && System.Text.RegularExpressions.Regex.IsMatch(s, "^[a-z0-9]+(-[a-z0-9]+)*$"))
        {
            var id = await st.EntityByKey("slug", s);
            if (id is { } g) return new Ref(RefType.Entity, g, await st.EntityKind(g));
        }
        throw Check.Bad("unknown_reference", path, "the reference does not name a known entity");
    }

    private async Task<Ref> ResolveKey(WriteState st, JsonObject o, string path, Created created)
    {
        Check.OnlyKeys(o, path, "key", "keys", "create", "ref");
        var k = Check.Obj(o, "key", path, true)!;
        Check.OnlyKeys(k, path + ".key", "ns", "key");
        var ns = Check.Str(k, "ns", path + ".key", true, 1, 80)!;
        var key = Check.Str(k, "key", path + ".key", true, 1, 400)!;
        var create = Check.Obj(o, "create", path);
        string? kind = null; var provisional = true;
        if (create is not null)
        {
            Check.OnlyKeys(create, path + ".create", "kind", "provisional");
            kind = Check.Str(create, "kind", path + ".create", true, 1, 40, Check.KindName);
            provisional = Check.Bool(create, "provisional", path + ".create") ?? true;
        }
        if (await st.EntityByKey(ns, key) is { } existing)
        {
            var ek = await st.EntityKind(existing);
            if (kind is not null && ek != kind) throw Check.Bad("kind_mismatch", path + ".create.kind", "the entity with this key has another kind");
            return new Ref(RefType.Entity, existing, ek);
        }
        if (kind is null) throw Check.Bad("unknown_reference", path + ".key", "no entity has this key and no create was given");
        var id = st.NewEntity(kind, provisional);
        st.Plan.EntityKeys.Add(new EntityKeyRow(ns, key, id));
        await RegisterExtraKeys(st, o, path, id);
        created.Entities.Add(Wire.Id(Wire.Entity, id));
        return new Ref(RefType.Entity, id, kind);
    }

    private async Task<Ref> ResolveNew(WriteState st, JsonObject o, string path, Created created, List<EvSpec> evidence)
    {
        Check.OnlyKeys(o, path, "new", "keys", "ref");
        var n = Check.Obj(o, "new", path, true)!;
        Check.OnlyKeys(n, path + ".new", "kind", "name", "provisional");
        var kind = Check.Str(n, "kind", path + ".new", true, 1, 40, Check.KindName)!;
        var name = Check.Str(n, "name", path + ".new", true, 1, 200)!;
        var provisional = Check.Bool(n, "provisional", path + ".new") ?? true;
        if (evidence.Count == 0) throw Check.Bad("evidence_required", path, "a new entity carries its name statement, which needs evidence");
        var id = st.NewEntity(kind, provisional);
        created.Entities.Add(Wire.Id(Wire.Entity, id));
        var stmt = st.AddStatement(new StatementRow
        {
            SubjectEntity = id, Predicate = "name", ValueKind = "text", ValueText = name, Basis = "declared", Certainty = "firm", Anchor = st.ImportObservedOn ?? st.Today,
        });
        st.AddReview(stmt.Id, DefaultReview(null, "declared", evidence));
        st.AddEvidence(evidence, stmt.Id, null, null);
        await RegisterExtraKeys(st, o, path, id);
        return new Ref(RefType.Entity, id, kind);
    }

    /// <summary>Extra external keys of a created entity: <c>"keys": [{"ns": "...", "key": "..."}]</c> next to <c>key</c> or <c>new</c>.</summary>
    private static async Task RegisterExtraKeys(WriteState st, JsonObject o, string path, Guid entity)
    {
        if (Check.Arr(o, "keys", path, false, 0, 20) is not { } keys) return;
        for (var i = 0; i < keys.Count; i++)
        {
            var p = $"{path}.keys[{i}]";
            if (keys[i] is not JsonObject k) throw Check.Bad("invalid_field", p, "must be an object");
            Check.OnlyKeys(k, p, "ns", "key");
            var ns = Check.Str(k, "ns", p, true, 1, 80)!; var key = Check.Str(k, "key", p, true, 1, 400)!;
            if (await st.EntityByKey(ns, key) is { } other && other != entity) throw Check.Bad("invalid_field", p, "the key belongs to another entity");
            if (other0(st, ns, key)) continue;
            st.Plan.EntityKeys.Add(new EntityKeyRow(ns, key, entity));
        }
        static bool other0(WriteState s, string ns, string key) => s.Plan.EntityKeys.Any(x => x.Ns == ns && x.Key == key);
    }

    private Ref ResolveMention(WriteState st, JsonObject o, string path, Created created)
    {
        Check.OnlyKeys(o, path, "mention", "ref");
        var m = Check.Obj(o, "mention", path, true)!;
        Check.OnlyKeys(m, path + ".mention", "text", "context", "kind_hint");
        var text = Check.Str(m, "text", path + ".mention", true, 1, 200)!;
        var ctx = Check.Obj(m, "context", path + ".mention") ?? new JsonObject();
        var hint = Check.Str(m, "kind_hint", path + ".mention", false, 1, 40, Check.KindName);
        return NewMention(st, text, hint, ctx, created);
    }

    private static Ref NewMention(WriteState st, string text, string? hint, JsonObject context, Created created)
    {
        var id = Guid.NewGuid();
        st.Plan.Mentions.Add(new MentionRow(id, text, hint, context));
        created.Mentions.Add(Wire.Id(Wire.Mention, id));
        return new Ref(RefType.Mention, id);
    }

    /// <summary>A statement id or a $ref to a statement made earlier in the batch; 400 unknown_statement when absent.</summary>
    private async Task<SInfo> ResolveStatement(WriteState st, string s, string path)
    {
        Guid id;
        if (s.StartsWith('$'))
        {
            if (!st.Refs.TryGetValue(s, out var r)) throw Check.Bad("unknown_reference", path, "a $ref is used before it is defined");
            if (r.Type != RefType.Statement) throw Check.Bad("invalid_field", path, "the ref is not a statement");
            id = r.Id;
        }
        else if (!Wire.TryParse(s, Wire.Statement, out id)) throw Check.Bad("invalid_field", path, "must be a statement id");
        return await st.Statement(id) ?? throw Check.Bad("unknown_statement", path, "no such statement");
    }

    // ── evidence ─────────────────────────────────────────────────────────────────────────
    /// <summary>Resolves validated evidence entries against the ledger: documents are upserted, premises and record keys must exist.</summary>
    private async Task<List<EvSpec>> ResolveEvidence(WriteState st, List<JsonObject> evs, string path)
    {
        var list = new List<EvSpec>();
        for (var i = 0; i < evs.Count; i++)
        {
            var e = evs[i]; var p = $"{path}[{i}]";
            switch (e["kind"]!.GetValue<string>())
            {
                case "operator_statement":
                    list.Add(new EvSpec("operator_statement", null, null, null, e["wording"]!.GetValue<string>(), DateOnly.ParseExact(e["said_at"]!.GetValue<string>(), "yyyy-MM-dd"), null, null, null, null));
                    break;
                case "document_span":
                    var d = (JsonObject)e["document"]!;
                    var rev = await UpsertDocument(st, d["archive_path"]!.GetValue<string>(), d["sha256"]!.GetValue<string>());
                    list.Add(new EvSpec("document_span", null, rev, e["locator"]!.DeepClone(), null, null, null, null, null, null));
                    break;
                case "reference":
                    list.Add(new EvSpec("reference", null, null, null, null, null, null, null, e["ref"]!.GetValue<string>(), e["limitation"]!.GetValue<string>()));
                    break;
                case "agent_inference":
                    var prem = new List<Guid>();
                    foreach (var x in (JsonArray)e["premises"]!)
                    {
                        var text = x!.GetValue<string>();
                        Guid sid;
                        if (text.StartsWith('$')) sid = st.Refs.TryGetValue(text, out var pr0) && pr0.Type == RefType.Statement ? pr0.Id : throw Check.Bad("unknown_reference", p + ".premises", "a $ref premise is not a statement defined earlier in the batch");
                        else sid = Wire.Parse(text, Wire.Statement);
                        if (await st.Statement(sid) is null) throw Check.Bad("unknown_statement", p + ".premises", "a premise is not a known statement");
                        prem.Add(sid);
                    }
                    list.Add(new EvSpec("agent_inference", null, null, null, null, null, prem.ToArray(), e["rationale"]!.GetValue<string>(), null, null));
                    break;
                default:   // source_record
                    var key = e["record_key"]!.GetValue<string>();
                    if (!st.HasImport) throw Check.Bad("invalid_field", p + ".kind", "source_record evidence is only for imports");
                    if (!st.RecordKeys.TryGetValue(key, out var rid)) throw Check.Bad("unknown_reference", p + ".record_key", "the import has no such record");
                    list.Add(new EvSpec("source_record", rid, null, null, null, null, null, null, null, null));
                    break;
            }
        }
        return list;
    }

    private async Task<Guid> UpsertDocument(WriteState st, string archivePath, string sha)
    {
        var doc = st.Plan.Documents.FirstOrDefault(x => x.ArchivePath == archivePath)?.Id
                  ?? (await st.Query("select id from mem.document where archive_path = @p", r => r.GetGuid(0), ("p", archivePath)).ConfigureAwait(false)).Cast<Guid?>().FirstOrDefault();
        if (doc is null)
        {
            doc = Guid.NewGuid();
            st.Plan.Documents.Add(new DocumentRow(doc.Value, DocumentKind(archivePath), archivePath));
        }
        var rev = st.Plan.DocRevs.FirstOrDefault(x => x.Document == doc && x.Sha256 == sha)?.Id
                  ?? (await st.Query("select id from mem.document_revision where document = @d and sha256 = @s", r => r.GetGuid(0), ("d", doc), ("s", sha)).ConfigureAwait(false)).Cast<Guid?>().FirstOrDefault();
        if (rev is null)
        {
            rev = Guid.NewGuid();
            st.Plan.DocRevs.Add(new DocRevRow(rev.Value, doc.Value, sha));
        }
        return rev.Value;
    }

    private static string DocumentKind(string path) =>
        path.Contains("/transcripts/", StringComparison.Ordinal) ? "transcript"
        : path.Contains("/notes/", StringComparison.Ordinal) ? "note"
        : path.Contains("map/people", StringComparison.Ordinal) ? "dossier"
        : path.Contains("org_chart", StringComparison.Ordinal) ? "org_chart" : "document";

    /// <summary>Review state of a new statement (4.2): accepted when the evidence is the operator's, a document or a source row and the basis is declared or observed.</summary>
    internal static string DefaultReview(string? overrideState, string basis, IReadOnlyList<EvSpec> ev) =>
        overrideState ?? (basis is "declared" or "observed" && ev.Any(e => e.Kind is "operator_statement" or "source_record" or "document_span") ? "accepted" : "proposed");

    private static bool Strong(IEnumerable<EvSpec> ev) => ev.Any(e => e.Kind is "operator_statement" or "source_record" or "document_span");
    private static bool Operator(IEnumerable<EvSpec> ev) => ev.Any(e => e.Kind == "operator_statement");
}
