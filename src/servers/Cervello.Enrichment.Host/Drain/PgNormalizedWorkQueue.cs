using Cervello.Enrichment.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Cervello.Enrichment.Host.Drain;

/// <summary>
/// Live the engine host Postgres drain source (<see cref="INormalizedWorkQueue"/>). It reads the
/// <c>watcher_recording</c> table the M6 <c>Cervello.Watcher</c> already writes, filtered to
/// <c>state = 'normalized'</c> (SCHEMAS §5 wire name) - a READ-ONLY, ADDITIVE view that needs NO
/// watcher-side change (the Watcher already persists the <c>normalized</c> signal this drains).
/// <see cref="AdvanceStateAsync"/> is the ONE write this host makes to the shared row: an
/// <c>UPDATE … WHERE recording_key = @k</c> advancing the row's <c>state</c> to the §5 wire name of
/// the engine's post-drain state. The two components therefore SHARE the row (E4 enum reconciliation).
///
/// <para><b>Format / language.</b> The Watcher's row does not persist audio format or language, so
/// the drain adapter supplies them from config: <see cref="_language"/> (the engine's
/// <c>CERVELLO_TRANSCRIBE_LANGUAGE</c>) and a neutral <c>_format</c> default. The audio bytes stay in
/// the CT staging blob store and are fetched transiently by a stage - never carried here (custody).</para>
///
/// <para><b>L2 verification deferred</b> (like <c>PgEnrichmentLedger</c> / the Watcher's
/// <c>PostgresStateStore</c>): this compiles + is DI-registered, its SQL is asserted by review + the
/// opt-in offline integration test, and its LIVE behaviour is an L2 (on-CT) step - out of E-HOST
/// scope. The drain-loop discipline is proven against <see cref="InMemoryNormalizedWorkQueue"/>.</para>
/// </summary>
public sealed class PgNormalizedWorkQueue : INormalizedWorkQueue
{
    // The row shape is owned by Cervello.Watcher.State.PostgresStateStore; we only READ it (+ the one
    // state UPDATE). We do NOT CREATE it - the Watcher's EnsureSchemaAsync is its authoritative owner.
    //
    // The Google .txt (the RATIFIED base) is staged on-CT keyed by its OWN content sha; the recording
    // row carries only txt_drive_id. We LEFT JOIN the Watcher's download ledger on that Drive fileId
    // (kind='transcript') to resolve the staged .txt content sha, which the base source reads. LEFT
    // JOIN so a recording with no Google .txt (txt_drive_id NULL, or not yet staged) still leases -
    // it simply has no google_txt_sha and the base source degrades gracefully. Both tables are the
    // Watcher's; this is a READ-ONLY, additive view (no watcher-side change).
    // The Watcher persists the state as the SCHEMAS §5 wire name `normalized` (PipelineState.ToWire,
    // E4). A PRE-E4 Watcher build persisted the PascalCase Enum.ToString() form `Normalized` instead -
    // and Postgres string equality is CASE-SENSITIVE, so `WHERE state = 'normalized'` silently skips
    // those legacy rows forever (incident 2026-07-08: 3 real recordings stuck at `Normalized` while the
    // drain leased 0, masked by the synthetic verify inserting the lowercase form). The drain MUST be
    // as TOLERANT of the legacy form as the Watcher's own PipelineStateWire.Parse is, so a stale image
    // can never strand the backlog. We match BOTH the §5 wire name and the legacy PascalCase.
    // internal (not private) so the host test can pin the write↔read state contract against the
    // Watcher's PipelineState.ToWire() without a live DB - the seam a fake previously hid behind.
    // The Google .txt content sha (the ratified base) is resolved two ways, COALESCEd:
    //   1. the watcher_recording.transcript_sha256 column the Watcher now persists directly
    //      (MIXED-cases: authoritative, present for both + transcript-only recordings); OR
    //   2. (legacy fallback) the LEFT JOIN to the watcher_download ledger on txt_drive_id - for rows
    //      written by a PRE-MIXED Watcher build that has no transcript_sha256 populated.
    // For a TRANSCRIPT-ONLY recording r.audio_sha256 is '' (empty) and the google sha is present, so
    // the drain constructs a transcript-only RecordingRef keyed rec:<id>:txt:<google_sha>. For an
    // AUDIO-ONLY recording the google sha is NULL and audio_sha256 is set → an audio-only ref.
    internal const string LeaseSql = """
        SELECT r.recording_id, r.audio_sha256,
               COALESCE(r.transcript_sha256, d.sha256) AS google_txt_sha
        FROM watcher_recording r
        LEFT JOIN watcher_download d
          ON d.file_id = r.txt_drive_id AND d.kind = 'transcript'
        WHERE r.state IN ('normalized', 'Normalized')
        ORDER BY r.ready_at ASC
        LIMIT @max
        """;

