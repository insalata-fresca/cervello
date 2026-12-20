using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Cervello.Enrichment.Tests.Rewire;

/// <summary>
/// Package B: the V2 services behind <c>CERVELLO_LAYER_WRITES</c> (contract 9). A <see cref="FakeMemory"/> records every
/// <c>remember</c> batch; the tests compare the exact batch of each rewired tool path. Synthetic data only.
/// </summary>
public sealed class RewireTests
{
    private static JsonElement J(JsonNode n) => JsonDocument.Parse(n.ToJsonString()).RootElement.Clone();

    private sealed class Rig
    {
        public FakeMemory Mem = new();
        public InMemoryRepoFiles Repo = new();
        public V2Env Env;
        public Dictionary<string, string> Entity = new(StringComparer.Ordinal);   // slug -> entity id
        public Rig()
        {
            foreach (var f in Directory.GetFiles(Path.Combine(V2Fixtures.Dir, "people"), "*.md"))
            {
                var stem = Path.GetFileNameWithoutExtension(f);
                var id = Mem.Entity("person", "slug", stem);
                Mem.Name(id, string.Join(' ', stem.Split('-').Select(p => char.ToUpperInvariant(p[0]) + p[1..])));
                Entity[stem] = id;
            }
            Env = new V2Env(Repo, new FixedV2Clock(V2Fixtures.Clock), null, Mem);
        }
        public TranscriptService Transcripts => new(Env);
        public NoteService Notes => new(Env);
        public TimelineService Timeline => new(Env);
        public JsonObject LastBatch => Mem.Batches[^1].Request;
    }

    private static JsonObject Commit(Action<JsonObject>? tweak = null)
    {
        var o = V2Fixtures.Json("commit.request.json").AsObject();
        tweak?.Invoke(o);
        return o;
    }

    // ── the switch ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task With_the_switch_off_nothing_calls_IMemory()
    {
        var mem = new FakeMemory();
        var services = new ServiceCollection();
        services.AddSingleton<IRepoFiles>(V2Fixtures.Store());
        services.AddSingleton<IV2Clock>(new FixedV2Clock(V2Fixtures.Clock));
        services.AddSingleton<IMemory>(mem);
        services.AddCervelloV2(EnrichmentConfig.From(_ => null), _ => null);
        using var sp = services.BuildServiceProvider();
        Assert.Null(sp.GetRequiredService<V2Env>().Memory);

        await sp.GetRequiredService<TranscriptService>().CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        await sp.GetRequiredService<TranscriptService>().OpenAsync(V2Fixtures.Element("open.request.json"), default);
        await sp.GetRequiredService<TimelineService>().EventsAsync("marta-rinaldi", null, null, null, null, null, null, default);
        await sp.GetRequiredService<TimelineService>().LogAsync(J(new JsonObject
        {
            ["kind"] = "note", ["title"] = "A note", ["text"] = "Body.", ["people"] = new JsonArray("marta-rinaldi"),
            ["source"] = "chat://claude/2026-12-02", ["logged_by"] = "claude", ["confirm"] = true,
        }), default);
        Assert.Equal(0, mem.Calls);
        Assert.Empty(mem.Batches);
    }

    [Fact]
    public void The_switch_defaults_off_and_fails_closed_without_the_layer()
    {
        Assert.False(LayerWrites.FromEnvironment(_ => null).Enabled);
        Assert.False(LayerWrites.FromEnvironment(k => k == "CERVELLO_LAYER_WRITES" ? "false" : null).Enabled);
        Assert.Throws<InvalidOperationException>(() => LayerWrites.FromEnvironment(k => k == "CERVELLO_LAYER_WRITES" ? "true" : null));
        Assert.Throws<InvalidOperationException>(() => LayerWrites.FromEnvironment(k => k == "CERVELLO_LAYER_WRITES" ? "maybe" : null));
        Assert.True(LayerWrites.FromEnvironment(k => k is "CERVELLO_LAYER_WRITES" or "CERVELLO_MEM_ENABLED" ? "true" : null).Enabled);
        Assert.Throws<InvalidOperationException>(() =>
            new ServiceCollection().AddCervelloV2(EnrichmentConfig.From(_ => null), k => k == "CERVELLO_LAYER_WRITES" ? "true" : null));
    }

