using Cervello.Enrichment.Adapters;
using Cervello.Enrichment.Domain;
using Cervello.Enrichment.Pipeline;
using Cervello.Enrichment.Pipeline.Stages;
using Cervello.Enrichment.Policy;
using Cervello.Enrichment.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sinapsi.AgentJwt;
using Sinapsi.Mcp;

namespace Cervello.Enrichment;

/// <summary>
/// The enrichment engine's DI COMPOSITION ROOT (L1). One entry point,
/// <see cref="AddCervelloEnrichment"/>, wires every port to either its LIVE adapter or its in-memory
/// FAKE - the choice is <see cref="EnrichmentConfig.UseLiveAdapters"/>, a CONFIG FLAG, never a code
/// change (the design mandate: "switching is configuration"). A host (the deploy slice) calls this
/// once; L1 tests call it with a fake-wired config to prove the graph resolves.
///
/// <para><b>Phase gate - escalate-only by default (the E5 gate).</b> The <see cref="DecisionPolicy"/>
/// is registered with <see cref="PolicyPhase.EscalateOnly"/> unless
/// <see cref="EnrichmentConfig.GradedAutoApply"/> is explicitly true. Graded auto-apply stays OFF
/// until the operator's held-out validation passes - flipping it is a config change
/// (<c>CERVELLO_GRADED_AUTO_APPLY=true</c>), never a code change. This is the "batch auto-apply stays
/// dark until validated" decision, enforced at the composition seam.</para>
///
/// <para><b>Secrets are agent-free.</b> In live mode the speaches + forgejo bearer is minted at runtime
/// by <see cref="AgentJwtMinter"/> (JWK provisioned on-CT via the secret store <c>cervello/</c>),
/// while the llm-api <c>/v1/enrich/*</c> routes get the STATIC <see cref="EnrichmentConfig.BrainBearerToken"/>
/// (== llm-api's <c>LLM_BEARER_TOKEN</c>, from the secret store <c>gateway/</c>) - routed
/// by <see cref="Adapters.AudienceRoutingBearerProvider"/>; the Postgres password arrives via
/// <c>CERVELLO_DB_PASSWORD</c> at deploy. NONE ever enters agent context or source. In fake mode a
/// <see cref="StaticBearerProvider"/> supplies a placeholder token (no mint, no network) so the graph
/// resolves offline.</para>
/// </summary>
public static class EnrichmentComposition
{
    /// <summary>
    /// Wire the enrichment engine into <paramref name="services"/> from <paramref name="cfg"/>.
    /// Live adapters when <see cref="EnrichmentConfig.UseLiveAdapters"/>; fakes otherwise. The
    /// escalate-only phase gate is applied unless graded auto-apply is explicitly enabled.
    /// </summary>
    public static IServiceCollection AddCervelloEnrichment(this IServiceCollection services, EnrichmentConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(cfg);

        services.AddSingleton(cfg);

        // ── Policy + phase gate (identical in live + fake mode - it is pure logic) ──────────────
        // The SAME escalate-only-by-default phase gates BOTH the attribution decision policy and the
        // correction grader, so a clean 0.90 match still escalates (first concept: every band →
        // open-point) until CERVELLO_GRADED_AUTO_APPLY=true. Registered once here, shared by the stages.
        var phase = cfg.GradedAutoApply ? PolicyPhase.GradedAutoApply : PolicyPhase.EscalateOnly;
        services.AddSingleton(new DecisionPolicy(DecisionBands.Default, phase));
        services.AddSingleton(new CorrectionGrader(phase));

        // The §10 enrollment allowlist is DATA (who consented), injected - never inferred. Default
        // Empty (nobody enrollable) until the deploy supplies the consented set; overriding is a
        // registration replacement by the host, not a code change here.
        services.AddSingleton(EnrollmentAllowlist.Empty);

        // VoiceprintEnrollment wraps IVoiceprintStore (registered in both live + fake mode) - the ONLY
        // path that writes a centroid. Registered in the SHARED root (was live-only) so the auto-enroll
        // coordinator + open-points service resolve it in every composition.
        services.AddSingleton<VoiceprintEnrollment>();

        // M6 item 2 - the auto-enrollment coordinator. Registered with the SAME phase as the policy, so
        // it is DARK by default (no-op under EscalateOnly) and only writes when the operator flips
        // CERVELLO_GRADED_AUTO_APPLY=true. It resolves VoiceprintEnrollment + the §10 allowlist (both
        // registered here); the pipeline consumes it. A code path that never enables the flag never writes.
        services.AddSingleton(sp => new AutoEnrollmentCoordinator(
            sp.GetRequiredService<VoiceprintEnrollment>(),
            sp.GetRequiredService<EnrollmentAllowlist>(),
            phase,
            sp.GetService<ILogger<AutoEnrollmentCoordinator>>()));

        if (cfg.UseLiveAdapters)
            AddLiveAdapters(services, cfg);
        else
            AddFakeAdapters(services);

        // Voiceprint-naming V1 - the one-shot review clusterer (design owner/cervello-map
        // docs/design/voiceprint-naming.md §7 phase V1). Pure read-only compute over the
        // IRecordingVoiceprintStore + IVoiceprintStore already registered above (either branch);
        // identical in live + fake mode. Never writes; safe to resolve in any composition.
        services.AddSingleton(sp => new Pipeline.VoiceReviewClusterer(
            sp.GetRequiredService<IRecordingVoiceprintStore>(),
            sp.GetRequiredService<IVoiceprintStore>()));

        // Voiceprint-naming V4 - sample generation orchestration (design owner/cervello-map
        // docs/design/voiceprint-naming.md §7 phase V4). IAudioClipCutter (V2, needs IProcessRunner)
        // and IVoiceprintNamingCandidateStore / IRecordingAudioRefResolver / IVoiceSampleUploader
        // (live-vs-fake) are registered by the live/fake branches below; VoiceSampleGenerator itself
        // is identical in both modes, so it is wired once here - resolving it in fake mode requires
        // the fake branch to have registered every seam (it does, below).
        services.AddSingleton<Pipeline.VoiceSampleGenerator>();

        // Voiceprint-naming V6 - the corpus re-attributor (design §7 phase V6). Pure compute over the
        // IRecordingVoiceprintStore corpus + IRecordingRequeue + IRecentEnrollmentStore (all registered
        // live-vs-fake below); identical in both modes. Uses the SAME DecisionBands the attribution
        // policy uses (resolved from the registered DecisionPolicy) so the auto/borderline split matches.
        services.AddSingleton(sp => new Pipeline.CorpusReattributor(
            sp.GetRequiredService<IRecordingVoiceprintStore>(),
            sp.GetRequiredService<IRecordingRequeue>(),
            sp.GetRequiredService<IRecentEnrollmentStore>(),
            sp.GetRequiredService<DecisionPolicy>().Bands,
            sp.GetService<ILogger<Pipeline.CorpusReattributor>>()));

        // Voiceprint-naming V5 - the rename → enroll → move → re-attribute resolver (design §7 phase V5).
        // Reuses VoiceprintEnrollment (the only centroid-write path, registered above) + the §10 consent
        // store + the registry Drive surface + the candidate store (all live-vs-fake below). Identical in
        // both modes; the Host wraps it in a BackgroundService poller.
        services.AddSingleton(sp => new Pipeline.VoiceprintRenameResolver(
            sp.GetRequiredService<IVoiceprintRegistryDrive>(),
            sp.GetRequiredService<IVoiceprintNamingCandidateStore>(),
            sp.GetRequiredService<IEnrollmentConsentStore>(),
            sp.GetRequiredService<VoiceprintEnrollment>(),
            sp.GetRequiredService<IRecentEnrollmentStore>(),
            sp.GetRequiredService<Pipeline.CorpusReattributor>(),
            sp.GetService<IAccessLog>(),
            sp.GetService<ILogger<Pipeline.VoiceprintRenameResolver>>()));

        return services;
    }