    private const string AdvanceSql = """
        UPDATE watcher_recording
        SET state = @state
        WHERE recording_key = @key
        """;

    private readonly string _connString;
    private readonly string _language;
    private readonly string _format;
    private readonly ILogger _log;

    public PgNormalizedWorkQueue(EnrichmentConfig cfg, ILogger<PgNormalizedWorkQueue>? log = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        _connString = cfg.PostgresDsn;
        _language = cfg.TranscribeLanguage;
        _format = "m4a"; // the Watcher pairs audio/mp4 (.m4a) recordings; the stage re-probes the blob.
        _log = log ?? NullLogger<PgNormalizedWorkQueue>.Instance;
    }

    private async ValueTask<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = new NpgsqlConnection(_connString);
        await c.OpenAsync(ct).ConfigureAwait(false);
        return c;
    }

    public async Task<IReadOnlyList<RecordingRef>> LeaseNormalizedAsync(int max, CancellationToken ct = default)
    {
        if (max <= 0) throw new ArgumentOutOfRangeException(nameof(max), "max must be positive");

        var batch = new List<RecordingRef>();
        await using var c = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(LeaseSql, c);
        cmd.Parameters.AddWithValue("max", max);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var id = r.GetString(0);
            // audio_sha256 is '' for a transcript-only recording (NOT NULL column, empty string).
            var sha = r.IsDBNull(1) ? "" : r.GetString(1);
            // The staged Google .txt content sha (the ratified base), or null when the recording has
            // no paired Google transcript / it is not (yet) staged - the base source degrades gracefully.
            var googleTxtSha = r.IsDBNull(2) ? null : r.GetString(2);

            // A row with NEITHER an audio sha NOR a google .txt sha is not enrichable (should never
            // happen - the Watcher guarantees at least one side). Skip it rather than abort the batch.
            if (string.IsNullOrWhiteSpace(sha) && string.IsNullOrWhiteSpace(googleTxtSha))
            {
                _log.LogWarning("drain skip {Id}: neither audio_sha256 nor a google .txt sha \u2014 not enrichable", id);
                continue;
            }

            // ready == true: the row is at `normalized`, which is precisely the Watcher's
            // "ready for enrichment" terminal (the local ready-marker equivalent, D-side).
            batch.Add(new RecordingRef(id, sha, _format, _language, ready: true, googleTxtSha256: googleTxtSha));
        }
        return batch;
    }

    public async Task AdvanceStateAsync(RecordingRef recording, EnrichmentState state, string? reason, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        // recording_key == the §8 idempotency key `rec:<id>:<audio_sha256>` (Recording.RecordingKey).
        var key = recording.IdempotencyKey;
        var wire = EnrichmentStateMachine.Name(state);
        await using var c = await OpenAsync(ct);
        await using var cmd = new NpgsqlCommand(AdvanceSql, c);
        cmd.Parameters.AddWithValue("state", wire);
        cmd.Parameters.AddWithValue("key", key);
        var rows = await cmd.ExecuteNonQueryAsync(ct);
        if (rows == 0)
            _log.LogWarning("advance {Key} → {State}: no matching recordings row (already advanced or absent)", key, wire);
        else
            _log.LogInformation("advance {Key} → {State}{Reason}", key, wire, reason is null ? "" : $" ({reason})");
    }
}
