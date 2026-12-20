using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>
/// The one-off import of the events already in git (contract 9.5): every <c>map/timeline/&lt;YYYY&gt;-&lt;MM&gt;.md</c> is read through
/// <see cref="IRepoFiles"/> with the existing <see cref="TimelineFile"/> parser; each event becomes an <c>event</c> operation keyed
/// <c>legacy_event/ev_...</c>. A person slug maps to the entity registered for it by the dossier import; an unknown slug stays an
/// UNRESOLVED MENTION (the slug as written). A person is never guessed. Re-running is idempotent.
/// </summary>
public sealed class GitEventsImport
{
    public const string Tool = "import.git-events";
    public const string Scope = "git:map/timeline";
    private readonly IMemory _memory;
    private readonly IRepoFiles _repo;
    private readonly IV2Clock _clock;

    public GitEventsImport(IMemory memory, IRepoFiles repo, IV2Clock clock) { _memory = memory; _repo = repo; _clock = clock; }

    public async Task<JsonObject> RunAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var observedText = rq.String("observed_on", singleLine: true, maxLen: 10);
        rq.String("logged_by", singleLine: true, maxLen: 20);
        var loggedAtText = rq.String("logged_at", singleLine: true, maxLen: 16);
        rq.RejectUnknown();
        var logged = _clock.NowLocal;
        if (loggedAtText is not null && !V2Request.TryMinute(loggedAtText, out logged))
            throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));
        var runDate = DateOnly.FromDateTime(logged);
        if (observedText is not null && !ImportJson.TryDate(observedText, out runDate))
            throw V2Exception.BadRequest("invalid_field", "observed_on must be YYYY-MM-DD", V2Exception.Problem("observed_on", "must be YYYY-MM-DD"));
        return await RunAsync(runDate, logged, ct).ConfigureAwait(false);
    }

    public async Task<JsonObject> RunAsync(DateOnly runDate, DateTime logged, CancellationToken ct)
    {
        var entries = await RepoMutator.Guard(() => _repo.ListAsync(TimelineFile.Dir, ct)).ConfigureAwait(false);
        var months = entries.Where(e => !e.IsDirectory && System.Text.RegularExpressions.Regex.IsMatch(e.Name, @"^\d{4}-\d{2}\.md$"))
            .OrderBy(e => e.Path, StringComparer.Ordinal).ToList();

        var ops = new JsonArray();
        var records = new JsonArray();
        var shas = new StringBuilder();
        var events = 0; var participants = 0; var mentions = 0;
        var slugCache = new Dictionary<string, string?>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var m in months)
        {
            var file = await ImportJson.ReadAsync(_repo, m.Path, ct).ConfigureAwait(false);
            if (file is null) continue;
            var fileSha = ImportJson.Sha256Hex(file.Bytes);
            shas.Append(fileSha);
            foreach (var ev in TimelineFile.Parse(Encoding.UTF8.GetString(file.Bytes)))
            {
                if (!seen.Add(ev.Id)) continue;
                var sources = ev.Source.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                records.Add(new JsonObject
                {
                    ["key"] = ev.Id, ["path"] = m.Path,
                    ["original"] = new JsonObject
                    {
                        ["id"] = ev.Id, ["at"] = ev.At, ["kind"] = ev.Kind, ["title"] = ev.Title,
                        ["people"] = V2Json.Strings(ev.People), ["sources"] = V2Json.Strings(sources), ["logged"] = ev.Logged,
                        ["path"] = m.Path, ["sha"] = m.Sha,
                    },
                });

                var parts = new JsonArray();
                foreach (var slug in ev.People.Distinct(StringComparer.Ordinal))
                {
                    if (!slugCache.TryGetValue(slug, out var entity))
                        slugCache[slug] = entity = PersonRefs.HasPersonGrammar(slug) ? await _memory.RefToEntityAsync(slug, ct).ConfigureAwait(false) : null;
                    if (entity is not null) { parts.Add(entity); participants++; }
                    else { parts.Add(new JsonObject { ["text"] = slug }); mentions++; }
                }
                var evidence = new JsonArray(ImportJson.SourceRecordEvidence(ev.Id));
                foreach (var s in sources.Where(s => !s.StartsWith("chat://", StringComparison.Ordinal)).Distinct(StringComparer.Ordinal).Take(9))
                    evidence.Add(new JsonObject { ["kind"] = "reference", ["ref"] = s, ["limitation"] = "unverified pointer, content not established" });

                ops.Add(new JsonObject
                {
                    ["op"] = "event", ["ref"] = "$ev" + events,
                    ["key"] = new JsonObject { ["ns"] = LayerBatches.LegacyEventNs, ["key"] = ev.Id },
                    ["kind"] = ev.Kind,
                    ["occurred"] = new JsonObject { ["at"] = ev.At, ["precision"] = "minute" },
                    ["title"] = ev.Title,
                    ["summary"] = ev.Text,
                    ["participants"] = parts,
                    ["locator"] = new JsonObject { ["sources"] = V2Json.Strings(sources) },
                    ["evidence"] = evidence,
                });
                events++;
            }
        }

        var counts = new JsonObject { ["events"] = events, ["participants"] = participants, ["mentions"] = mentions };
        if (events == 0)
            return new JsonObject { ["status"] = "unchanged", ["revision"] = await _memory.HeadAsync(ct).ConfigureAwait(false), ["counts"] = counts };

        var key = "git-events-" + ImportJson.Date(runDate);
        if (await _memory.TryReplayAsync(key, ct).ConfigureAwait(false) is { } stored)
            return new JsonObject { ["status"] = "unchanged", ["revision"] = stored["revision"]?.GetValue<long>() ?? 0, ["counts"] = counts };
        var baseline = await _memory.BaselineAsync(Scope, runDate, ct).ConfigureAwait(false);
        var import = ImportJson.Envelope("git_events", Scope, ImportJson.Sha256Hex(shas.ToString()), runDate, false, baseline.ImportIds.LastOrDefault(),
            new JsonObject { ["dir"] = TimelineFile.Dir }, records);
        var request = ImportJson.Request(key, "import:" + key, import, ops, logged, Tool);
        var answer = LayerBatches.RequireCommitted(await _memory.RememberAsync(request, new WriteContext("import", Tool, logged), ct).ConfigureAwait(false));
        return new JsonObject
        {
            ["status"] = LayerBatches.Replayed(answer) ? "unchanged" : "committed",
            ["revision"] = LayerBatches.Revision(answer),
            ["counts"] = counts,
        };
    }
}
