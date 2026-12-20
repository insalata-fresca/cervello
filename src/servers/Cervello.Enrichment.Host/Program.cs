using Cervello.Enrichment;
using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Host;
using Cervello.Enrichment.Host.Drain;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Pipeline.Stages;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;
using Microsoft.Extensions.DependencyInjection;

// -----------------------------------------------------------------------------
// Cervello.Enrichment.Host - the deploy-slice HOST for the enrichment engine
// (the binary L2 deploys to cervello-host). It hosts AddCervelloEnrichment and
// runs a BACKGROUND WORKER that DRAINS recordings the M6 Cervello.Watcher has
// driven to `normalized` (the shared SCHEMAS §5 state row), runs the pipeline
// entry (ingest) under the escalate-only gate, and advances the state.
//
// Like the engine + the Watcher (invariant 3 / D8) this binary opens NO NATS
// connection: it references neither Sinapsi.Nats nor any NATS client. The ONLY
// thing that leaves the CT is an opaque health heartbeat; recording data stays
// on-CT (custody).
//
// Escalate-only + map-PR dry-run are the DEFAULTS (EnrichmentConfig:
// CERVELLO_GRADED_AUTO_APPLY=false, CERVELLO_MAP_PR_DRY_RUN=true) - the engine's
// composition root enforces the phase gate; the host flips no auto-apply.
// -----------------------------------------------------------------------------

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
// decision A5: ASP.NET request diagnostics about /v2/ paths (URL, slug, id, query, RequestPath scope) are dropped; every other path logs as before
builder.AddV2RequestLogGuard();

// ── engine + host config (both env-driven, fail-closed) ──────────────────────
var engineCfg = EnrichmentConfig.FromEnvironment();
var hostCfg = HostConfig.FromEnvironment();
builder.Services.AddSingleton(hostCfg);

// ── the enrichment engine's DI composition root (live adapters behind the flag;
//    escalate-only unless CERVELLO_GRADED_AUTO_APPLY=true) ─────────────────────
builder.Services.AddCervelloEnrichment(engineCfg);

// ── the FULL end-to-end pipeline (E-PIPE): every stage + the EnrichmentPipeline
//    orchestrator the drain worker now runs, threading a `normalized` recording all
//    the way to `graph_pr_opened`/escalated. AddCervelloPipeline registers the stages
//    + orchestrator; the three input seams it needs - IAudioSource (the transient
//    recording audio from the CT staging blob), IPriorSource (filename+manifest prior),
//    IRecordingFactSource (derived summary/links/timeline/attention/participants/garbled
//    spans) - are now registered by AddCervelloEnrichment's LIVE branch (L-SEAMS): the
//    StagingBlobAudioSource / ManifestPriorSource / LlmApiRecordingFactSource live
//    adapters. So a live host needs no per-seam wiring here.
//
//    REMAINING L2 WIRING (the one seam L-SEAMS could not close without the live gateway):
//    IExternalBlobFetcher - the drive://gmail:// evidence fetcher CtPinStore needs for
//    pin://-on-cite. Its live adapter calls the gdrive/gmail MCP through the MCP gateway
//    agentgateway (a scoped machine identity), so it is a genuine deploy concern. The L2
//    deploy MUST register it before this host resolves the pipeline; it is deliberately
//    NOT stub-faked (a fake would silently pin garbage). See CompositionCompletenessTests.
builder.Services.AddCervelloPipeline();

// ── the DIALOGUE-INTERACTION backend: the context-pack assembler + map-read + capture/goal
//    services the NEW bridge tools call (cervello_context_pack / _search / _get / _timeline_walk /
//    _capture_fact / _set_goal / _link_evidence). Wired AFTER AddCervelloEnrichment so it can reuse
//    the engine's IOpenPointStore (pack open-points piggyback) + CervelloGraphWriter (goal/evidence
//    review-PR). Live = indexer(:8009) + repo map graph + Pg delta cursor + repo deposit; fake =
//    in-memory (the test harness wires the index/graph fakes). ─────────────────────────────────────
builder.Services.AddCervelloContextPack(engineCfg);

// ── the Cervello v2 backend (contract docs/design/cervello-v2-contracts.md): people / timeline / transcript
//    logic over owner/cervello-map main through the Forgejo contents API (decision A3). Reuses the engine's Forgejo
//    base URL, repo, branch and bearer; no new config key, no Postgres table, no NATS. ─────────────────────
builder.Services.AddCervelloV2(engineCfg);