    /// <summary>
    /// Wire the FULL end-to-end pipeline: every stage (ingest → transcribe → diarize+embed →
    /// cluster-merge → attribute → correct → enrich+link → apply) + the
    /// <see cref="EnrichmentPipeline"/> orchestrator that threads them (MISSION E-PIPE). This is the
    /// piece the host runs to drive a <c>normalized</c> recording all the way to
    /// <c>graph_pr_opened</c>/escalated. It resolves the ports from <see cref="AddCervelloEnrichment"/>
    /// (which MUST be called first) - including the three orchestration input ports the chain needs
    /// but no single stage owns: <see cref="IAudioSource"/> (the transient audio the two audio stages
    /// consume), <see cref="IPriorSource"/> (the filename+manifest prior), and
    /// <see cref="IRecordingFactSource"/> (the derived summary/links/timeline/attention/participants/
    /// garbled-spans). In LIVE mode <see cref="AddCervelloEnrichment"/> now registers all three live
    /// adapters (L-SEAMS: <see cref="StagingBlobAudioSource"/> / <see cref="ManifestPriorSource"/> /
    /// <see cref="LlmApiRecordingFactSource"/>); in fake mode a test supplies them. Registering the
    /// stages here (not in every host) keeps the composition single-sourced.
    /// </summary>
    public static IServiceCollection AddCervelloPipeline(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Every stage is a thin, dependency-injected unit - its ports are already registered by
        // AddCervelloEnrichment (stores/clients) or by the host/test (audio + fact source + the
        // clients the engine assembly leaves to the caller).
        services.AddSingleton<IngestStage>();

        // BaseTranscribeStage: the Google .txt IS the base (IBaseTranscriptSource). The speaches
        // re-transcription client is an OPTIONAL fallback, wired ONLY when the config enables it
        // (CERVELLO_BASE_RETRANSCRIBE_ENABLED=true) - otherwise the stage never touches speaches for the
        // base. Explicit factory so the optional client + flag are resolved from config.
        services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<EnrichmentConfig>();
            var reTranscribe = cfg.BaseReTranscribeEnabled
                ? sp.GetService<ITranscribeClient>()   // may be unregistered in fake mode → null → disabled
                : null;
            return new BaseTranscribeStage(
                sp.GetRequiredService<IBaseTranscriptSource>(),
                sp.GetRequiredService<ITranscriptStore>(),
                reTranscribe,
                cfg.BaseReTranscribeEnabled,
                sp.GetService<ILogger<BaseTranscribeStage>>());
        });

        services.AddSingleton<DiarizeEmbedStage>();
        services.AddSingleton<ClusterMergeStage>();
        services.AddSingleton<AttributionStage>();

        // CorrectionStage: selective re-ASR is OPTIONAL + graceful-degrade. The IReAsrClient is passed
        // ONLY when CERVELLO_REASR_ENABLED=true; otherwise garbled spans are omitted (left as-is) and
        // the drain never depends on speaches. Explicit factory so the optional client + flag resolve.
        services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<EnrichmentConfig>();
            var reAsr = cfg.ReAsrEnabled ? sp.GetService<IReAsrClient>() : null;
            return new CorrectionStage(
                sp.GetRequiredService<ICorrectionLlm>(),
                sp.GetRequiredService<ICorrectionMapStore>(),
                reAsr,
                sp.GetRequiredService<CorrectionGrader>(),
                cfg.ReAsrEnabled,
                sp.GetService<ILogger<CorrectionStage>>());
        });

        services.AddSingleton<EnrichLinkStage>();
        services.AddSingleton<ApplyStage>();

        services.AddSingleton<EnrichmentPipeline>();
        return services;
    }

    /// <summary>Wire the LIVE adapters (llm-api / speaches / the engine host pgvector / forgejo). Deploy slice / L2.</summary>
    private static void AddLiveAdapters(IServiceCollection services, EnrichmentConfig cfg)
    {
        var timeout = TimeSpan.FromSeconds(cfg.HttpTimeoutSeconds);

        // ── Outbound bearer (audience-routed) ─────────────────────────────────────────────────────
        // llm-api's /v1/enrich/* routes validate by plain string-equality against a STATIC
        // LLM_BEARER_TOKEN - they do NOT accept the minted agent-cervello-enrichment JWT (that
        // audience is wired only to /v1/sessions, whose agent-map excludes this identity). So the
        // llm-api audience presents the static LLM bearer; speaches + forgejo egress keep the minted
        // JWT (the SAME agent-free mint the Watcher uses). Fail CLOSED on an empty LLM bearer - a
        // mis-provisioned deploy never presents an empty token (the enrich routes would 401 anyway).
        if (string.IsNullOrEmpty(cfg.BrainBearerToken))
            throw new InvalidOperationException(
                "CERVELLO_LLM_BEARER_TOKEN is empty but live adapters are enabled: the llm-api " +
                "/v1/enrich/* routes require the static LLM bearer (== llm-api's LLM_BEARER_TOKEN, " +
                "injected agent-free from the secret store gateway/ at deploy). Provide it, or " +
                "run with CERVELLO_USE_LIVE_ADAPTERS=false for the offline slice.");

        // forgejo egress (the searchable-transcript git push AND the map-PR writer) presents a native
        // forgejo ACCESS TOKEN - forgejo's REST API rejects the minted Zitadel JWT with 401 (the
        // failure that kept transcripts out of owner/cervello-map and left recall empty). Fail CLOSED on an
        // empty forgejo token - a mis-provisioned deploy never presents an empty token (the push would
        // 401 anyway).
        if (string.IsNullOrEmpty(cfg.ForgejoRepoToken))
            throw new InvalidOperationException(
                "CERVELLO_FORGE_REPO_TOKEN is empty but live adapters are enabled: the forgejo egress " +
                "(searchable-transcript git push + map-PR writer) requires a native forgejo access token " +
                "(== the secret store cervello/FORGE_REPO_TOKEN, injected agent-free at deploy) \u2014 forgejo's " +
                "REST API rejects the minted Zitadel JWT with 401. Provide it, or run with " +
                "CERVELLO_USE_LIVE_ADAPTERS=false for the offline slice.");

        // The minted-JWT provider (speaches). Kept exactly as before - the Watcher's pattern.
        services.AddSingleton(AgentJwtOptions.FromEnvironment());
        services.AddHttpClient<AgentJwtMinter>();
        services.AddSingleton<AgentJwtBearerProvider>();

        // The audience router: static LLM bearer for "llm-api", static forgejo access token for
        // "forgejo", minted JWT for everything else (speaches).
        services.AddSingleton<IBearerProvider>(sp => new AudienceRoutingBearerProvider(
            new StaticBearerProvider(cfg.BrainBearerToken),
            new StaticBearerProvider(cfg.ForgejoRepoToken),
            sp.GetRequiredService<AgentJwtBearerProvider>()));

        // llm-api typed clients (diarize-embed proxy + correction LLM).
        services.AddHttpClient<IDiarizeEmbedClient, GatewayDiarizeEmbedClient>(c =>
        {
            c.BaseAddress = new Uri(cfg.LlmApiBaseUrl);
            c.Timeout = timeout;
        });
        services.AddHttpClient<ICorrectionLlm, LlmApiCorrectionLlm>(c =>
        {
            c.BaseAddress = new Uri(cfg.LlmApiBaseUrl);
            c.Timeout = timeout;
        });

        // llm-api recording-fact derivation (summary/links/timeline/attention/participants/garbled)
        // - mirrors the correction LLM; every derived fact is evidence-gated at the wire boundary
        // (unsourced → dropped, never invented). The attribution is NOT derived here.
        services.AddHttpClient<IRecordingFactSource, LlmApiRecordingFactSource>(c =>
        {
            c.BaseAddress = new Uri(cfg.LlmApiBaseUrl);
            c.Timeout = timeout;
        });

        // speaches typed clients (base transcribe + selective re-ASR).
        services.AddHttpClient<ITranscribeClient, SpeachesTranscribeClient>(c =>
        {
            c.BaseAddress = new Uri(cfg.SpeachesBaseUrl);
            c.Timeout = timeout;
        });
        services.AddHttpClient<IReAsrClient, SpeachesReAsrClient>(c =>
        {
            c.BaseAddress = new Uri(cfg.SpeachesBaseUrl);
            c.Timeout = timeout;
        });

        // forgejo map-PR writer (dry-run aware - no real PR unless CERVELLO_MAP_PR_DRY_RUN=false).
        services.AddHttpClient<IMapPrWriter, ForgejoMapPrWriter>(c =>
        {
            c.BaseAddress = new Uri(cfg.ForgejoBaseUrl);
            c.Timeout = timeout;
        });

        // the engine host Postgres stores (pgvector voiceprints, correction-map, open-points, ledger).
        services.AddSingleton<IVoiceprintStore, PgVoiceprintStore>();
        services.AddSingleton<ICorrectionMapStore, PgCorrectionMapStore>();
        services.AddSingleton<IOpenPointStore, PgOpenPointStore>();
        services.AddSingleton<IEnrichmentLedger, PgEnrichmentLedger>();
        // The M3 corpus store (design owner/cervello-map docs/design/autonomous-attribution.md §4.1/§5):
        // durably accumulates EVERY recording's per-speaker centroids, distinct from IVoiceprintStore
        // (the confirmed enrolled-person store, unchanged). Raw material for M4's cross-recording
        // resolver.
        services.AddSingleton<IRecordingVoiceprintStore, PgRecordingVoiceprintStore>();

        // Every live Pg store owns table(s) that MUST be created on startup. Register each as an
        // ISchemaInitializer (resolving the SAME singleton - no double-construction) so the host
        // ensures ALL adapter schemas, not just enrichment_ledger. (MIGRATE-FIX: the host used to
        // ensure only the ledger, so correction_map / voiceprints / open_points were never created
        // on a fresh the engine host and the CorrectionStage failed with 42P01.) The tables are independent
        // (no cross-adapter FKs), so any order is correct.
        services.AddSingleton<ISchemaInitializer>(sp => (PgEnrichmentLedger)sp.GetRequiredService<IEnrichmentLedger>());
        services.AddSingleton<ISchemaInitializer>(sp => (PgCorrectionMapStore)sp.GetRequiredService<ICorrectionMapStore>());
        services.AddSingleton<ISchemaInitializer>(sp => (PgVoiceprintStore)sp.GetRequiredService<IVoiceprintStore>());
        services.AddSingleton<ISchemaInitializer>(sp => (PgOpenPointStore)sp.GetRequiredService<IOpenPointStore>());
        services.AddSingleton<ISchemaInitializer>(sp =>
            (PgRecordingVoiceprintStore)sp.GetRequiredService<IRecordingVoiceprintStore>());

        // V4 - voiceprint-naming sample generation. The candidate map is a new the engine host pgvector table
        // (ISchemaInitializer, ensured on startup like every other Pg store); the audio-ref resolver
        // is a second, independent read-only query over the Watcher's own watcher_recording table
        // (creates/owns nothing). The clip cutter needs IProcessRunner (real ffmpeg subprocess); the
        // uploader reuses the SAME GatewayMcpClient + AgentJwtMinter + agent-cervello-watcher identity
        // registered above for speaches/forge egress - just a different tool surface (gdrive, not
        // speaches/forgejo), so no new HttpClient is registered.
        services.AddSingleton<IRecordingAudioRefResolver, PgRecordingAudioRefResolver>();
        services.AddSingleton<IVoiceprintNamingCandidateStore, PgVoiceprintNamingCandidateStore>();
        services.AddSingleton<ISchemaInitializer>(sp =>
            (PgVoiceprintNamingCandidateStore)sp.GetRequiredService<IVoiceprintNamingCandidateStore>());
        services.AddSingleton<IProcessRunner, SubprocessRunner>();
        services.AddSingleton<IAudioClipCutter, FfmpegAudioClipCutter>();
        // A dedicated typed HttpClient<GatewayMcpClient> for the uploader (same construction as the
        // Watcher's own Program.cs registration) - kept separate from the speaches/forge/llm-api
        // clients above since it targets the gdrive tool surface via the gateway, not those base URLs.
        services.AddHttpClient<GatewayMcpClient>(c => c.Timeout = timeout);
        services.AddSingleton<IVoiceSampleUploader, GdriveVoiceSampleUploader>();

        // V5 - rename poller + enroll + move-to-registry (design §7 phase V5). The §10 consent store +
        // the recent-enrollment auto-apply signal are new the engine host Pg tables (ISchemaInitializer, ensured on
        // startup like every other Pg store); the requeue seam writes the shared watcher_recording row
        // (owned by the Watcher - never CREATEd here); the registry Drive surface reuses the SAME
        // GatewayMcpClient + AgentJwtMinter + agent-cervello-watcher identity as the V4 uploader.
        services.AddSingleton<IEnrollmentConsentStore, PgEnrollmentConsentStore>();
        services.AddSingleton<ISchemaInitializer>(sp =>
            (PgEnrollmentConsentStore)sp.GetRequiredService<IEnrollmentConsentStore>());
        services.AddSingleton<IRecentEnrollmentStore, PgRecentEnrollmentStore>();
        services.AddSingleton<ISchemaInitializer>(sp =>
            (PgRecentEnrollmentStore)sp.GetRequiredService<IRecentEnrollmentStore>());
        services.AddSingleton<IRecordingRequeue, PgRecordingRequeue>();
        services.AddSingleton<IVoiceprintRegistryDrive, GdriveVoiceprintRegistry>();

        // Registry-pilot enrol surface (design §7 phase V5, §10): seed the enrolled voiceprints from the
        // operator's named clips already in registry/. Reuses the SAME GatewayMcpClient + AgentJwtMinter +
        // agent-cervello-watcher identity as V4/V5 (list_files + download_file_base64), the LIVE 256-d
        // diarize-embed client, the §10 consent store, and VoiceprintEnrollment (the only centroid-write
        // path). The Host maps a token-gated HTTP trigger over RegistryClipEnroller (live mode only).
        services.AddSingleton<IVoiceprintRegistryClipReader, GdriveVoiceprintRegistryClipReader>();
        services.AddSingleton<RegistryClipEnroller>();

        // CT-side + git-working-tree stores. The repo working tree + pin/log dirs default to the
        // Watcher's custody root; a host overrides via the matching env before calling.
        var repoRoot = Environment.GetEnvironmentVariable("CERVELLO_REPO_WORKTREE")
                       ?? "/var/lib/cervello/repo";
        var pinDir = Environment.GetEnvironmentVariable("CERVELLO_PIN_DIR")
                     ?? "/var/lib/cervello/pins";
        var accessLogPath = Environment.GetEnvironmentVariable("CERVELLO_ACCESS_LOG")
                            ?? "/var/lib/cervello/access.log";

        services.AddSingleton<ITranscriptStore>(_ => new RepoTranscriptStore(repoRoot));
        services.AddSingleton<IBundleStore>(_ => new RepoBundleStore(repoRoot));
        services.AddSingleton<ILinkResolver>(_ => new RepoLinkResolver(repoRoot));
        services.AddSingleton<IAccessLog>(_ => new CtAccessLog(accessLogPath));

        // forgejo searchable-substrate publisher: commits transcripts + bundles + manifest to
        // owner/cervello-map main via the contents REST API (the SAME agent-free bearer egress), so the
        // strictly-git-sourced indexer (:8009) indexes recording content → recall returns it. This is
        // INDEPENDENT of the map-PR dry-run gate (that governs map/ attributions); audio + voiceprints
        // never enter git (LINT R7, enforced in the publisher). Reads from the CT working tree above.
        // A named HttpClient supplies the base address + timeout; the factory injects the working tree.
        services.AddHttpClient(nameof(ForgejoContentsPublisher), c =>
        {
            c.BaseAddress = new Uri(cfg.ForgejoBaseUrl);
            c.Timeout = timeout;
        });
        services.AddSingleton<IGitPublisher>(sp => new ForgejoContentsPublisher(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient(nameof(ForgejoContentsPublisher)),
            sp.GetRequiredService<IBearerProvider>(),
            sp.GetRequiredService<EnrichmentConfig>(),
            repoRoot,
            sp.GetService<ILogger<ForgejoContentsPublisher>>()));

        // ── the three orchestration input seams (L-SEAMS) - live adapters ─────────────────────────
        // IAudioSource: the transient recording audio from the CT staging blob the Watcher writes
        // (content-addressed by audio_sha256). Read-only, never git-side; a missing blob → terminal.
        var audioStagingDir = Environment.GetEnvironmentVariable("CERVELLO_AUDIO_STAGING_DIR")
                              ?? "/var/lib/cervello/staging";
        services.AddSingleton<IAudioSource>(_ => new StagingBlobAudioSource(audioStagingDir));

        // IBaseTranscriptSource: the RATIFIED base - the recording's paired Google .txt transcript
        // read from the SAME CT staging blob store (content-addressed by the .txt's sha, carried on
        // RecordingRef.GoogleTxtSha256). Absent/unreadable → null (graceful degrade), never a throw.
        services.AddSingleton<IBaseTranscriptSource>(sp =>
            new StagingBlobTranscriptSource(audioStagingDir, sp.GetService<ILogger<StagingBlobTranscriptSource>>()));

        // IPriorSource: deterministic filename + manifest-participants prior, grounded against
        // map/people/<slug>.md (never invents a person). No network, no LLM.
        services.AddSingleton<IPriorSource>(_ => new ManifestPriorSource(repoRoot));

        // IParticipantHintSource (enroll-based attribution): the ordered filename participant hint,
        // grounded against map/people/<slug>.md. Used by AttributionStage for an unambiguous 1:1
        // voice→participant assignment (+ an enroll proposal) when there is no enrolled match. A HINT
        // only - never fabricates a name; the enroll write stays behind the escalate-only gate (M6).
        services.AddSingleton<IParticipantHintSource>(_ => new FilenameParticipantHintSource(repoRoot));

        // (IRecordingFactSource is the typed llm-api HttpClient registered above.)

        // Pin store: the on-CT blob write + sha are live; the external fetch is the ONE remaining L2
        // seam (a deploy registers the live IExternalBlobFetcher over the MCP gateway). NOT
        // registered here or stub-faked (a fake would silently pin garbage) - so a full-live graph
        // resolves only once the deploy supplies it. This is the sole missing port the L-SEAMS
        // composition-completeness gate surfaces by name (CompositionCompletenessTests).
        services.AddSingleton<IPinStore>(sp =>
            new CtPinStore(sp.GetRequiredService<IExternalBlobFetcher>(), pinDir));

        // Enrollment-source provider (transient diarized centroids, CT-side).
        services.AddSingleton<DiarizedCentroidEnrollmentSourceProvider>();
        services.AddSingleton<IEnrollmentSourceProvider>(sp =>
            sp.GetRequiredService<DiarizedCentroidEnrollmentSourceProvider>());

        // Open-points auth gate (bearer-gated private-plane surface).
        AddAuthGate(services, cfg);

        // The graph-writer composes the map review-PR from applied facts + self-lints before OpenPr.
        services.AddSingleton<CervelloGraphWriter>();

        // ── open-points MCP service ───────────────────────────────────────────
        // The engine behind cervello_open_points_list / _answer (the operator's ONLY enrichment UI,
        // Claude web/mobile via the bridge, Surface A). Constructed here for the LIVE host: every
        // ctor dep - auth gate (273), IOpenPointStore (212), IAccessLog (238), CervelloGraphWriter
        // (276), ICorrectionMapStore (211), VoiceprintEnrollment (below), EnrollmentAllowlist (61),
        // IEnrollmentSourceProvider (269) - is a live registration. VoiceprintEnrollment wraps the
        // live IVoiceprintStore (210); it was previously only test-constructed. The service opens no
        // NATS/HTTP itself - the engine host host maps a token-gated HTTP surface over it (Host/Program.cs);
        // the bearer gate FAILS CLOSED on an empty token (a mis-provisioned deploy exposes nothing).
        // (VoiceprintEnrollment is now registered in the shared AddCervelloEnrichment root.)
        services.AddSingleton<OpenPointsService>();
    }

    /// <summary>Wire the in-memory FAKES (offline slice / L1 tests). Deterministic, no network, no DB.</summary>
    private static void AddFakeAdapters(IServiceCollection services)
    {
        services.AddSingleton<IBearerProvider>(new StaticBearerProvider("fake-bearer"));

        // NOTE: the diarize-embed / transcribe / re-ASR / correction-LLM / map-PR ports have NO
        // in-engine fake (their fakes live in the TEST project, by design). In fake mode a host that
        // needs those wired supplies them; the DI root registers only the fakes that ship in the
        // engine assembly (the stores + CT-side seams), so a fake-mode graph resolves the storage
        // tier offline. This keeps the engine free of test doubles while proving the wiring.
        // §10 consent store first (fake) so the in-memory voiceprint store can UNION it into its gate.
        services.AddSingleton<IEnrollmentConsentStore, InMemoryEnrollmentConsentStore>();
        services.AddSingleton<IVoiceprintStore>(sp =>
            new InMemoryVoiceprintStore(
                sp.GetRequiredService<EnrollmentAllowlist>(),
                sp.GetRequiredService<IEnrollmentConsentStore>()));
        services.AddSingleton<ICorrectionMapStore, InMemoryCorrectionMapStore>();
        services.AddSingleton<IOpenPointStore, InMemoryOpenPointStore>();
        services.AddSingleton<IEnrichmentLedger, InMemoryEnrichmentLedger>();
        services.AddSingleton<IBundleStore, InMemoryBundleStore>();
        services.AddSingleton<IRecordingVoiceprintStore, InMemoryRecordingVoiceprintStore>();

        // V4 - voiceprint-naming sample generation (offline slice). IAudioSource / IAudioClipCutter
        // have no in-engine fake (same convention as the diarize/transcribe ports - their test doubles
        // live in the test project); a fake-mode host that needs VoiceSampleGenerator supplies them,
        // mirroring HostCompositionTests' StubAudioSource pattern.
        services.AddSingleton<IRecordingAudioRefResolver, InMemoryRecordingAudioRefResolver>();
        services.AddSingleton<IVoiceprintNamingCandidateStore, InMemoryVoiceprintNamingCandidateStore>();

        // V5/V6 - the rename resolver + re-attributor seams (offline slice). IVoiceprintRegistryDrive
        // has no in-engine fake (like the audio/upload ports - its test double lives in the test
        // project); a fake-mode host that needs VoiceprintRenameResolver supplies it.
        services.AddSingleton<IRecentEnrollmentStore, InMemoryRecentEnrollmentStore>();
        services.AddSingleton<IRecordingRequeue, InMemoryRecordingRequeue>();

        // No live git egress in fake mode: the searchable-substrate publisher is a no-op (the offline
        // slice writes artifacts to the in-memory stores; nothing is pushed to owner/cervello-map).
        services.AddSingleton<IGitPublisher, NoOpGitPublisher>();

        AddAuthGate(services, EnrichmentConfig.From(_ => null) with { OpenPointsAuthEnabled = true });
    }

    private static void AddAuthGate(IServiceCollection services, EnrichmentConfig cfg)
    {
        // The open-points bearer gate. In prod the token is the operator's cervello bearer, read
        // agent-free from the environment at runtime. The gate FAILS CLOSED on an empty expected
        // token (a mis-provisioned deploy never exposes the tools open) - so we pass null when auth
        // is disabled only for a test that wires its own gate. Never a hard-coded prod token here.
        _ = cfg; // auth-enabled posture is carried by whether CERVELLO_OPEN_POINTS_TOKEN is set
        var token = Environment.GetEnvironmentVariable("CERVELLO_OPEN_POINTS_TOKEN");
        services.AddSingleton<IOpenPointsAuthGate>(new TokenOpenPointsAuthGate(token));
    }
}

/// <summary>
/// A static <see cref="IBearerProvider"/> for the offline slice + tests: returns a fixed placeholder
/// token, no mint, no network. NEVER used in live mode (the live provider mints via AgentJwt).
/// </summary>
public sealed class StaticBearerProvider(string token) : IBearerProvider
{
    private readonly string _token = string.IsNullOrEmpty(token)
        ? throw new ArgumentException("token must be non-empty", nameof(token))
        : token;

    public Task<string> GetBearerAsync(string audience, CancellationToken ct = default) => Task.FromResult(_token);
}
