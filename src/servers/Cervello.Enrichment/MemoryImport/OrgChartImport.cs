using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>
/// <c>POST /v3/import/org-chart</c> (contract 7.1, 10.1, 10.2): the converted org chart is read from <c>repo_path</c> of the data repo through
/// <see cref="IRepoFiles"/>, one <c>remember</c> change-set per chart is built by <see cref="OrgChartPlanner"/> and submitted through
/// <see cref="IMemory"/>. Nothing here logs or returns a name, a title or a value: counts, ids and codes only.
/// </summary>
public sealed class OrgChartImport
{
    public const string Tool = "import.org-chart";
    private readonly IMemory _memory;
    private readonly IRepoFiles _repo;
    private readonly IV2Clock _clock;

    public OrgChartImport(IMemory memory, IRepoFiles repo, IV2Clock clock) { _memory = memory; _repo = repo; _clock = clock; }

    public async Task<JsonObject> RunAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var importKey = rq.String("import_key", required: true, singleLine: true, maxLen: 150)!;
        var dryRun = rq.Bool("dry_run");
        var repoPath = rq.String("repo_path", required: true, singleLine: true, maxLen: 300)!;
        var expected = rq.String("expected_sha256", singleLine: true, maxLen: 64);
        var observedEl = rq.Raw("observed_on");
        var complete = rq.Strings("complete_scopes", 50, 1, 100) ?? [];
        var operatorEl = rq.Raw("operator");
        rq.String("logged_by", singleLine: true, maxLen: 20);       // accepted for the fixtures; the layer is always written as `import`
        var loggedAtText = rq.String("logged_at", singleLine: true, maxLen: 16);
        rq.RejectUnknown();