// ── the Cervello knowledge layer (schema mem, contract cervello-memoria): off unless CERVELLO_MEM_ENABLED=true ──
builder.Services.AddCervelloMemory(engineCfg);

// ── L2 seam: IExternalBlobFetcher - the ONE port AddCervelloEnrichment leaves for the
//    deploy to register (the drive://gmail:// evidence fetcher CtPinStore needs for
//    pin://-on-cite). The RECORDINGS drain path never cites external evidence, so this is
//    never reached when enriching a recording; we register a CLEAR-THROWING adapter so the
//    FULL live graph resolves (host boots, pipeline constructible) WITHOUT silently pinning
//    garbage. The live agentgateway-backed adapter is deferred to the doc/mail ingestion
//    mission; if this ever throws it is the signal to wire it, never to fake it. Live-only:
//    in fake mode the engine wires no CtPinStore, so IExternalBlobFetcher is never resolved.
if (engineCfg.UseLiveAdapters)
    builder.Services.AddSingleton<IExternalBlobFetcher>(new NotConfiguredExternalBlobFetcher());

// ── drain source: the read-only view over the Watcher-written `normalized` rows.
//    Live = the engine host Postgres table; fake = in-memory (offline slice / a host that
//    wires its own). The choice tracks the engine's live-adapter flag so a fake-mode
//    host stays fully offline (no DB), mirroring the composition root's seam. ──────
if (engineCfg.UseLiveAdapters)
    builder.Services.AddSingleton<INormalizedWorkQueue, PgNormalizedWorkQueue>();
else
    builder.Services.AddSingleton<INormalizedWorkQueue, InMemoryNormalizedWorkQueue>();

// ── the drain worker (BackgroundService) ─────────────────────────────────────
builder.Services.AddSingleton<DrainWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DrainWorker>());

// ── V5 voiceprint-rename poller (BackgroundService) ──────────────────────────
//    A dedicated poller (design owner/cervello-map docs/design/voiceprint-naming.md §7 phase V5) - the
//    recordings WatchWorker diffs fileId→md5 and can't see a rename; this diffs fileId→name over the
//    voiceprints/ folder, enrolls the renamed voice, moves it to registry/, and kicks V6. LIVE mode
//    only: VoiceprintRenameResolver resolves fully only once the V5 seams (IVoiceprintRegistryDrive,
//    IEnrollmentConsentStore, IRecentEnrollmentStore, IRecordingRequeue) are live-wired by the live
//    branch - in fake mode IVoiceprintRegistryDrive has no in-engine fake, so the poller runs only live.
if (engineCfg.UseLiveAdapters)
{
    builder.Services.AddSingleton<VoiceprintRenamePollerWorker>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<VoiceprintRenamePollerWorker>());
}

var app = builder.Build();

// ── migrations on startup ────────────────────────────────────────────────────
// Every live Pg adapter owns table(s) that must exist before the worker drains. In live mode
// we ensure EVERY registered ISchemaInitializer - enrichment_ledger (idempotency, §5/§8),
// correction_map (glossary), voiceprints + tombstones + enrollment-audio (attribution), and
// open_points (escalations) - so a fresh the engine host boots clean. (MIGRATE-FIX: the host used to
// ensure ONLY enrichment_ledger, so a fresh the engine host was missing correction_map / voiceprints /
// open_points and the CorrectionStage crashed with `42P01 relation "correction_map" does not
// exist`.) The tables are independent (no cross-adapter FKs), so any order is correct.
//
// Fail-closed: EnsureSchemaAsync retries transient connection failures internally; a hard/
// persistent error propagates out of this await and aborts startup rather than draining against
// a half-migrated DB. (The `watcher_recording` table the drain reads is owned + ensured by the
// Watcher - we never CREATE it here.) In fake mode no ISchemaInitializer is registered (the
// in-memory stores have no schema), so this loop is a no-op.
if (engineCfg.UseLiveAdapters)
{
    var initializers = app.Services.GetServices<ISchemaInitializer>().ToList();
    foreach (var init in initializers)
    {
        await init.EnsureSchemaAsync(CancellationToken.None);
        app.Logger.LogInformation("{Schema} schema ensured on startup", init.SchemaName);
    }
    app.Logger.LogInformation("all {Count} Pg adapter schemas ensured on startup", initializers.Count);
}

