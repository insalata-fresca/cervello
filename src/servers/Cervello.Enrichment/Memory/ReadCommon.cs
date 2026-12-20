using System.Globalization;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Memory;

/// <summary>Request validation and rendering shared by the three readers.</summary>
internal static class ReadCommon
{
    public static void NoUnknownKeys(JsonObject req, params string[] known)
    {
        foreach (var kv in req)
            if (!known.Contains(kv.Key))
                throw V2Exception.BadRequest("invalid_field", "unknown request key", V2Exception.Problem(kv.Key, "unknown key"));
    }

    public static string? OptStr(JsonObject req, string key, int min = 1, int max = 200)
    {
        if (!req.TryGetPropertyValue(key, out var n) || n is null) return null;
        if (n is not JsonValue v || !v.TryGetValue<string>(out var s)) throw V2Exception.BadRequest("invalid_field", key + " must be a string", V2Exception.Problem(key, "must be a string"));
        if (s.Length < min || s.Length > max) throw V2Exception.BadRequest("invalid_field", key + " has an invalid length", V2Exception.Problem(key, "invalid length"));
        return s;
    }

    /// <summary>An integer from a JSON node whatever its backing (parsed text or a CLR number put in by a caller).</summary>
    public static bool TryLong(JsonNode? n, out long l)
    {
        l = 0;
        if (n is not JsonValue v) return false;
        if (v.TryGetValue<long>(out l)) return true;
        if (v.TryGetValue<int>(out var i)) { l = i; return true; }
        return v.TryGetValue<System.Text.Json.JsonElement>(out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Number && e.TryGetInt64(out l);
    }

    public static int? OptInt(JsonObject req, string key, int min, int max)
    {
        if (!req.TryGetPropertyValue(key, out var n) || n is null) return null;
        if (!TryLong(n, out var l) || l < min || l > max)
            throw V2Exception.BadRequest("invalid_field", key + " is out of range", V2Exception.Problem(key, $"expected an integer in {min}..{max}"));
        return (int)l;
    }

    public static long? OptRevision(JsonObject req)
    {
        if (!req.TryGetPropertyValue("revision", out var n) || n is null) return null;
        if (!TryLong(n, out var l) || l < 0)
            throw V2Exception.BadRequest("invalid_field", "revision must be a non-negative integer", V2Exception.Problem("revision", "must be a non-negative integer"));
        return l;
    }

    public static DateOnly? OptDate(JsonObject req, string key)
    {
        var s = OptStr(req, key, 10, 10);
        if (s is null) return null;
        if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            throw V2Exception.BadRequest("invalid_field", key + " must be YYYY-MM-DD", V2Exception.Problem(key, "must be YYYY-MM-DD"));
        return d;
    }

    public static List<string> StrList(JsonObject req, string key, int min, int max, int itemMax = 200, bool required = false)
    {
        if (!req.TryGetPropertyValue(key, out var n) || n is null)
        {
            if (required || min > 0) throw V2Exception.BadRequest("missing_field", key + " is required", V2Exception.Problem(key, "required"));
            return [];
        }
        if (n is not JsonArray a || a.Count < min || a.Count > max)
            throw V2Exception.BadRequest("invalid_field", key + " must be an array of " + min + ".." + max + " strings", V2Exception.Problem(key, "invalid array"));
        var res = new List<string>();
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] is not JsonValue v || !v.TryGetValue<string>(out var s) || s.Length < 1 || s.Length > itemMax)
                throw V2Exception.BadRequest("invalid_field", key + " holds an invalid item", V2Exception.Problem($"{key}[{i}]", "must be a non-empty string"));
            res.Add(s);
        }
        return res;
    }

    /// <summary>"e_..." or a legacy slug to an entity id (404 not_found when unknown). Mentions are handled by the caller.</summary>
    public static async Task<Guid> EntityRef(ReadTx tx, string raw, CancellationToken ct, bool allowMention = false)
    {
        if (Wire.TryParse(raw, Wire.Entity, out var e))
        {
            await using var c = tx.Cmd("select 1 from mem.entity where id = @i and change_set <= @r");
            c.Parameters.AddWithValue("i", e); c.Parameters.AddWithValue("r", tx.Revision);
            if (await c.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null) return e;
            throw V2Exception.NotFound("not_found", "the entity does not exist at this revision");
        }
        if (allowMention && Wire.TryParse(raw, Wire.Mention, out var mn))
        {
            await using var c = tx.Cmd("select 1 from mem.mention where id = @i and change_set <= @r");
            c.Parameters.AddWithValue("i", mn); c.Parameters.AddWithValue("r", tx.Revision);
            if (await c.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null) return mn;
            throw V2Exception.NotFound("not_found", "the mention does not exist at this revision");
        }
        await using (var c = tx.Cmd("select entity from mem.entity_key where namespace = 'slug' and key = @k and change_set <= @r"))
        {
            c.Parameters.AddWithValue("k", raw); c.Parameters.AddWithValue("r", tx.Revision);
            if (await c.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid g) return g;
        }
        throw V2Exception.NotFound("not_found", "the reference is unknown");
    }

    // ── rendering ─────────────────────────────────────────────────────────────────────────
    private static JsonObject Edge(string prec, DateOnly? lo, DateOnly? hi, DateOnly? seen)
    {
        var o = new JsonObject { ["precision"] = prec };
        switch (prec)
        {
            case "day": o["date"] = Wire.Date(lo!.Value); break;
            case "month": o["date"] = lo!.Value.ToString("yyyy-MM", CultureInfo.InvariantCulture); break;
            case "year": o["date"] = lo!.Value.ToString("yyyy", CultureInfo.InvariantCulture); break;
            case "last_seen": o["date"] = Wire.Date(seen!.Value); break;
            case "approx" when lo is not null && hi is not null: o["window"] = new JsonArray(Wire.Date(lo.Value), Wire.Date(hi.Value)); break;
        }
        return o;
    }

    public static JsonObject TimeJson(ReadModel m, Stmt s) => new()
    {
        ["from"] = Edge(s.VfPrec, s.VfLo, s.VfHi, null),
        ["to"] = Edge(s.VtPrec, s.VtLo, s.VtHi, s.VtLo),
        ["wording"] = s.Wording,
        ["said_at"] = Wire.DateOrNull(s.SaidAt),
        ["anchor"] = Wire.Date(s.Anchor),
        ["class"] = m.ClassOf(s),
        ["reason"] = m.ReasonOf(s),
    };

    public static JsonNode? RetractedJson(Stmt s)
    {
        if (s.Retracted.Count == 0 || s.Whole) return null;
        JsonObject One((DateOnly? From, DateOnly? To) r) => new() { ["from"] = Wire.DateOrNull(r.From), ["to"] = Wire.DateOrNull(r.To) };
        return s.Retracted.Count == 1 ? One(s.Retracted[0]) : new JsonArray(s.Retracted.Select(r => (JsonNode)One(r)).ToArray());
    }

    public static JsonObject StatementJson(ReadModel m, Stmt s, JsonArray evidence) => new()
    {
        ["id"] = Wire.Id(Wire.Statement, s.Id),
        ["subject"] = s.SubjectWire,
        ["polarity"] = s.Polarity,
        ["value"] = s.ValueJson(),
        ["qualifiers"] = s.Qualifiers.DeepClone(),
        ["basis"] = s.Basis,
        ["certainty"] = s.Certainty,
        ["review"] = s.Review,
        ["authoritative"] = m.Authoritative(s),
        ["time"] = TimeJson(m, s),
        ["evidence"] = evidence,
        ["corrects"] = Wire.IdOrNull(Wire.Statement, s.Corrects),
        ["retracted"] = RetractedJson(s),
    };

    /// <summary>Evidence rows in force (or all, for explain) of the given statements: id, kind and the fields needed by the callers.</summary>
    public sealed record EvRow(Guid Id, Guid Statement, long ChangeSet, string Kind, bool Effective, Guid? SourceRecord, Guid? DocRev, string? Locator,
                               string? Interface, string? Wording, DateOnly? SaidAt, Guid[]? Premises, string? Rationale, string? Ref, string? Limitation,
                               DateOnly? ObservedOn, Guid? Import, string? RecordKey, string? Path, string? Original, string? ArchivePath, string? Sha256);

    public static async Task<Dictionary<Guid, List<EvRow>>> LoadEvidence(ReadTx tx, IReadOnlyCollection<Guid> statements, bool includeVoid, CancellationToken ct)
    {
        var res = new Dictionary<Guid, List<EvRow>>();
        if (statements.Count == 0) return res;
        await using var c = tx.Cmd("""
            select e.id, e.statement, e.change_set, e.kind,
                   coalesce((select st.state from mem.evidence_state st where st.evidence = e.id and st.change_set <= @r order by st.change_set desc limit 1), 'effective') = 'effective',
                   e.source_record, e.document_revision, e.locator::text, e.interface, e.wording, e.said_at, e.premises, e.rationale, e.ref, e.limitation,
                   i.observed_on, sr.import, sr.record_key, sr.path, sr.original::text, d.archive_path, dr.sha256
              from mem.evidence e
              left join mem.source_record sr on sr.id = e.source_record
              left join mem.import i on i.id = sr.import
              left join mem.document_revision dr on dr.id = e.document_revision
              left join mem.document d on d.id = dr.document
             where e.statement = any(@ids) and e.change_set <= @r
             order by e.change_set, e.id
            """);
        c.Parameters.AddWithValue("r", tx.Revision);
        c.Parameters.AddWithValue("ids", statements.ToArray());
        await using var r = await c.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var eff = r.GetBoolean(4);
            if (!eff && !includeVoid) continue;
            var row = new EvRow(r.GetGuid(0), r.GetGuid(1), r.GetInt64(2), r.GetString(3), eff, ReadModel.G(r, 5), ReadModel.G(r, 6), ReadModel.S(r, 7), ReadModel.S(r, 8),
                ReadModel.S(r, 9), ReadModel.D(r, 10), r.IsDBNull(11) ? null : r.GetFieldValue<Guid[]>(11), ReadModel.S(r, 12), ReadModel.S(r, 13), ReadModel.S(r, 14),
                ReadModel.D(r, 15), ReadModel.G(r, 16), ReadModel.S(r, 17), ReadModel.S(r, 18), ReadModel.S(r, 19), ReadModel.S(r, 20), ReadModel.S(r, 21));
            if (!res.TryGetValue(row.Statement, out var l)) res[row.Statement] = l = new();
            l.Add(row);
        }
        return res;
    }

    /// <summary>Evidence summary of recall: id, kind and the observation date of a source record.</summary>
    public static JsonObject EvidenceSummary(EvRow e) => new()
    {
        ["id"] = Wire.Id(Wire.Evidence, e.Id),
        ["kind"] = e.Kind,
        ["observed_on"] = e.Kind == "source_record" ? Wire.DateOrNull(e.ObservedOn) : null,
    };

    /// <summary>Full evidence entry of explain (6.3): what the source said, what an agent inferred.</summary>
    public static JsonObject EvidenceFull(EvRow e, bool withId = true)
    {
        var o = new JsonObject();
        if (withId) o["id"] = Wire.Id(Wire.Evidence, e.Id);
        o["kind"] = e.Kind;
        switch (e.Kind)
        {
            case "source_record":
                if (withId) o["observed_on"] = Wire.DateOrNull(e.ObservedOn);
                o["import"] = Wire.IdOrNull(Wire.Import, e.Import);
                o["record_key"] = e.RecordKey; o["path"] = e.Path; o["original"] = Wire.ParseJson(e.Original);
                break;
            case "document_span":
                o["archive_path"] = e.ArchivePath; o["sha256"] = e.Sha256; o["locator"] = Wire.ParseJson(e.Locator);
                break;
            case "operator_statement":
                o["interface"] = e.Interface; o["wording"] = e.Wording; o["said_at"] = Wire.DateOrNull(e.SaidAt);
                break;
            case "agent_inference":
                o["premises"] = new JsonArray((e.Premises ?? []).Select(p => (JsonNode)Wire.Id(Wire.Statement, p)).ToArray());
                o["rationale"] = e.Rationale;
                break;
            case "reference":
                o["ref"] = e.Ref; o["limitation"] = e.Limitation;
                break;
        }
        if (!e.Effective) o["state"] = "void";
        return o;
    }

    /// <summary>Resolved view of a canonical entity: core predicates only, the top rows, grouped by predicate.</summary>
    /// <remarks>A related entity carries its typed view without the two hierarchy edges (part_of, reports_to): they are the edges depth 2 walks, never repeated inside a neighbour (fixture recall.person-depth-1).</remarks>
    public static JsonObject ResolvedOf(ReadModel m, Guid canonical, string kind, ISet<string>? predicates, bool relatedView = false)
    {
        var o = new JsonObject();
        foreach (var g in m.Resolved.Where(r => r.SubjectCanon == canonical && r.IsTop && r.Predicate != "note" && r.Predicate != "participated_in" && !(relatedView && r.Predicate is "part_of" or "reports_to") && !(r.Predicate == "name" && kind == "person")
                                                 && (predicates is null || predicates.Contains(r.Predicate)))
                                    .GroupBy(r => r.Predicate))
        {
            var arr = new JsonArray();
            foreach (var r in g.OrderBy(x => x.Rank).ThenBy(x => x.Statement))
            {
                var s = m.ById[r.Statement];
                arr.Add(new JsonObject { ["statement"] = Wire.Id(Wire.Statement, r.Statement), ["value"] = s.ValueJson(true), ["scope"] = r.Scope, ["class"] = r.Class });
            }
            o[g.Key] = arr;
        }
        return o;
    }
}