        if (importKey.Length < 3) throw V2Exception.BadRequest("invalid_field", "import_key is too short", V2Exception.Problem("import_key", "at least 3 characters"));
        if (repoPath.StartsWith('/') || repoPath.Contains("..", StringComparison.Ordinal))
            throw V2Exception.BadRequest("invalid_field", "repo_path is not a repository path", V2Exception.Problem("repo_path", "must be a relative repository path"));
        if (expected is not null && (expected.Length != 64 || !expected.All(char.IsAsciiHexDigitLower)))
            throw V2Exception.BadRequest("invalid_field", "expected_sha256 must be 64 lower-case hex characters", V2Exception.Problem("expected_sha256", "64 lower-case hex characters"));
        var logged = _clock.NowLocal;
        if (loggedAtText is not null && !V2Request.TryMinute(loggedAtText, out logged))
            throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));

        var observedOverride = new Dictionary<string, DateOnly>(StringComparer.Ordinal);
        if (observedEl is { } oe)
        {
            if (oe.ValueKind != JsonValueKind.Object) throw V2Exception.BadRequest("invalid_field", "observed_on must be an object", V2Exception.Problem("observed_on", "must be an object of chart id to date"));
            foreach (var p in oe.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.String || !ImportJson.TryDate(p.Value.GetString(), out var d))
                    throw V2Exception.BadRequest("invalid_field", "observed_on holds an invalid date", V2Exception.Problem("observed_on." + p.Name, "must be YYYY-MM-DD"));
                observedOverride[p.Name] = d;
            }
        }
        (string Chart, string Name, string UnitTitle)? op = null;
        if (operatorEl is { } opEl)
        {
            string? Field(string k) => opEl.ValueKind == JsonValueKind.Object && opEl.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var c = Field("chart"); var n = Field("name"); var u = Field("unit_title");
            if (c is null || n is null || u is null)
                throw V2Exception.BadRequest("invalid_field", "operator needs chart, name and unit_title", V2Exception.Problem("operator", "needs chart, name and unit_title"));
            op = (c, n, u);
        }

        var file = await ImportJson.ReadAsync(_repo, repoPath, ct).ConfigureAwait(false)
                   ?? throw V2Exception.NotFound("not_found", "no file at repo_path");
        var sha = ImportJson.Sha256Hex(file.Bytes);
        if (expected is not null && expected != sha)
            throw V2Exception.BadRequest("sha_mismatch", "the file differs from expected_sha256", V2Exception.Problem("expected_sha256", "does not match the file"));

        JsonNode? root;
        try { root = JsonNode.Parse(file.Bytes); }
        catch (JsonException) { throw OrgChartPlanner.Bad("$", "not valid JSON"); }
        if (root is not JsonObject rootObj || rootObj["charts"] is not JsonArray charts || charts.Count == 0)
            throw OrgChartPlanner.Bad("charts", "must be a non-empty array");

        // validate everything before anything is written
        var chartIds = new HashSet<string>(StringComparer.Ordinal);
        var observed = new List<DateOnly>();
        for (var i = 0; i < charts.Count; i++)
        {
            if (charts[i] is not JsonObject ch || ch["id"] is not JsonValue idv || !idv.TryGetValue<string>(out var cid) || cid.Length == 0 || cid.Contains('|', StringComparison.Ordinal))
                throw OrgChartPlanner.Bad($"charts[{i}].id", "must be a plain string");
            if (!chartIds.Add(cid)) throw OrgChartPlanner.Bad($"charts[{i}].id", "duplicate chart id");
            OrgChartPlanner.Flatten(ch, i);
            if (observedOverride.TryGetValue(cid, out var od)) observed.Add(od);
            else
            {
                var lm = ch["source"]?["last_modified"] is JsonValue lv && lv.TryGetValue<string>(out var ls) && ls.Length >= 10 ? ls[..10] : null;
                if (!ImportJson.TryDate(lm, out var d)) throw OrgChartPlanner.Bad($"charts[{i}].source.last_modified", "needs a date or an observed_on entry");
                observed.Add(d);
            }
        }
        string? operatorChart = null; string? operatorKey = null;
        if (op is { } o)
        {
            var idx = Enumerable.Range(0, charts.Count).FirstOrDefault(i => charts[i]!["id"]!.GetValue<string>() == o.Chart, -1);
            if (idx < 0) throw V2Exception.BadRequest("operator_not_found", "the operator row was not found", V2Exception.Problem("operator.chart", "no such chart"));
            var (matches, key) = OrgChartPlanner.FindOperatorRow((JsonObject)charts[idx]!, idx, o.Name, o.UnitTitle);
            if (matches == 0) throw V2Exception.BadRequest("operator_not_found", "the operator row was not found", V2Exception.Problem("operator", "no member row matches"));
            if (matches > 1) throw V2Exception.BadRequest("operator_ambiguous", "more than one row matches the operator", V2Exception.Problem("operator", "more than one member row matches"));
            operatorChart = o.Chart; operatorKey = key;
        }

        var completeIds = complete.Select(s => s.StartsWith("chart:", StringComparison.Ordinal) ? s[6..] : s).ToHashSet(StringComparer.Ordinal);
        var imports = new JsonArray();
        var people = 0; var unitsNew = 0; var links = 0; var anyCommitted = false; long revision = 0; string? operatorEntity = null;

        for (var i = 0; i < charts.Count; i++)
        {
            var chart = (JsonObject)charts[i]!;
            var chartId = chart["id"]!.GetValue<string>();
            var scope = "chart:" + chartId;
            var d = observed[i];
            JsonObject? answer = null;
            var replayed = false;
            ChartPlan plan;
            var key = importKey + ":" + chartId;
            if (await _memory.TryReplayAsync(key, ct).ConfigureAwait(false) is { } stored)
            {
                // the same import key was committed before: its stored answer stands (nothing is re-planned)
                answer = stored; replayed = true;
                plan = new ChartPlan { Scope = scope, ObservedOn = d, Complete = completeIds.Contains(chartId) };
                revision = stored["revision"]?.GetValue<long>() ?? revision;
            }
            else
            {
                var baseline = await WithDerivedClaimsAsync(await _memory.BaselineAsync(scope, d, ct).ConfigureAwait(false), scope, ct).ConfigureAwait(false);
                var (_, flat) = OrgChartPlanner.Flatten(chart, i);
                var names = await NameIndex.FindAsync(_memory, flat.Select(r => r.Row["name"]!.GetValue<string>()), "person", ct).ConfigureAwait(false);
                plan = new OrgChartPlanner(chart, i, d, completeIds.Contains(chartId), baseline, names,
                    operatorChart == chartId ? operatorKey : null, sha, repoPath, importKey, logged).Plan();
                if (plan.Request["operations"] is JsonArray ops && ops.Count > 0)
                {
                    if (dryRun) plan.Request["confirm"] = false;
                    answer = await _memory.RememberAsync(plan.Request, new WriteContext("import", Tool, logged), ct).ConfigureAwait(false);
                    if (!dryRun) LayerBatches.RequireCommitted(answer);
                    replayed = answer["replayed"]?.GetValue<bool>() == true;
                    revision = answer["revision"]?.GetValue<long>() ?? revision;
                }
            }
            if (!dryRun && !replayed) anyCommitted = true;

            string? importId = answer?["import"]?.GetValue<string>();
            if (!replayed)
            {
                people += plan.NewPersons; unitsNew += plan.NewUnits; links += plan.CandidateLinks;
                if (plan.OperatorRowKey is not null)
                    operatorEntity = plan.OperatorEntityId ?? EntityOfNewRow(answer, plan);
            }
            imports.Add(new JsonObject
            {
                ["scope"] = scope, ["import"] = importId, ["observed_on"] = ImportJson.Date(d), ["complete"] = plan.Complete,
                ["source_diff"] = replayed
                    ? Diff(0, 0, 0, 0, 0)
                    : Diff(plan.Added, plan.Removed, plan.Changed, plan.Unchanged, plan.Ambiguous),
                ["resolved_diff"] = new JsonObject
                {
                    ["statements_added"] = replayed ? 0 : plan.StatementsAdded, ["evidence_added"] = replayed ? 0 : plan.EvidenceAdded,
                    ["retractions_added"] = replayed ? 0 : plan.RetractionsAdded, ["candidate_links_added"] = replayed ? 0 : plan.CandidateLinks,
                },
            });
        }

        return new JsonObject
        {
            ["status"] = dryRun ? "dry_run" : anyCommitted ? "committed" : "unchanged",
            ["revision"] = revision,
            ["imports"] = imports,
            ["entities"] = new JsonObject { ["person"] = people, ["org_unit"] = unitsNew },
            ["operator"] = operatorEntity,
            ["candidate_links"] = links,
        };
    }

    /// <summary>
    /// <see cref="IMemory.BaselineAsync"/> lists the claims that a source record is evidence for; the derived report lines (rules R1, R2)
    /// rest on an inference and are not among them. Their statement ids are read with <see cref="IMemory.RecallAsync"/> so a changed or
    /// vanished line can be retracted.
    /// </summary>
    private async Task<ImportBaseline> WithDerivedClaimsAsync(ImportBaseline baseline, string scope, CancellationToken ct)
    {
        var persons = baseline.Records.Where(r => r.RecordKeys.Count > 0 && r.RecordKeys[^1].Split('|').Length >= 4
                                                  && !r.Claims.Any(c => c.Predicate == "reports_to" && c.Scope == scope)).ToList();
        if (persons.Count == 0) return baseline;
        var extra = new Dictionary<string, List<ClaimRef>>(StringComparer.Ordinal);
        for (var at = 0; at < persons.Count; at += 10)
        {
            var chunk = persons.Skip(at).Take(10).ToList();
            var answer = await _memory.RecallAsync(new JsonObject
            {
                ["entities"] = V2Json.Strings(chunk.Select(c => c.EntityId)), ["predicates"] = new JsonArray("reports_to"), ["depth"] = 0,
            }, ct).ConfigureAwait(false);
            foreach (var ent in (answer["entities"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var id = ent["entity"]?.GetValue<string>();
                var rec = chunk.FirstOrDefault(c => c.EntityId == id);
                if (id is null || rec is null) continue;
                foreach (var st in (ent["statements"]?["reports_to"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (st["qualifiers"]?["scope"]?.GetValue<string>() != scope || st["retracted"] is not null || st["id"]?.GetValue<string>() is not { } sid) continue;
                    var boss = st["value"]?["entity"]?.GetValue<string>();
                    if (boss is null) continue;
                    if (!extra.TryGetValue(id, out var l)) extra[id] = l = [];
                    l.Add(new ClaimRef(sid, "reports_to", scope, "entity:" + boss, rec.LastObservedOn, false));
                }
            }
        }
        return baseline with { Records = baseline.Records.Select(r => extra.TryGetValue(r.EntityId, out var l) ? r with { Claims = r.Claims.Concat(l).ToList() } : r).ToList() };
    }

    private static JsonObject Diff(int added, int removed, int changed, int unchanged, int ambiguous) => new()
    {
        ["added"] = added, ["removed"] = removed, ["changed"] = changed, ["unchanged"] = unchanged, ["ambiguous"] = ambiguous,
    };

    /// <summary>The id the layer minted for the operator's row: the entities listed by the first operation that named it.</summary>
    private static string? EntityOfNewRow(JsonObject? answer, ChartPlan plan)
    {
        if (answer is null || plan.OperatorRowKey is null || !plan.NewRowFirstOp.TryGetValue(plan.OperatorRowKey, out var at)) return null;
        var results = answer["results"] as JsonArray;
        return results is not null && at < results.Count && results[at]?["entities"] is JsonArray { Count: > 0 } e ? e[0]?.GetValue<string>() : null;
    }
}