// ── opaque health heartbeat (mirror the Watcher). Carries NO recording data -
//    the only thing that leaves the CT (invariant 3). 200 once the worker is up. ──
app.MapGet("/healthz", (DrainWorker w) =>
    w.Ready
        ? Results.Json(new { status = "ok" }, statusCode: 200)
        : Results.Json(new { status = "starting" }, statusCode: 503));

// ── open-points HTTP surface ──────────────────────────────────────────────
//    Token-gated GET /open-points + POST /open-points/{id}/answer, fronting OpenPointsService so
//    the operator's claude.ai app (Surface A via the MCP bridge) can list + answer open-points.
//    LIVE mode only: the service + its write-back seams are wired by AddCervelloEnrichment's live
//    branch; in fake mode OpenPointsService is unresolvable (no graph-writer / enrollment source),
//    so the routes are mapped only when live. The bearer gate fails CLOSED on an empty token.
if (engineCfg.UseLiveAdapters)
    app.MapOpenPoints();

// ── context-pack + map-read + capture/goal HTTP surfaces ──────────────────────────
//    Token-gated (the SAME cervello operator bearer as open-points, via IOpenPointsAuthGate - fail-
//    closed on an empty token). LIVE mode only: the assembler + capture/goal services + their live
//    seams (indexer, repo map graph, graph-writer, delta cursor) are wired by the live branches; in
//    fake mode the graph/index seams are unresolvable (a fake-mode host wires its own), so the routes
//    map only when live. The bridge is the only caller, via the engine host ingress allow.
if (engineCfg.UseLiveAdapters)
{
    app.MapContextPack(engineCfg.PackBudgetDefault);
    app.MapCapture();
}

// ── Cervello v2 HTTP surface (nine /v2/ routes, contract section 6). Token-gated with the SAME cervello
//    bearer gate; LIVE mode only, like the capture/context-pack routes (the live branch wires the Forgejo
//    repository adapter behind them). ───────────────────────────────────────────────────────────────────────
if (engineCfg.UseLiveAdapters)
    app.MapV2();

// ── knowledge-layer import routes (package B; operator/ops, not forwarded). 503 layer_disabled until CERVELLO_MEM_ENABLED. ──
if (engineCfg.UseLiveAdapters)
    app.MapV3Imports();
// ── knowledge layer HTTP surface (/v3/): always mapped, answers 503 layer_disabled itself while CERVELLO_MEM_ENABLED is off ──
app.MapV3();

// ── V4 voiceprint-naming sample-generation trigger (design owner/cervello-map
//    docs/design/voiceprint-naming.md §7 phase V4) ───────────────────────────────────────────────
//    Token-gated (the SAME cervello operator bearer as open-points/context-pack). LIVE mode only:
//    VoiceSampleGenerator resolves fully only once every V4 seam (IAudioSource, IAudioClipCutter,
//    IVoiceSampleUploader, IRecordingAudioRefResolver, IVoiceprintNamingCandidateStore) is live-wired
//    by AddCervelloEnrichment's live branch - in fake mode a fake-mode host would need to supply
//    IAudioSource/IAudioClipCutter/IVoiceSampleUploader itself (no in-engine fakes for those, by the
//    same convention as the diarize/transcribe ports), so the route maps only when live.
if (engineCfg.UseLiveAdapters)
    app.MapVoiceSamples(engineCfg);

// ── registry-pilot enrol trigger (design owner/cervello-map docs/design/voiceprint-naming.md §7 phase V5, §10) ──
//    Token-gated (the SAME cervello operator bearer as open-points/context-pack/voice-samples). LIVE mode
//    only: RegistryClipEnroller resolves fully only once the V5 registry seams (IVoiceprintRegistryClipReader
//    over the gdrive MCP + IDiarizeEmbedClient + IEnrollmentConsentStore + VoiceprintEnrollment) are
//    live-wired by AddCervelloEnrichment's live branch. Seeds the enrolled voiceprints from the operator's
//    named clips already in registry/ - the pilot bootstrap the rename-poller cannot do (those clips have
//    no VoiceprintNamingCandidate row). Bearer gate fails CLOSED on an empty token.
if (engineCfg.UseLiveAdapters)
    app.MapRegistryEnroll();

app.Urls.Add($"http://{hostCfg.HealthHost}:{hostCfg.HealthPort}");
app.Run();

/// <summary>Exposed so the host test project can reference the entry assembly (WebApplicationFactory-free tests).</summary>
public partial class Program;
