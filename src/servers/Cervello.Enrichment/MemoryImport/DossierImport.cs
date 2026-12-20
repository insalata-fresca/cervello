using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>
/// <c>POST /v3/import/dossiers</c> (contract 7.1, 10.3): every <c>*.md</c> of <c>repo_dir</c> becomes one entity with its frontmatter as
/// statements and its body kept VERBATIM, one <c>note</c> per <c>## </c> section. Nothing in the body is parsed, split or interpreted.
/// Identity links from equal names are PROPOSALS (never accepted here).
/// </summary>
public sealed class DossierImport
{
    public const string Tool = "import.dossiers";
    public const string Scope = "dossiers";
    private const string ThreadDir = "map/threads";
    internal const string ThreadScope = "dossiers:map/threads";
    private const string ThreadAnchorPrefix = "thread:";
    private static readonly Regex PredicateKeyRx = new("^[a-z][a-z0-9_]*$", RegexOptions.CultureInvariant);
    private static readonly Regex KindRx = new("^[a-z][a-z0-9_]{0,39}$", RegexOptions.CultureInvariant);

    private readonly IMemory _memory;
    private readonly IRepoFiles _repo;
    private readonly IV2Clock _clock;

    public DossierImport(IMemory memory, IRepoFiles repo, IV2Clock clock) { _memory = memory; _repo = repo; _clock = clock; }

    private sealed class Doc
    {
        public string Stem = "", Path = "", Sha = "", Name = "", Kind = "person";
        public List<string> Aliases = [];
        public JsonObject Front = new();
        public List<(string Key, JsonNode Value, bool IsList)> Fields = [];
        public DateOnly? Updated;
        public string? MigratedFrom;
        public List<(string Section, string Text)> Sections = [];
    }

    public async Task<JsonObject> RunAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var importKey = rq.String("import_key", required: true, singleLine: true, maxLen: 150)!;
        var observedText = rq.String("observed_on", singleLine: true, maxLen: 10);
        var complete = rq.Bool("complete");
        var confirm = rq.Bool("confirm", true);
        var repoDir = rq.String("repo_dir", required: true, singleLine: true, maxLen: 300)!;
        var entityKind = rq.String("entity_kind", singleLine: true, maxLen: 40);
        rq.String("logged_by", singleLine: true, maxLen: 20);
        var loggedAtText = rq.String("logged_at", singleLine: true, maxLen: 16);
        rq.RejectUnknown();