    // ── transcript commit ───────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Transcript_commit_attributed_issues_one_batch_and_keeps_every_old_id()
    {
        var rig = new Rig();
        var req = Commit();
        var response = await rig.Transcripts.CommitAsync(J(req), default);

        var batch = Assert.Single(rig.Mem.Batches);
        var b = batch.Request;
        var attributed = req["attributed_md"]!.GetValue<string>();
        var sha = LayerBatches.Sha256Hex(attributed);
        Assert.Equal("transcript:2026-12-01_0931_marta-paolo:" + sha[..16], b["idempotency_key"]!.GetValue<string>());
        Assert.Equal(new WriteContext("claude", "cervello_transcript_save", V2Fixtures.Clock), batch.Ctx);
        Assert.Equal("claude", b["logged_by"]!.GetValue<string>());
        Assert.Equal("cervello_transcript_save", b["tool"]!.GetValue<string>());
        Assert.True(b["confirm"]!.GetValue<bool>());

        var ops = b["operations"]!.AsArray();
        Assert.Equal(2, ops.Count);                                   // the transcript event and the one decision
        var tr = ops[0]!.AsObject();
        Assert.Equal("event", tr["op"]!.GetValue<string>());
        Assert.Equal("transcript", tr["kind"]!.GetValue<string>());
        Assert.Equal("legacy_event", tr["key"]!["ns"]!.GetValue<string>());
        Assert.Equal("ev_2026-12-01_0931_marta-paolo", tr["key"]!["key"]!.GetValue<string>());
        Assert.Equal("2026-12-01T09:31", tr["occurred"]!["at"]!.GetValue<string>());
        Assert.Equal("minute", tr["occurred"]!["precision"]!.GetValue<string>());
        Assert.Equal("opencloud://cervello/transcripts/2026/2026-12-01_0931_marta-paolo/attributed.md", tr["document"]!["archive_path"]!.GetValue<string>());
        Assert.Equal(sha, tr["document"]!["sha256"]!.GetValue<string>());
        // participants are ENTITY ids, never slugs
        Assert.Equal(new[] { rig.Entity["marta-rinaldi"], rig.Entity["paolo-bianchi"] }, tr["participants"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
        // evidence: the document span on the participants part, and the operator's statement
        var ev = tr["evidence"]!.AsArray();
        Assert.Equal(["document_span", "operator_statement"], ev.Select(e => e!["kind"]!.GetValue<string>()).ToArray());
        Assert.Equal("participants", ev[0]!["locator"]!["part"]!.GetValue<string>());
        Assert.Equal(sha, ev[0]!["document"]!["sha256"]!.GetValue<string>());
        Assert.Equal("2026-12-01", ev[1]!["said_at"]!.GetValue<string>());

        // the decision: key = the id the tool returned before the rewiring, people as entity ids
        var dec = ops[1]!.AsObject();
        Assert.Equal("ev_20261201T0931_593b9625", dec["key"]!["key"]!.GetValue<string>());
        Assert.Equal("decision", dec["kind"]!.GetValue<string>());
        Assert.Equal("Supplier contract signing moved to next Monday", dec["title"]!.GetValue<string>());
        Assert.Equal(2, dec["participants"]!.AsArray().Count);

        // the answer keeps its shape; the ids are the fixture's ids
        var expected = V2Fixtures.Json("commit.response.json");
        Assert.Equal(expected["events"]!.ToJsonString(), response["events"]!.ToJsonString());
        Assert.Equal("committed", response["status"]!.GetValue<string>());
        Assert.Equal("transcripts/2026/2026-12-01_0931_marta-paolo.md", response["wrote"]![0]!["path"]!.GetValue<string>());
        Assert.Equal("layer:change_set/1", response["wrote"]![1]!["path"]!.GetValue<string>());
        Assert.Equal("created", response["wrote"]![1]!["action"]!.GetValue<string>());
        Assert.Null(response["wrote"]![1]!["commit"]);
        Assert.Equal(2, response["wrote"]!.AsArray().Count);          // no timeline path, no people path
        Assert.Equal("slug_deprecated", response["warnings"]![0]!.GetValue<string>());
        // last_seen is computed from the layer, never stored
        Assert.Equal("2026-12-01", response["people"]![0]!["last_seen"]!.GetValue<string>());
        Assert.Equal("marta-rinaldi", response["people"]![0]!["slug"]!.GetValue<string>());
        // git: the index copy only (D4); no timeline file, no people file (D5)
        Assert.Equal(["transcripts/2026/2026-12-01_0931_marta-paolo.md"], rig.Repo.Paths().ToArray());
    }

    [Fact]
    public async Task Transcript_commit_needs_review_issues_the_placeholder_summary()
    {
        var rig = new Rig();
        var req = V2Fixtures.Json("commit.none.request.json").AsObject();
        var response = await rig.Transcripts.CommitAsync(J(req), default);
        var b = rig.LastBatch;
        var ops = b["operations"]!.AsArray();
        Assert.Single(ops);
        Assert.Equal(TranscriptService.PlaceholderNeedsReview, ops[0]!["summary"]!.GetValue<string>());
        Assert.Equal("cervello_inbox_process", b["tool"]!.GetValue<string>());
        Assert.Equal("transcript:2026-12-01_0931_marta-paolo:" + LayerBatches.Sha16(req["attributed_md"]!.GetValue<string>()), b["idempotency_key"]!.GetValue<string>());
        Assert.Equal("committed", response["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Re_attribution_is_a_second_change_set_on_the_same_event_key_and_never_downgrades()
    {
        var rig = new Rig();
        await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.none.request.json"), default);
        await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal(2, rig.Mem.Batches.Count);
        var first = rig.Mem.Batches[0].Request; var second = rig.Mem.Batches[1].Request;
        Assert.NotEqual(first["idempotency_key"]!.GetValue<string>(), second["idempotency_key"]!.GetValue<string>());
        Assert.Equal(first["operations"]![0]!["key"]!.ToJsonString(), second["operations"]![0]!["key"]!.ToJsonString());
        Assert.NotEqual(TranscriptService.PlaceholderNeedsReview, second["operations"]![0]!["summary"]!.GetValue<string>());
        // the participant list of an attribution is complete: a participant the new attribution drops is retracted by the layer
        Assert.True(second["operations"]![0]!["participants_complete"]!.GetValue<bool>());

        // a later needs_review commit finds the attributed copy and keeps it: no new batch
        var kept = await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.none.request.json"), default);
        Assert.Equal(2, rig.Mem.Batches.Count);
        Assert.Equal("attributed", kept["kept"]!.GetValue<string>());
        Assert.Equal("unchanged", kept["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_retry_repeats_the_same_key_and_answers_unchanged()
    {
        var rig = new Rig();
        var first = await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        var again = await rig.Transcripts.CommitAsync(V2Fixtures.Element("commit.request.json"), default);
        Assert.Equal(2, rig.Mem.Batches.Count);
        Assert.Equal(rig.Mem.Batches[0].Request["idempotency_key"]!.GetValue<string>(), rig.Mem.Batches[1].Request["idempotency_key"]!.GetValue<string>());
        Assert.Equal(rig.Mem.Batches[0].Request["operations"]!.ToJsonString(), rig.Mem.Batches[1].Request["operations"]!.ToJsonString());
        Assert.Equal("committed", first["status"]!.GetValue<string>());
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.All(again["events"]!.AsArray(), e => Assert.Equal("unchanged", e!["action"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Unresolved_names_become_mentions_aliases_become_assertions_and_ids_are_accepted()
    {
        var rig = new Rig();
        var marta = rig.Entity["marta-rinaldi"]; var paolo = rig.Entity["paolo-bianchi"];
        var req = Commit(o =>
        {
            var md = o["attributed_md"]!.GetValue<string>()
                .Replace("participants: [marta-rinaldi, paolo-bianchi]", $"participants: [{marta}, {paolo}]", StringComparison.Ordinal)
                .Replace("participants_unresolved: []", "participants_unresolved: [Fred]", StringComparison.Ordinal);
            o["attributed_md"] = md;
            o["participants"] = new JsonArray(marta, paolo);
            o["participants_unresolved"] = new JsonArray("Fred");
            o["aliases"] = new JsonArray(new JsonObject { ["slug"] = "marta-rinaldi", ["alias"] = "Marti" });
            o["events"] = new JsonArray();
        });
        var response = await rig.Transcripts.CommitAsync(J(req), default);
        var ops = rig.LastBatch["operations"]!.AsArray();
        Assert.Equal(2, ops.Count);
        var parts = ops[0]!["participants"]!.AsArray();
        Assert.Equal(marta, parts[0]!.GetValue<string>());
        Assert.Equal("Fred", parts[2]!["text"]!.GetValue<string>());
        var alias = ops[1]!.AsObject();
        Assert.Equal("assert", alias["op"]!.GetValue<string>());
        Assert.Equal(marta, alias["subject"]!.GetValue<string>());
        Assert.Equal("alias", alias["predicate"]!.GetValue<string>());
        Assert.Equal("Marti", alias["value"]!["text"]!.GetValue<string>());
        Assert.Equal("declared", alias["basis"]!.GetValue<string>());
        Assert.Equal("alias confirmed in cervello_transcript_save", alias["evidence"]![0]!["wording"]!.GetValue<string>());
        Assert.Equal("marta-rinaldi", response["people"]![0]!["slug"]!.GetValue<string>());     // the legacy slug when one is registered
        Assert.Equal(["Marti"], response["people"]![0]!["aliases_added"]!.AsArray().Select(a => a!.GetValue<string>()).ToArray());
        Assert.Equal("slug_deprecated", response["warnings"]![0]!.GetValue<string>());           // the alias slug was a slug
    }

    [Fact]
    public async Task A_person_unknown_to_the_layer_is_refused_before_anything_is_written()
    {
        var rig = new Rig();
        var req = Commit(o =>
        {
            o["attributed_md"] = o["attributed_md"]!.GetValue<string>().Replace("[marta-rinaldi, paolo-bianchi]", "[marta-rinaldi, nobody-here]", StringComparison.Ordinal);
            o["participants"] = new JsonArray("marta-rinaldi", "nobody-here");
        });
        var ex = await Assert.ThrowsAsync<V2Exception>(() => rig.Transcripts.CommitAsync(J(req), default));
        Assert.Equal("unknown_person", ex.Code);
        Assert.Empty(rig.Mem.Batches);
        Assert.Empty(rig.Repo.Paths());
    }

    // ── transcript open ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Open_resolves_the_title_hints_through_the_layer()
    {
        var rig = new Rig();
        var marta = rig.Entity["marta-rinaldi"]; var paolo = rig.Entity["paolo-bianchi"];
        rig.Mem.ResolveOverride = req =>
        {
            var texts = req["texts"]!.AsArray().Select(t => t!.GetValue<string>()).ToList();
            JsonObject Res(string t) => t.ToLowerInvariant() switch
            {
                "marta" => Cands(t, "high", marta, "Marta Rinaldi"),
                "paolo" => Cands(t, "medium", paolo, "Paolo Bianchi"),
                _ => new JsonObject { ["text"] = t, ["candidates"] = new JsonArray() },
            };
            return new JsonObject { ["results"] = new JsonArray(texts.Select(t => (JsonNode)Res(t)).ToArray()) };
        };
        var open = await rig.Transcripts.OpenAsync(V2Fixtures.Element("open.request.json"), default);
        var auto = open["participants"]!.AsArray();
        Assert.Single(auto);
        Assert.Equal("marta-rinaldi", auto[0]!["slug"]!.GetValue<string>());
        Assert.Equal("auto", auto[0]!["resolution"]!.GetValue<string>());
        Assert.Equal(0.9, auto[0]!["confidence"]!.GetValue<double>());
        var unresolved = open["unresolved"]!.AsArray();
        Assert.Equal("ambiguous", unresolved[0]!["resolution"]!.GetValue<string>());
        Assert.Equal(0.6, unresolved[0]!["candidates"]![0]!["confidence"]!.GetValue<double>());
        Assert.Equal(0, unresolved[0]!["candidates"]![0]!["tier"]!.GetValue<int>());
        // the call: meeting date = the recording date, no context entities, nothing written
        var sent = rig.Mem.ResolveRequests.First();
        Assert.Equal("2026-12-01", sent["meeting_date"]!.GetValue<string>());
        Assert.Empty(sent["context_entities"]!.AsArray());
        Assert.Empty(rig.Mem.Batches);
    }

    private static JsonObject Cands(string text, string label, string entity, string name) => new()
    {
        ["text"] = text,
        ["candidates"] = new JsonArray(new JsonObject
        {
            ["entity"] = entity, ["label"] = label, ["display_name"] = name, ["signals"] = new JsonObject { ["name_quality"] = 70 },
            ["reasons"] = new JsonArray(new JsonObject { ["signal"] = "name_match", ["detail"] = new JsonObject { ["rule"] = "first_name" } }),
        }),
    };

    // ── notes ───────────────────────────────────────────────────────────────────────────────────

    private static async Task<(JsonObject render, JsonObject commit)> NoteBodies(Rig rig, IReadOnlyList<string> people)
    {
        var ppl = new JsonArray(people.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray());
        var render = await rig.Notes.RenderAsync(J(new JsonObject
        {
            ["title"] = "Piano di lavoro Q1", ["text"] = "Contesto\n\n- punto uno", ["kind"] = "session", ["people"] = ppl.DeepClone(),
            ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude",
        }), default);
        var commit = new JsonObject
        {
            ["note_id"] = render["note_id"]!.GetValue<string>(), ["content"] = render["content"]!.GetValue<string>(), ["title"] = "Piano di lavoro Q1",
            ["kind"] = "session", ["people"] = ppl.DeepClone(), ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude", ["tool"] = "cervello_note_save",
        };
        return (render.AsObject(), commit);
    }

    [Fact]
    public async Task Note_commit_writes_the_index_copy_and_one_event_batch()
    {
        var rig = new Rig();
        var (_, commit) = await NoteBodies(rig, ["stig-keller", "marta-rinaldi"]);
        var response = await rig.Notes.CommitAsync(J(commit), default);
        var id = "2026-12-02_0930_piano-di-lavoro-q1";
        var b = rig.LastBatch;
        var content = commit["content"]!.GetValue<string>();
        Assert.Equal($"note:{id}:{LayerBatches.Sha16(content)}", b["idempotency_key"]!.GetValue<string>());
        var ev = Assert.Single(b["operations"]!.AsArray())!.AsObject();
        Assert.Equal("ev_" + id, ev["key"]!["key"]!.GetValue<string>());
        Assert.Equal("session", ev["kind"]!.GetValue<string>());
        Assert.Equal("opencloud://cervello/notes/2026/" + id + ".md", ev["document"]!["archive_path"]!.GetValue<string>());
        Assert.Equal(LayerBatches.Sha256Hex(content), ev["document"]!["sha256"]!.GetValue<string>());
        Assert.Equal(new[] { rig.Entity["marta-rinaldi"], rig.Entity["stig-keller"] }, ev["participants"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
        Assert.Equal(["document_span", "operator_statement"], ev["evidence"]!.AsArray().Select(e => e!["kind"]!.GetValue<string>()).ToArray());
        Assert.Equal("committed", response["status"]!.GetValue<string>());
        Assert.Equal("ev_" + id, response["event"]!["id"]!.GetValue<string>());
        Assert.Equal("created", response["event"]!["action"]!.GetValue<string>());
        Assert.Equal(["notes/2026/" + id + ".md", "layer:change_set/1"], response["wrote"]!.AsArray().Select(w => w!["path"]!.GetValue<string>()).ToArray());
        Assert.Equal(["notes/2026/" + id + ".md"], rig.Repo.Paths().ToArray());   // no month timeline file

        var again = await rig.Notes.CommitAsync(J(commit), default);              // a retry: same key, unchanged
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(b["idempotency_key"]!.GetValue<string>(), rig.LastBatch["idempotency_key"]!.GetValue<string>());
    }

    // ── timeline ────────────────────────────────────────────────────────────────────────────────

    private static JsonObject Log(Action<JsonObject>? tweak = null)
    {
        var o = new JsonObject
        {
            ["kind"] = "decision", ["title"] = "Move the signing", ["text"] = "Signing moves to next Monday.", ["at"] = "2026-12-01T09:31",
            ["people"] = new JsonArray("marta-rinaldi"), ["source"] = "chat://claude/2026-12-02 rec://abc123", ["logged_by"] = "claude", ["confirm"] = true,
        };
        tweak?.Invoke(o);
        return o;
    }

    [Fact]
    public async Task Timeline_log_issues_one_event_with_chat_and_reference_evidence()
    {
        var rig = new Rig();
        var response = await rig.Timeline.LogAsync(J(Log()), default);
        var expectedId = TimelineFile.HashedEventId("decision", "2026-12-01T09:31", "Move the signing", ["marta-rinaldi"], "chat://claude/2026-12-02 rec://abc123");
        Assert.Equal(expectedId, response["id"]!.GetValue<string>());
        Assert.Equal("layer:event/" + expectedId, response["path"]!.GetValue<string>());
        Assert.Null(response["commit"]);
        Assert.Equal("created", response["status"]!.GetValue<string>());
        Assert.StartsWith("### 2026-12-01T09:31 · decision · Move the signing", response["block"]!.GetValue<string>());

        var b = rig.LastBatch;
        Assert.Equal("chat://claude/2026-12-02", b["source"]!.GetValue<string>());          // change_set.source = the first source ref
        Assert.StartsWith("timeline:" + expectedId + ":", b["idempotency_key"]!.GetValue<string>());
        var ev = Assert.Single(b["operations"]!.AsArray())!.AsObject();
        Assert.Equal(expectedId, ev["key"]!["key"]!.GetValue<string>());
        Assert.Equal("Signing moves to next Monday.", ev["summary"]!.GetValue<string>());
        Assert.Equal(["chat://claude/2026-12-02", "rec://abc123"], ev["locator"]!["sources"]!.AsArray().Select(s => s!.GetValue<string>()).ToArray());
        var evidence = ev["evidence"]!.AsArray();
        Assert.Equal("operator_statement", evidence[0]!["kind"]!.GetValue<string>());
        Assert.Equal("Move the signing", evidence[0]!["wording"]!.GetValue<string>());
        Assert.Equal("2026-12-02", evidence[0]!["said_at"]!.GetValue<string>());
        Assert.Equal("reference", evidence[1]!["kind"]!.GetValue<string>());                 // never a document_span without a revision
        Assert.Equal("rec://abc123", evidence[1]!["ref"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(evidence[1]!["limitation"]!.GetValue<string>()));
        Assert.Equal([rig.Entity["marta-rinaldi"]], ev["participants"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
        Assert.Empty(rig.Repo.Paths());

        var again = await rig.Timeline.LogAsync(J(Log()), default);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(b["idempotency_key"]!.GetValue<string>(), rig.LastBatch["idempotency_key"]!.GetValue<string>());
    }

    [Fact]
    public async Task Timeline_log_preview_calls_nothing_and_an_id_gives_the_same_event_id_as_its_slug()
    {
        var rig = new Rig();
        var preview = await rig.Timeline.LogAsync(J(Log(o => o["confirm"] = false)), default);
        Assert.Equal("preview", preview["status"]!.GetValue<string>());
        Assert.Empty(rig.Mem.Batches);
        var viaSlug = await rig.Timeline.LogAsync(J(Log()), default);
        var viaId = await rig.Timeline.LogAsync(J(Log(o => o["people"] = new JsonArray(rig.Entity["marta-rinaldi"]))), default);
        Assert.Equal(viaSlug["id"]!.GetValue<string>(), viaId["id"]!.GetValue<string>());   // the legacy slug is the stable spelling
        Assert.Null(viaId["warnings"]);
        Assert.Equal("slug_deprecated", viaSlug["warnings"]![0]!.GetValue<string>());
    }

    [Fact]
    public async Task Timeline_log_with_an_unknown_person_is_a_400()
    {
        var rig = new Rig();
        var ex = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.LogAsync(J(Log(o => o["people"] = new JsonArray("nobody-here"))), default));
        Assert.Equal("unknown_person", ex.Code);
        Assert.Empty(rig.Mem.Batches);
    }

    [Fact]
    public async Task Timeline_query_reads_the_layer_with_the_old_output_shape()
    {
        var rig = new Rig();
        await rig.Timeline.LogAsync(J(Log()), default);
        await rig.Timeline.LogAsync(J(Log(o => { o["title"] = "Second"; o["at"] = "2026-12-01T10:00"; o["kind"] = "note"; })), default);
        var q = await rig.Timeline.EventsAsync("marta-rinaldi", "2026-12-01", "2026-12-02", null, null, 1, "asc", default);
        Assert.Equal(1, q["count"]!.GetValue<int>());
        Assert.True(q["truncated"]!.GetValue<bool>());
        Assert.Equal("2026-12-01T00:00", q["window"]!["from"]!.GetValue<string>());
        var e = q["events"]![0]!;
        Assert.Equal("Move the signing", e["title"]!.GetValue<string>());
        Assert.Equal("decision", e["kind"]!.GetValue<string>());
        Assert.Equal("2026-12-01T09:31", e["at"]!.GetValue<string>());
        Assert.Equal(["marta-rinaldi"], e["people"]!.AsArray().Select(p => p!.GetValue<string>()).ToArray());
        Assert.Equal("claude:cervello_timeline_log @ 2026-12-02T09:12", e["logged"]!.GetValue<string>());
        Assert.Equal("Signing moves to next Monday.", e["text"]!.GetValue<string>());
        Assert.StartsWith("ev_20261201T0931_", e["id"]!.GetValue<string>());
        Assert.Equal("chat://claude/2026-12-02 rec://abc123", e["source"]!.GetValue<string>());           // the real source comes back (locator.sources)
        Assert.Equal(["id", "at", "kind", "title", "people", "source", "logged", "text", "about"], ((JsonObject)e).Select(p => p.Key).ToArray());

        var byId = await rig.Timeline.EventsAsync(rig.Entity["marta-rinaldi"], null, null, null, null, null, null, default);
        Assert.Equal(2, byId["count"]!.GetValue<int>());
        var unknown = await Assert.ThrowsAsync<V2Exception>(() => rig.Timeline.EventsAsync("nobody-here", null, null, null, null, null, null, default));
        Assert.Equal("unknown_person", unknown.Code);
        Assert.Equal(404, unknown.Status);
    }
}
