using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Npgsql;

namespace Cervello.Enrichment.Memory;

public sealed partial class MemoryService
{
    public Task<IReadOnlyList<CaptureClaim>> CaptureClaimsAsync(long revision, DateOnly today, string[] entities, string[] predicates, CancellationToken ct) =>
        MemoryDb.Guard<IReadOnlyList<CaptureClaim>>(async () =>
        {
            await using var tx = await _db.BeginReadAsync(revision, ct).ConfigureAwait(false);
            await using var cmd = tx.Cmd("""
                with targets as (
                    select coalesce(i.canonical, e.id) as id from unnest(@entities::uuid[]) e(id)
                    left join mem.identity_closure(@revision) i on i.entity = e.id
                )
                select id, case when predicate = 'self' then subject_canonical else subject end, predicate, value_text, value_entity, qualifiers ->> 'section',
                       basis, review, coalesce(retracted @> @today, false)
                from mem.statement_state(@revision)
                where predicate = any(@predicates) and polarity = 'affirmed' and review in ('accepted', 'proposed')
                  and subject is not null and not whole_retracted
                  and (cardinality(@entities) = 0 or subject_canonical in (select id from targets))
                order by change_set, seq
                """);
            cmd.Parameters.AddWithValue("revision", tx.Revision);
            cmd.Parameters.AddWithValue("today", today);
            cmd.Parameters.AddWithValue("entities", entities.Select(id => Wire.TryParse(id, Wire.Entity, out var key)
                ? key : throw V2Exception.BadRequest("unknown_entity", "an entity id is invalid")).ToArray());
            cmd.Parameters.AddWithValue("predicates", predicates);
            var claims = new List<CaptureClaim>();
            await using var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
                claims.Add(new CaptureClaim(Wire.Id(Wire.Statement, rows.GetGuid(0)), Wire.Id(Wire.Entity, rows.GetGuid(1)),
                    rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3),
                    rows.IsDBNull(4) ? null : Wire.Id(Wire.Entity, rows.GetGuid(4)), rows.IsDBNull(5) ? null : rows.GetString(5),
                    rows.GetString(6), rows.GetString(7), rows.GetBoolean(8)));
            return claims;
        });

    public Task<JsonObject?> TryReplayAsync(string idempotencyKey, CancellationToken ct) => MemoryDb.Guard(() => _writer.TryReplayAsync(idempotencyKey, ct));

    public Task<IReadOnlyList<NameMatch>> FindByNormNameAsync(string normName, string kind, CancellationToken ct) => MemoryDb.Guard<IReadOnlyList<NameMatch>>(async () =>
    {
        await using var tx = await _db.BeginReadAsync(null, ct).ConfigureAwait(false);
        await using var cmd = tx.Cmd("""
            select s.subject_entity, s.id, s.predicate
              from mem.statement s join mem.entity e on e.id = s.subject_entity
             where s.predicate in ('name', 'alias') and s.value_norm = mem.norm(@n) and e.kind = @k and s.polarity = 'affirmed'
               and coalesce((select r.state from mem.review r where r.statement = s.id order by r.change_set desc limit 1), 'proposed') in ('accepted', 'proposed')
               and not coalesce((select eff = datemultirange(daterange(null, null)) from mem.retraction_effect(@r) t where t.target = s.id), false)
             order by e.change_set, s.subject_entity, s.id
            """);
        cmd.Parameters.AddWithValue("n", normName); cmd.Parameters.AddWithValue("k", kind); cmd.Parameters.AddWithValue("r", tx.Revision);
        var list = new List<NameMatch>();
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false)) list.Add(new NameMatch(Wire.Id(Wire.Entity, r.GetGuid(0)), Wire.Id(Wire.Statement, r.GetGuid(1)), r.GetString(2)));
        return list;
    });

    public Task<long> HeadAsync(CancellationToken ct) => MemoryDb.Guard(async () =>
    {
        await using var c = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("select revision from mem.ledger_head", c);
        return (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false))!;
    });

    public Task<string?> RefToEntityAsync(string reference, CancellationToken ct) => MemoryDb.Guard(async () =>
    {
        await using var c = await _db.OpenAsync(ct).ConfigureAwait(false);
        if (Wire.TryParse(reference, Wire.Entity, out var g))
        {
            await using var cmd = new NpgsqlCommand("select 1 from mem.entity where id = @i", c);
            cmd.Parameters.AddWithValue("i", g);
            return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is null ? null : reference;
        }
        await using var slug = new NpgsqlCommand("select entity from mem.entity_key where namespace = 'slug' and key = @k", c);
        slug.Parameters.AddWithValue("k", reference);
        return await slug.ExecuteScalarAsync(ct).ConfigureAwait(false) is Guid e ? Wire.Id(Wire.Entity, e) : null;
    });

    public Task<string> EntityRefForOutputAsync(string entityId, CancellationToken ct) => MemoryDb.Guard(async () =>
    {
        if (!Wire.TryParse(entityId, Wire.Entity, out var g)) return entityId;
        await using var c = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("select key from mem.entity_key where namespace = 'slug' and entity = @e order by change_set, key limit 1", c);
        cmd.Parameters.AddWithValue("e", g);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is string s ? s : entityId;
    });

    public Task<DateOnly?> LastSeenAsync(string entityId, CancellationToken ct) => MemoryDb.Guard(async () =>
    {
        if (!Wire.TryParse(entityId, Wire.Entity, out var g)) return (DateOnly?)null;
        await using var tx = await _db.BeginReadAsync(null, ct).ConfigureAwait(false);
        await using var cmd = tx.Cmd("select max(occurred_at)::date from mem.events_of(@e, date '0001-01-01', @today, @r)");
        cmd.Parameters.AddWithValue("e", g);
        cmd.Parameters.AddWithValue("today", DateOnly.FromDateTime(_clock.NowLocal));
        cmd.Parameters.AddWithValue("r", tx.Revision);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is DateTime d ? DateOnly.FromDateTime(d) : null;
    });

    public Task<IReadOnlyList<EventRow>> EventsAsync(string? entityId, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct) =>
        EventsFilteredAsync(null, entityId, from, to, kind, q, limit, descending, ct);

    public Task<string?> EntityKindAsync(string entityId, CancellationToken ct) => MemoryDb.Guard(async () =>
    {
        if (!Wire.TryParse(entityId, Wire.Entity, out var g)) return null;
        await using var c = await _db.OpenAsync(ct).ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("select kind from mem.entity where id = @i", c);
        cmd.Parameters.AddWithValue("i", g);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    });

    /// <summary>
    /// A link statement (participation or about) is in force for an event when it is visible at the revision, its latest review is <c>accepted</c> and no
    /// effective retraction covers the event's date: a retracted range counts unless a restoring row of THAT retraction covers the date too (the per-target
    /// form of mem.retraction_effect, so the test probes the indexes of one statement instead of building the effect of the whole ledger).
    /// </summary>
    private static string LinkLive(string s, string day) => $"""
        coalesce((select rv.state from mem.review rv where rv.statement = {s}.id and rv.change_set <= @r order by rv.change_set desc limit 1), 'proposed') = 'accepted'
        and not exists (select 1 from mem.retraction x
                         where x.target = {s}.id and x.restores is null and x.change_set <= @r and daterange(x.eff_from, x.eff_to, '[)') @> {day}
                           and not exists (select 1 from mem.retraction lq where lq.restores = x.id and lq.change_set <= @r and daterange(lq.eff_from, lq.eff_to, '[)') @> {day}))
        """;

    /// <summary>
    /// Events of contract 9.1 and 15.2 in one statement: the identity closure and the mention projection once, the candidate link statements of the
    /// filters through the statement indexes (subject or value, predicate), the current version of each candidate event only, and the participants and
    /// about links of the returned page only. Same semantics as mem.events_of plus <c>about</c>; never a whole-ledger statement_state. An
    /// <c>about</c> to an event (writable before 15.1 refused it) is never read: not as a match, not in <c>AboutRefs</c>.
    /// </summary>
    public Task<IReadOnlyList<EventRow>> EventsFilteredAsync(string? participant, string? involving, DateTime from, DateTime to, string? kind, string? q, int limit, bool descending, CancellationToken ct) =>
        MemoryDb.Guard<IReadOnlyList<EventRow>>(async () =>
        {
            Guid? Parse(string? id) => id is null ? null
                : Wire.TryParse(id, Wire.Entity, out var g) ? g : throw V2Exception.NotFound("not_found", "no such entity");
            var p = Parse(participant);
            var inv = Parse(involving);
            await using var tx = await _db.BeginReadAsync(null, ct).ConfigureAwait(false);
            var order = descending ? "desc" : "asc";
            var sql = $"""
                with ic as materialized (select entity, canonical from mem.identity_closure(@r)),
                mp as materialized (select mention, canonical from mem.mention_projection(@r)),
                p_c as (select coalesce((select canonical from ic where entity = @p), @p) as c),
                i_c as (select coalesce((select canonical from ic where entity = @i), @i) as c),
                p_ids as (select @p as id where @p is not null union select ic.entity from ic join p_c on ic.canonical = p_c.c),
                i_ids as (select @i as id where @i is not null union select ic.entity from ic join i_c on ic.canonical = i_c.c),
                links as materialized (
                  select 'p'::text as f, s.value_entity as event, s.id from mem.statement s
                   where @p is not null and s.predicate = 'participated_in' and s.polarity = 'affirmed' and s.value_kind = 'entity' and s.change_set <= @r
                     and (s.subject_entity in (select id from p_ids) or s.subject_mention in (select mp.mention from mp join p_c on mp.canonical = p_c.c))
                  union all
                  select 'i', s.value_entity, s.id from mem.statement s
                   where @i is not null and s.predicate = 'participated_in' and s.polarity = 'affirmed' and s.value_kind = 'entity' and s.change_set <= @r
                     and (s.subject_entity in (select id from i_ids) or s.subject_mention in (select mp.mention from mp join i_c on mp.canonical = i_c.c))
                  union all
                  select 'i', s.subject_entity, s.id from mem.statement s
                   where @i is not null and s.predicate = 'about' and s.polarity = 'affirmed' and s.value_kind = 'entity' and s.change_set <= @r
                     and s.subject_entity is not null and s.value_entity in (select id from i_ids)
                     and exists (select 1 from mem.entity ve where ve.id = s.value_entity and ve.kind <> 'event')),
                cur as (
                  select v.* from mem.event_current(@r) v where @p is null and @i is null
                  union all
                  select v.* from (select distinct event from links) c
                   cross join lateral (select * from mem.event_version e where e.event = c.event and e.change_set <= @r order by e.change_set desc limit 1) v
                   where not v.void),
                ev as (
                  select e.event, e.occurred_at, e.occurred_prec, e.kind, e.title, e.summary, e.change_set, e.document_revision, e.locator, e.occurred_on
                    from cur e
                   where e.occurred_prec <> 'unknown' and e.occurred_at between @from and @to
                     and (@kind::text is null or e.kind = @kind::text)
                     and (@q::text is null or e.title ilike '%' || @q::text || '%' or coalesce(e.summary, '') ilike '%' || @q::text || '%')
                     and (@p is null or exists (select 1 from links s where s.f = 'p' and s.event = e.event and {LinkLive("s", "e.occurred_on")}))
                     and (@i is null or exists (select 1 from links s where s.f = 'i' and s.event = e.event and {LinkLive("s", "e.occurred_on")}))
                   order by e.occurred_at {order}, e.event {order}
                   limit @limit)
                select ev.event, ev.occurred_at, ev.occurred_prec, ev.kind, ev.title, ev.summary, ev.change_set,
                       (select key from mem.entity_key k where k.entity = ev.event and k.namespace = 'legacy_event' limit 1),
                       c.recorded_at, c.interface, c.tool, coalesce(dd.archive_path, c.source ->> 'ref'), ev.locator::text,
                       coalesce((select array_agg(distinct coalesce('e_' || replace(s.subject_entity::text, '-', ''), 'm_' || replace(s.subject_mention::text, '-', '')))
                                   from mem.statement s
                                  where s.value_entity = ev.event and s.predicate = 'participated_in' and s.polarity = 'affirmed' and s.change_set <= @r
                                    and {LinkLive("s", "ev.occurred_on")}), array[]::text[]),
                       coalesce((select array_agg(distinct 'e_' || replace(s.value_entity::text, '-', ''))
                                   from mem.statement s
                                  where s.subject_entity = ev.event and s.predicate = 'about' and s.polarity = 'affirmed' and s.value_kind = 'entity' and s.change_set <= @r
                                    and exists (select 1 from mem.entity ve where ve.id = s.value_entity and ve.kind <> 'event')
                                    and {LinkLive("s", "ev.occurred_on")}), array[]::text[])
                  from ev join mem.change_set c on c.revision = ev.change_set
                  left join mem.document_revision dr on dr.id = ev.document_revision left join mem.document dd on dd.id = dr.document
                 order by ev.occurred_at {order}, ev.event {order}
                """;
            await using var cmd = tx.Cmd(sql);
            cmd.Parameters.AddWithValue("r", tx.Revision);
            cmd.Parameters.AddWithValue("from", from);
            cmd.Parameters.AddWithValue("to", to);
            cmd.Parameters.Add(new NpgsqlParameter("p", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)p ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("i", NpgsqlTypes.NpgsqlDbType.Uuid) { Value = (object?)inv ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("kind", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)kind ?? DBNull.Value });
            cmd.Parameters.Add(new NpgsqlParameter("q", NpgsqlTypes.NpgsqlDbType.Text) { Value = (object?)q ?? DBNull.Value });
            cmd.Parameters.AddWithValue("limit", System.Math.Clamp(limit, 1, 10000));
            var list = new EventSnapshotRows(tx.Revision);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                list.Add(new EventRow(Wire.Id(Wire.Entity, r.GetGuid(0)), r.GetDateTime(1), r.GetString(2), r.GetString(3), r.GetString(4), r.IsDBNull(5) ? null : r.GetString(5), r.IsDBNull(7) ? null : r.GetString(7),
                    r.GetFieldValue<string[]>(13), r.GetInt64(6), Wire.Minute(ZurichTime.FromUtc(r.GetDateTime(8))), r.GetString(9), r.GetString(10),
                    r.IsDBNull(11) ? null : r.GetString(11), r.IsDBNull(12) ? null : JsonNode.Parse(r.GetString(12)) as JsonObject)
                { AboutRefs = r.GetFieldValue<string[]>(14) });
            return list;
        });

    /// <summary>
    /// The baseline of an import scope (10.2): every source row ever observed in the scope up to <paramref name="observedOn"/> that still carries
    /// support (a row whose every claim is retracted on that date is left out), with the claims it supports and the last original seen.
    /// </summary>
    public Task<ImportBaseline> BaselineAsync(string scope, DateOnly observedOn, CancellationToken ct) => MemoryDb.Guard(async () =>
    {
        await using var tx = await _db.BeginReadAsync(null, ct).ConfigureAwait(false);
        var imports = new List<(Guid Id, DateOnly On, bool Complete)>();
        await using (var cmd = tx.Cmd("select id, observed_on, complete from mem.import where scope = @s and observed_on <= @d order by observed_on, change_set"))
        {
            cmd.Parameters.AddWithValue("s", scope); cmd.Parameters.AddWithValue("d", observedOn);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) imports.Add((r.GetGuid(0), r.GetFieldValue<DateOnly>(1), r.GetBoolean(2)));
        }
        if (imports.Count == 0) return new ImportBaseline([], false, null, []);
        var ids = imports.Select(i => i.Id).ToArray();

        // one row per (entity, source record): the entity is the subject of the statements the record is evidence for
        var rows = new List<(Guid Entity, string Key, JsonObject Original, string Sha, DateOnly On, Guid Statement)>();
        await using (var cmd = tx.Cmd("""
            select distinct s.subject, sr.record_key, sr.original::text, sr.original_sha256, i.observed_on, s.id
              from mem.statement_state(@r) s
              join mem.evidence_effective(@r) e on e.statement = s.id and e.kind = 'source_record'
              join mem.source_record sr on sr.id = e.source_record
              join mem.import i on i.id = sr.import
             where sr.import = any(@imps) and s.subject is not null
            """))
        {
            cmd.Parameters.AddWithValue("r", tx.Revision); cmd.Parameters.AddWithValue("imps", ids);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
                rows.Add((r.GetGuid(0), r.GetString(1), (JsonObject)JsonNode.Parse(r.GetString(2))!, r.GetString(3), r.GetFieldValue<DateOnly>(4), r.GetGuid(5)));
        }
        var claims = new Dictionary<Guid, (string Predicate, string Scope, string ValueKey, bool Retracted)>();
        await using (var cmd = tx.Cmd("""
            select id, predicate, scope_key, value_kind, value_entity, value_text, value_literal::text, retracted @> @d::date
              from mem.statement_state(@r) where id = any(@ids)
            """))
        {
            cmd.Parameters.AddWithValue("r", tx.Revision); cmd.Parameters.AddWithValue("d", observedOn);
            cmd.Parameters.AddWithValue("ids", rows.Select(x => x.Statement).Distinct().ToArray());
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var vk = r.GetString(3);
                var key = vk switch
                {
                    "entity" => "entity:" + Wire.Id(Wire.Entity, r.GetGuid(4)),
                    "text" => "text:" + r.GetString(5),
                    "literal" => "literal:" + Wire.Canon(JsonNode.Parse(r.GetString(6))),
                    _ => vk,
                };
                claims[r.GetGuid(0)] = (r.GetString(1), r.GetString(2), key, !r.IsDBNull(7) && r.GetBoolean(7));
            }
        }
        var next = new Dictionary<Guid, DateOnly>();
        await using (var cmd = tx.Cmd("""
            select s.subject, min(i.observed_on)
              from mem.statement_state(@r) s
              join mem.evidence_effective(@r) e on e.statement = s.id and e.kind = 'source_record'
              join mem.source_record sr on sr.id = e.source_record
              join mem.import i on i.id = sr.import
             where i.scope = @s and i.observed_on > @d and s.subject is not null
             group by s.subject
            """))
        {
            cmd.Parameters.AddWithValue("r", tx.Revision); cmd.Parameters.AddWithValue("s", scope); cmd.Parameters.AddWithValue("d", observedOn);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false)) next[r.GetGuid(0)] = r.GetFieldValue<DateOnly>(1);
        }
        var records = new List<BaselineRecord>();
        foreach (var g in rows.GroupBy(x => x.Entity))
        {
            var ordered = g.OrderBy(x => x.On).ThenBy(x => x.Key, StringComparer.Ordinal).ToList();
            var last = ordered[^1];
            var cl = g.GroupBy(x => x.Statement).Where(x => claims.ContainsKey(x.Key))
                .Select(x => new ClaimRef(Wire.Id(Wire.Statement, x.Key), claims[x.Key].Predicate, claims[x.Key].Scope, claims[x.Key].ValueKey, x.Max(y => y.On), claims[x.Key].Retracted)).ToList();
            if (cl.Count == 0 || cl.All(c => c.RetractedAtD)) continue;
            records.Add(new BaselineRecord(Wire.Id(Wire.Entity, g.Key), ordered.Select(x => x.Key).Distinct().ToList(), last.Sha, last.Original, last.On, cl, next.TryGetValue(g.Key, out var nx) ? nx : null));
        }
        var prev = imports[^1];
        return new ImportBaseline(ids.Select(i => Wire.Id(Wire.Import, i)).ToList(), prev.Complete, prev.On, records);
    });

    public Task<IReadOnlyList<string>> ListEntityIdsAsync(string kind, CancellationToken ct) =>
        MemoryDb.Guard<IReadOnlyList<string>>(async () =>
        {
            await using var tx = await _db.BeginReadAsync(null, ct).ConfigureAwait(false);
            await using var cmd = tx.Cmd("""
                select distinct e.id
                from mem.statement_state(@revision) s
                join mem.entity e on e.id = s.subject_canonical
                where e.kind = @kind and s.subject is not null and s.predicate = 'name'
                  and s.polarity = 'affirmed' and s.review <> 'rejected'
                  and not s.whole_retracted and not coalesce(s.retracted @> @today, false)
                order by e.id
                """);
            cmd.Parameters.AddWithValue("kind", kind);
            cmd.Parameters.AddWithValue("revision", tx.Revision);
            cmd.Parameters.AddWithValue("today", DateOnly.FromDateTime(_clock.NowLocal));
            var entities = new List<string>();
            await using var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
                entities.Add(Wire.Id(Wire.Entity, rows.GetGuid(0)));
            return entities;
        });

    public Task<IReadOnlyDictionary<string, string>> EvidenceRefsAsync(IReadOnlyList<string> evidenceIds, long revision, CancellationToken ct) =>
        MemoryDb.Guard<IReadOnlyDictionary<string, string>>(async () =>
        {
            var ids = new List<Guid>(evidenceIds.Count);
            foreach (var id in evidenceIds)
                if (Wire.TryParse(id, Wire.Evidence, out var guid)) ids.Add(guid);
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            if (ids.Count == 0) return sources;
            await using var tx = await _db.BeginReadAsync(revision, ct).ConfigureAwait(false);
            await using var cmd = tx.Cmd("""
                select e.id, coalesce(d.archive_path, e.ref, sr.path, cs.source ->> 'ref')
                from mem.evidence e
                left join mem.document_revision dr on dr.id = e.document_revision
                left join mem.document d on d.id = dr.document
                left join mem.source_record sr on sr.id = e.source_record
                left join mem.change_set cs on cs.revision = e.change_set and e.kind = 'operator_statement'
                where e.id = any(@ids) and e.change_set <= @revision
                  and coalesce((select st.state from mem.evidence_state st where st.evidence = e.id
                      and st.change_set <= @revision order by st.change_set desc limit 1), 'effective') = 'effective'
                """);
            cmd.Parameters.AddWithValue("ids", ids.ToArray());
            cmd.Parameters.AddWithValue("revision", tx.Revision);
            await using var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
                if (!rows.IsDBNull(1) && rows.GetString(1) is { } source && !string.IsNullOrWhiteSpace(source))
                    sources[Wire.Id(Wire.Evidence, rows.GetGuid(0))] = source;
            return sources;
        });
}