        if (importKey.Length < 3) throw V2Exception.BadRequest("invalid_field", "import_key is too short", V2Exception.Problem("import_key", "at least 3 characters"));
        if (repoDir.StartsWith('/') || repoDir.Contains("..", StringComparison.Ordinal))
            throw V2Exception.BadRequest("invalid_field", "repo_dir is not a repository path", V2Exception.Problem("repo_dir", "must be a relative repository path"));
        var dir = repoDir.Trim('/');
        var threads = dir == ThreadDir;
        if (threads ? entityKind != "thread" : entityKind is not null)
            throw V2Exception.BadRequest("invalid_field", "entity_kind does not match repo_dir",
                V2Exception.Problem("entity_kind", "use thread with map/threads and omit it for legacy dossiers"));
        var scope = threads ? ThreadScope : Scope;
        var dossierNs = threads ? "dossier_thread" : "dossier";
        var anchorPrefix = threads ? ThreadAnchorPrefix : "";
        if (threads) importKey = "dossier-threads:" + importKey;
        var logged = _clock.NowLocal;
        if (loggedAtText is not null && !V2Request.TryMinute(loggedAtText, out logged))
            throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));
        var observed = DateOnly.FromDateTime(logged);
        if (observedText is not null && !ImportJson.TryDate(observedText, out observed))
            throw V2Exception.BadRequest("invalid_field", "observed_on must be YYYY-MM-DD", V2Exception.Problem("observed_on", "must be YYYY-MM-DD"));

        var entries = await RepoMutator.Guard(() => _repo.ListAsync(dir, ct)).ConfigureAwait(false);
        var wanted = entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".md", StringComparison.Ordinal) && !e.Name.StartsWith('_'))
            .OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
        if (entries.Count == 0) throw V2Exception.NotFound("not_found", "no directory at repo_dir");

        var docs = new List<Doc>();
        var skipped = new JsonArray();
        var skippedCount = 0;
        var shas = new StringBuilder();
        foreach (var e in wanted)
        {
            var file = await ImportJson.ReadAsync(_repo, e.Path, ct).ConfigureAwait(false);
            if (file is null)
            {
                if (threads) skippedCount++;
                continue;
            }
            var sha = ImportJson.Sha256Hex(file.Bytes);
            shas.Append(sha);
            var stem = e.Name[..^3];
            var content = threads ? ImportJson.DecodeUtf8(file.Bytes) : Encoding.UTF8.GetString(file.Bytes);
            var validAnchor = threads ? AboutRefs.HasGrammar(anchorPrefix + stem) : !stem.StartsWith(ThreadAnchorPrefix, StringComparison.Ordinal);
            var doc = content is null || !validAnchor
                ? null
                : Parse(stem, e.Path, sha, content, threads);
            if (doc is null)
            {
                skippedCount++;
                if (!threads) skipped.Add(new JsonObject { ["path"] = e.Path, ["code"] = "unparsable" });
            }
            else
            {
                if (threads) doc.Kind = "thread";
                docs.Add(doc);
            }
        }

        JsonNode Skipped() => threads ? JsonValue.Create(skippedCount)! : skipped;
        JsonObject DossierKey(string stem) => new() { ["ns"] = dossierNs, ["key"] = stem };
        JsonObject Unchanged(long revision) => new()
        {
            ["status"] = "unchanged", ["revision"] = revision, ["files"] = docs.Count, ["entities"] = 0,
            ["statements"] = 0, ["candidate_links"] = 0, ["skipped"] = Skipped(),
        };
        if (await _memory.TryReplayAsync(importKey, ct).ConfigureAwait(false) is { } stored)
            return Unchanged(LayerBatches.Revision(stored));
        var baseline = await _memory.BaselineAsync(scope, observed, ct).ConfigureAwait(false);
        var ops = new JsonArray();
        var records = new JsonArray();
        var statements = 0;
        var evidenceAdded = 0;
        var retractions = 0;
        var links = 0;
        var existingNames = new Dictionary<string, Dictionary<string, List<ExistingNamed>>>(StringComparer.Ordinal);
        foreach (var kind in docs.Select(d => d.Kind).Distinct(StringComparer.Ordinal))
            existingNames[kind] = await NameIndex.FindAsync(_memory, docs.Where(d => d.Kind == kind).SelectMany(d => d.Aliases.Prepend(d.Name)), kind, ct).ConfigureAwait(false);

        var nameRefs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in docs)
        {
            var subject = new JsonObject
            {
                ["key"] = DossierKey(d.Stem),
                ["create"] = new JsonObject { ["kind"] = d.Kind, ["provisional"] = false },
                ["keys"] = new JsonArray(new JsonObject { ["ns"] = "slug", ["key"] = anchorPrefix + d.Stem }),
            };
            var frontKey = $"dossier:{d.Stem}:front";
            records.Add(new JsonObject { ["key"] = frontKey, ["path"] = d.Path, ["original"] = d.Front.DeepClone() });
            var lastSeen = d.Updated ?? observed;

            // a dossier seen before (re-import): a claim that still holds gets evidence only; one that changed is superseded below
            var existing = baseline.Records.FirstOrDefault(r => r.RecordKeys.Contains(frontKey));
            var produced = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);

            JsonObject Assert(string predicate, JsonObject value, string evidenceKey, string? section = null, string? reference = null)
            {
                var valueKey = value["text"] is JsonValue tv ? "text:" + tv.GetValue<string>() : "literal:" + ImportJson.Canonical(value["literal"]);
                if (!produced.TryGetValue(predicate, out var keys)) produced[predicate] = keys = new HashSet<string>(StringComparer.Ordinal);
                keys.Add(valueKey);
                var held = existing?.Claims.FirstOrDefault(c => c.Predicate == predicate && c.Scope == "dossier" && c.ValueKey == valueKey && !c.RetractedAtD);
                if (held is not null)
                {
                    evidenceAdded++;
                    var add = new JsonObject
                    {
                        ["op"] = "add_evidence", ["target"] = held.StatementId,
                        ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(evidenceKey)),
                    };
                    if (reference is not null) add["ref"] = reference;
                    return add;
                }
                statements++;
                var q = new JsonObject { ["scope"] = "dossier" };
                if (section is not null) q["section"] = section;
                var o = new JsonObject
                {
                    ["op"] = "assert", ["subject"] = subject.DeepClone(), ["predicate"] = predicate, ["value"] = value, ["qualifiers"] = q,
                    ["basis"] = "declared", ["certainty"] = "firm", ["review"] = "accepted", ["valid"] = ImportJson.Valid(lastSeen),
                    ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(evidenceKey)),
                };
                if (reference is not null) o["ref"] = reference;
                return o;
            }

            nameRefs[d.Stem] = "$nm_" + nameRefs.Count;
            ops.Add(Assert("name", new JsonObject { ["text"] = d.Name }, frontKey, reference: nameRefs[d.Stem]));
            foreach (var a in d.Aliases) ops.Add(Assert("alias", new JsonObject { ["text"] = a }, frontKey));
            foreach (var (key, value, isList) in d.Fields)
            {
                if (key is "name" or "aliases") continue;
                if (key == "tags") { foreach (var t in ((JsonArray)value).Select(x => x!.GetValue<string>()).Where(t => t.Length > 0)) ops.Add(Assert("dossier.tag", new JsonObject { ["text"] = t }, frontKey)); continue; }
                if (key is "type" or "updated" or "migrated_from") continue;
                var predicate = key switch { "org" => "dossier.org", "role_in_my_world" => "dossier.role_in_my_world", "tier" => "dossier.tier", _ => "dossier." + NormaliseKey(key) };
                if (!PredicateKeyRx.IsMatch(predicate["dossier.".Length..])) continue;
                if (isList)
                {
                    foreach (var item in ((JsonArray)value).Select(x => x!.GetValue<string>()).Where(x => x.Length > 0))
                        ops.Add(Assert(predicate, new JsonObject { ["text"] = item }, frontKey));
                    continue;
                }
                var text = value.GetValue<string>();
                if (text.Length == 0) continue;
                ops.Add(Assert(predicate, Literalise(text, forceLiteral: key == "tier"), frontKey));
            }
            foreach (var (section, text) in d.Sections)
            {
                var sectionKey = $"dossier:{d.Stem}:{section}";
                records.Add(new JsonObject
                {
                    ["key"] = sectionKey, ["path"] = d.Path,
                    ["original"] = new JsonObject { ["path"] = d.Path, ["sha256"] = d.Sha, ["migrated_from"] = d.MigratedFrom, ["section"] = section },
                });
                ops.Add(Assert("note", new JsonObject { ["text"] = text }, sectionKey, section));
            }
            if (existing is not null)
                foreach (var c in existing.Claims.Where(c => !c.RetractedAtD && c.Scope == "dossier" && produced.ContainsKey(c.Predicate) && !produced[c.Predicate].Contains(c.ValueKey)))
                {
                    // a single-valued field with a new value is superseded; a list or a section absent from the new file only when the import is declared complete
                    var multi = c.Predicate is "alias" or "dossier.tag" or "note";
                    if (multi && !complete) continue;
                    retractions++;
                    ops.Add(new JsonObject
                    {
                        ["op"] = "retract", ["target"] = c.StatementId, ["range"] = "whole",
                        ["reason"] = "dossier file changed: superseded",
                        ["evidence"] = new JsonArray(ImportJson.SourceRecordEvidence(frontKey)),
                    });
                }
        }

        // proposed links: equal normalised name or alias, to existing entities and between these dossiers (never when the dossier already exists)
        var linked = new HashSet<string>(StringComparer.Ordinal);
        var seenNorms = new List<(Doc Doc, HashSet<string> Norms)>();
        foreach (var d in docs)
        {
            var norms = d.Aliases.Prepend(d.Name).Select(n => MemNorm.Norm(n)).Where(n => n is not null).Select(n => n!).ToHashSet(StringComparer.Ordinal);
            var already = await _memory.RefToEntityAsync(anchorPrefix + d.Stem, ct).ConfigureAwait(false) is not null;
            if (!already)
            {
                var own = new JsonObject { ["key"] = DossierKey(d.Stem) };
                foreach (var norm in norms.OrderBy(n => n, StringComparer.Ordinal))
                    if (existingNames[d.Kind].TryGetValue(norm, out var hits))
                        foreach (var h in hits)
                            if (linked.Add(d.Stem + ">" + h.EntityId))
                            { ops.Add(Link(own, JsonValue.Create(h.EntityId)!, nameRefs[d.Stem], h.NameStatementId)); links++; }
                foreach (var (other, otherNorms) in seenNorms)
                    if (other.Kind == d.Kind && otherNorms.Overlaps(norms) && linked.Add(other.Stem + ">" + d.Stem))
                    {
                        ops.Add(Link(new JsonObject { ["key"] = DossierKey(other.Stem) }, own, nameRefs[other.Stem], nameRefs[d.Stem]));
                        links++;
                    }
            }
            seenNorms.Add((d, norms));
        }

        if (docs.Count == 0)
            return Unchanged(await _memory.HeadAsync(ct).ConfigureAwait(false));

        var import = ImportJson.Envelope("dossiers", scope, ImportJson.Sha256Hex(shas.ToString()), observed, complete, baseline.ImportIds.LastOrDefault(),
            new JsonObject { ["repo_dir"] = dir }, records);
        var request = ImportJson.Request(importKey, "import:" + importKey, import, ops, logged, Tool, confirm);
        var answer = await _memory.RememberAsync(request, new WriteContext("import", Tool, logged), ct).ConfigureAwait(false);
        ImportJson.RequireOutcome(answer, confirm);
        if (threads && LayerBatches.Replayed(answer)) return Unchanged(LayerBatches.Revision(answer));
        return new JsonObject
        {
            ["status"] = LayerBatches.Replayed(answer) ? "unchanged" : confirm ? "committed" : "preview",
            ["revision"] = LayerBatches.Revision(answer),
            ["files"] = docs.Count,
            ["entities"] = docs.Count,
            ["statements"] = statements,
            ["evidence_added"] = evidenceAdded,
            ["retractions"] = retractions,
            ["candidate_links"] = links,
            ["skipped"] = Skipped(),
        };
    }

    private static JsonObject Link(JsonNode a, JsonNode b, string premiseA, string premiseB) => new()
    {
        ["op"] = "relate", ["subject"] = a.DeepClone(), ["predicate"] = "same_as", ["object"] = b.DeepClone(),
        ["basis"] = "inferred", ["certainty"] = "tentative", ["review"] = "proposed",
        ["evidence"] = new JsonArray(ImportJson.Inference([premiseA, premiseB], "equal normalised full name")),
    };

    private static string NormaliseKey(string key) => key.Trim().ToLowerInvariant().Replace(' ', '_').Replace('-', '_');

    /// <summary>A number or a boolean is a literal; any other value is text (a tier is always a literal).</summary>
    private static JsonObject Literalise(string text, bool forceLiteral)
    {
        if (bool.TryParse(text, out var b)) return new JsonObject { ["literal"] = b };
        if (long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)) return new JsonObject { ["literal"] = n };
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) && !double.IsNaN(f) && !double.IsInfinity(f)) return new JsonObject { ["literal"] = f };
        return forceLiteral ? new JsonObject { ["literal"] = text } : new JsonObject { ["text"] = text };
    }

    // ── one file ────────────────────────────────────────────────────────────────────────────────

    private static Doc? Parse(string stem, string path, string sha, string text, bool threads)
    {
        var fm = FrontMatter.ParseLenient(text);
        if (fm is null) return null;
        var d = new Doc { Stem = stem, Path = path, Sha = sha };
        foreach (var line in fm.Lines)
        {
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] is '#' or '-') continue;
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var key = line[..colon];
            if (d.Fields.Any(f => f.Key == key)) continue;
            var info = fm.InspectList(key);
            if (info.Form is FrontMatter.ListForm.Flow or FrontMatter.ListForm.Block || (key is "aliases" or "tags"))
            {
                var items = new JsonArray();
                foreach (var i in fm.List(key)) items.Add(i);
                d.Fields.Add((key, items, true));
                d.Front[key] = items.DeepClone();
            }
            else
            {
                var v = fm.Scalar(key) ?? "";
                d.Fields.Add((key, JsonValue.Create(v)!, false));
                d.Front[key] = v;
            }
        }
        var name = fm.Scalar("name")?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        d.Name = name;
        d.Aliases = fm.List("aliases").Select(a => a.Trim()).Where(a => a.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var kind = NormaliseKey(fm.Scalar("type") ?? "person");
        d.Kind = KindRx.IsMatch(kind) ? kind : "person";
        d.Updated = ImportJson.TryDate(fm.Scalar("updated"), out var up) ? up : null;
        d.MigratedFrom = fm.Scalar("migrated_from");
        d.Sections = Sections(fm.Rest, preserveLineEndings: threads);
        return d;
    }

    /// <summary>The body split at <c>## </c> headings; text before the first one is <c>intro</c>. Each section text is kept verbatim (trimmed); an empty one is dropped.</summary>
    public static List<(string Section, string Text)> Sections(string rest, bool preserveLineEndings = false)
    {
        if (!preserveLineEndings) rest = rest.Replace("\r\n", "\n", StringComparison.Ordinal);
        var result = new List<(string, string)>();
        var current = "intro";
        var sectionStart = 0;
        void Flush(int end)
        {
            var t = rest[sectionStart..end].Trim();
            if (t.Length > 0) result.Add((current, t));
        }
        foreach (Match heading in Regex.Matches(rest, @"^## ([^\n]*)\n?", RegexOptions.Multiline | RegexOptions.CultureInvariant))
        {
            Flush(heading.Index);
            current = SectionSlug(heading.Groups[1].Value);
            sectionStart = heading.Index + heading.Length;
        }
        Flush(rest.Length);
        return result;
    }

    public static string SectionSlug(string heading)
    {
        var n = MemNorm.Norm(heading);
        return n is null ? "section" : n.Replace(' ', '_');
    }
}
