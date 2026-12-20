using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>Transcript routes (contract 6.7 to 6.9): open, render (pure), commit (the only write).</summary>
public sealed class TranscriptService
{
    public const int MaxRawBytes = 786432;
    public const string PlaceholderAttributed = "Transcript archived, no summary recorded.";
    public const string PlaceholderNeedsReview = "Transcript archived, speaker attribution still to do.";
    private static readonly string[] Tools = ["cervello_transcript_save", "cervello_inbox_process"];
    private static readonly string[] CommitKinds = ["decision", "commitment", "note", "event"];

    private readonly V2Env _env;
    public TranscriptService(V2Env env) => _env = env;

    // ── identification shared by open and render ────────────────────────────────────────────────

    private sealed record Ident(
        string Id, DateTime RecordedAt, string Title, bool Reopened, bool Matched, int Year, string YearSource,
        IReadOnlyList<string> Tokens, IReadOnlyList<string> Ignored, string? IndexText)
    {
        public string RecordedAtText => ZurichTime.Minute(RecordedAt);
    }

    private static string IndexPath(string id) => $"transcripts/{id[..4]}/{id}.md";

    private async Task<string?> ReadIndexAsync(string id, CancellationToken ct)
    {
        var f = await RepoMutator.Guard(() => _env.Repo.ReadAsync(IndexPath(id), ct)).ConfigureAwait(false);
        return f is null ? null : Encoding.UTF8.GetString(f.Bytes);
    }

    private async Task<Ident> IdentifyAsync(string? title, string? mtime, string? transcriptId, CancellationToken ct)
    {
        var hasNew = title is not null || mtime is not null;
        if (hasNew && (title is null || mtime is null))
            throw V2Exception.BadRequest("invalid_field", "title and mtime go together", V2Exception.Problem(title is null ? "title" : "mtime", "required with its pair"));
        if (!hasNew && transcriptId is null)
            throw V2Exception.BadRequest("invalid_field", "send title and mtime, or transcript_id", V2Exception.Problem("title", "title + mtime, or transcript_id"));

        if (hasNew)
        {
            if (!DateTimeOffset.TryParse(mtime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var when))
                throw V2Exception.BadRequest("invalid_field", "mtime must be an ISO-8601 timestamp with offset", V2Exception.Problem("mtime", "not a timestamp"));
            var parsed = TitleParser.Parse(title!, when);
            var id = TranscriptIds.Build(parsed.RecordedAt, parsed.Tokens);
            if (transcriptId is not null && transcriptId != id)
                throw V2Exception.BadRequest("id_mismatch", "transcript_id differs from the id computed from title and mtime", V2Exception.Problem("transcript_id", "differs from the computed id"));
            var index = await ReadIndexAsync(id, ct).ConfigureAwait(false);
            return new Ident(id, parsed.RecordedAt, title!, false, parsed.Matched, parsed.Year, parsed.YearSource, parsed.Tokens, parsed.IgnoredTokens, index);
        }

        var tid = transcriptId!;
        if (!TranscriptIds.IsValid(tid))
            throw V2Exception.BadRequest("invalid_field", "transcript_id is not a valid id", V2Exception.Problem("transcript_id", "invalid id"));
        var text = await ReadIndexAsync(tid, ct).ConfigureAwait(false)
                   ?? throw V2Exception.NotFound("unknown_transcript", "no archived transcript with this id");
        var fm = FrontMatter.Parse(text);
        var storedTitle = fm?.Scalar("title") ?? tid;
        var rec = fm?.Scalar("recorded_at");
        if (rec is null || !V2Request.TryMinute(rec, out var recordedAt))
            throw V2Exception.Internal();
        var (matched, tokens, ignored) = TitleParser.TokensOfStoredTitle(storedTitle);
        return new Ident(tid, recordedAt, storedTitle, true, matched, recordedAt.Year, "index", tokens, ignored, text);
    }

    private static void CheckRawSize(string text, string field)
    {
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > MaxRawBytes)
            throw V2Exception.BadRequest("transcript_too_large", $"{field} exceeds the maximum size",
                new JsonObject { ["max_bytes"] = MaxRawBytes, ["actual_bytes"] = bytes });
    }

    private static ParsedBlocks ParseBlocks(string text)
    {
        var blocks = BlockParser.Parse(text);
        if (blocks.Blocks.Count > BlockParser.MaxBlocks)
            throw V2Exception.BadRequest("transcript_too_many_blocks", "the transcript has more than 5000 blocks",
                new JsonObject { ["max_blocks"] = BlockParser.MaxBlocks, ["actual_blocks"] = blocks.Blocks.Count });
        return blocks;
    }

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // ── title hints to participants (3.5) ───────────────────────────────────────────────────────

    private sealed record HintResolution(
        List<(string token, NameCandidate top)> Auto, List<NameResolution> Unresolved);

    private async Task<HintResolution> ResolveHintsAsync(IReadOnlyList<string> tokens, PeopleSnapshot snap, CancellationToken ct)
    {
        var units = new List<string>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (i + 1 < tokens.Count)
            {
                var pair = tokens[i] + " " + tokens[i + 1];
                if (NameResolver.MatchTiers12(snap.People, pair).Count == 1) { units.Add(pair); i++; continue; }
            }
            units.Add(tokens[i]);
        }
        var auto = new List<(string, NameCandidate)>();
        var unresolved = new List<NameResolution>();
        if (units.Count == 0) return new HintResolution(auto, unresolved);

        var co = units.Count > 1 ? await _env.CoOccurrenceAsync(ct).ConfigureAwait(false) : CoOccurrenceIndex.Empty;
        var results = NameResolver.Resolve(snap.People, co, units, [], 10);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            if (r.Resolution == "auto")
            {
                var top = r.Candidates[0];
                if (seen.Add(top.Slug)) auto.Add((r.Query, top));
            }
            else unresolved.Add(r);
        }
        return new HintResolution(auto, unresolved);
    }

    /// <summary>Title hints to participants: the git people files (switch off) or the layer (contract 9.1, switch on).</summary>
    private async Task<HintResolution> HintsAsync(Ident ident, PeopleSnapshot? loaded, CancellationToken ct)
    {
        if (_env.Memory is null)
        {
            var snap = loaded ?? await _env.People.LoadAsync(ct).ConfigureAwait(false);
            return await ResolveHintsAsync(ident.Tokens, snap, ct).ConfigureAwait(false);
        }
        var results = await LayerHints.ResolveAsync(_env.Memory, new PersonRefs(_env.Memory), ident.Tokens, ident.RecordedAtText[..10], ct).ConfigureAwait(false);
        var auto = new List<(string, NameCandidate)>();
        var unresolved = new List<NameResolution>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            if (r.Resolution == "auto") { if (seen.Add(r.Candidates[0].Slug)) auto.Add((r.Query, r.Candidates[0])); }
            else unresolved.Add(r);
        }
        return new HintResolution(auto, unresolved);
    }

    // ── POST /v2/transcripts/open ───────────────────────────────────────────────────────────────

    public async Task<JsonObject> OpenAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var title = rq.String("title", singleLine: true, maxLen: 500);
        var mtime = rq.String("mtime", singleLine: true, maxLen: 64);
        var transcriptId = rq.String("transcript_id", singleLine: true, maxLen: 120);
        var text = rq.String("text", required: true, allowEmpty: true)!;
        rq.RejectUnknown();

        var hasNew = title is not null || mtime is not null;
        if (hasNew == (transcriptId is not null))
            throw V2Exception.BadRequest("invalid_field", "send exactly one of title + mtime, or transcript_id", V2Exception.Problem("transcript_id", "exactly one form"));
        CheckRawSize(text, "text");
        var ident = await IdentifyAsync(title, mtime, transcriptId, ct).ConfigureAwait(false);
        var parsed = ParseBlocks(text);
        var sha = Sha256Hex(text);
        var hints = await HintsAsync(ident, null, ct).ConfigureAwait(false);

        var (indexed, status, rawMatches) = IndexInfo(ident.IndexText, sha);

        var participants = new JsonArray();
        foreach (var (token, top) in hints.Auto)
            participants.Add(new JsonObject
            {
                ["token"] = token, ["slug"] = top.Slug, ["name"] = top.Name, ["resolution"] = "auto",
                ["confidence"] = V2Json.Confidence(top.Confidence), ["why"] = top.Why,
            });
        var unresolved = new JsonArray();
        foreach (var r in hints.Unresolved)
        {
            var cands = new JsonArray();
            foreach (var c in r.Candidates.Take(5)) cands.Add(V2Json.Candidate(c));
            unresolved.Add(new JsonObject { ["token"] = r.Query, ["resolution"] = r.Resolution, ["candidates"] = cands });
        }

        var speakers = new JsonArray();
        foreach (var s in parsed.Speakers())
            speakers.Add(new JsonObject
            {
                ["key"] = s.Key, ["speaker"] = s.Speaker, ["blocks"] = s.Blocks, ["words"] = s.Words,
                ["share"] = JsonValue.Create((double)s.Share), ["first_block"] = s.FirstBlock, ["sample"] = s.Sample,
            });
        var blocks = new JsonArray();
        foreach (var b in parsed.Blocks)
            blocks.Add(new JsonObject { ["n"] = b.N, ["speaker"] = b.Key, ["words"] = b.Words, ["text"] = b.Text });

        var warnings = new JsonArray();
        if (!ident.Reopened && !ident.Matched) warnings.Add("title_not_matched");
        if (!parsed.HasSpeakerLabels) warnings.Add("no_speaker_labels");
        if (status == "attributed") warnings.Add("existing_attributed");
        if (rawMatches == false) warnings.Add("id_conflict");

        return new JsonObject
        {
            ["status"] = "ok",
            ["reopened"] = ident.Reopened,
            ["title"] = new JsonObject
            {
                ["raw"] = ident.Title, ["matched"] = ident.Matched, ["recorded_at"] = ident.RecordedAtText,
                ["year"] = ident.Year, ["year_source"] = ident.YearSource,
            },
            ["transcript_id"] = ident.Id,
            ["participants"] = participants,
            ["unresolved"] = unresolved,
            ["ignored_tokens"] = V2Json.Strings(ident.Ignored),
            ["raw"] = new JsonObject
            {
                ["bytes"] = Encoding.UTF8.GetByteCount(text), ["sha256"] = sha, ["blocks"] = parsed.Blocks.Count,
                ["words"] = parsed.TotalWords, ["has_speaker_labels"] = parsed.HasSpeakerLabels,
            },
            ["speakers"] = speakers,
            ["blocks"] = blocks,
            ["existing"] = new JsonObject { ["indexed"] = indexed, ["status"] = status, ["raw_matches"] = rawMatches },
            ["warnings"] = warnings,
        };
    }

    private static (bool indexed, string? status, bool? rawMatches) IndexInfo(string? indexText, string sha)
    {
        if (indexText is null) return (false, null, null);
        var fm = FrontMatter.Parse(indexText);
        return (true, fm?.Scalar("status"), fm?.Scalar("raw_sha256") == sha);
    }

    // ── POST /v2/transcripts/render ─────────────────────────────────────────────────────────────

    public async Task<JsonObject> RenderAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var title = rq.String("title", singleLine: true, maxLen: 500);
        var mtime = rq.String("mtime", singleLine: true, maxLen: 64);
        var transcriptId = rq.String("transcript_id", singleLine: true, maxLen: 120);
        var text = rq.String("text", required: true, allowEmpty: true)!;
        var mode = rq.String("mode", required: true, singleLine: true, maxLen: 20)!;
        var decisionsEl = rq.Raw("decisions");
        var cleanText = rq.String("clean_text", allowEmpty: true);
        var audioExt = rq.String("audio_ext", singleLine: true, maxLen: 8);
        rq.RejectUnknown();

        if (mode is not ("decisions" or "clean" or "none"))
            throw V2Exception.BadRequest("invalid_field", "mode must be decisions, clean or none", V2Exception.Problem("mode", "must be decisions, clean or none"));
        if (audioExt is not null && !audioExt.TrimStart('.').All(char.IsAsciiLetterOrDigit))
            throw V2Exception.BadRequest("invalid_field", "audio_ext is not an extension", V2Exception.Problem("audio_ext", "letters and digits only"));
        CheckRawSize(text, "text");
        if (cleanText is not null) CheckRawSize(cleanText, "clean_text");

        var ident = await IdentifyAsync(title, mtime, transcriptId, ct).ConfigureAwait(false);
        var parsed = ParseBlocks(text);
        var sha = Sha256Hex(text);
        var (_, _, rawMatches) = IndexInfo(ident.IndexText, sha);
        if (rawMatches == false)
            throw V2Exception.BadRequest("id_conflict", "an archived transcript with this id has a different raw text");

        Func<string, bool> personExists;
        PeopleSnapshot? snap = null;
        if (_env.Memory is null)
        {
            snap = await _env.People.LoadAsync(ct).ConfigureAwait(false);
            personExists = snap.Exists;
        }
        else
        {
            var cleanListed = cleanText is not null && FrontMatter.Parse(cleanText) is { } cfm ? cfm.List("participants") : [];
            var existing = await new PersonRefs(_env.Memory).ExistingAsync(PersonRefs.Candidates(decisionsEl).Concat(cleanListed), ct).ConfigureAwait(false);
            personExists = existing.Contains;
        }
        var hints = await HintsAsync(ident, snap, ct).ConfigureAwait(false);
        var titleAuto = hints.Auto.Select(a => a.top.Slug).ToList();
        var titleUnresolved = hints.Unresolved.Select(u => u.Query).ToList();

        Decisions? decisions = null;
        List<string> participants;
        List<string> unresolved;
        string status;
        string? summary = null;
        string markdown;
        int turns;
        var applied = new List<CorrectionApplied>();
        var unmatched = new List<int>();
        var warnings = new List<string>();
        if (!ident.Reopened && !ident.Matched) warnings.Add("title_not_matched");
        if (!parsed.HasSpeakerLabels) warnings.Add("no_speaker_labels");

        if (mode == "decisions")
        {
            if (decisionsEl is null)
                throw V2Exception.BadRequest("missing_field", "decisions is required in mode decisions", V2Exception.Problem("decisions", "required"));
            if (decisionsEl.Value.ValueKind == JsonValueKind.Object && decisionsEl.Value.TryGetProperty("transcript_id", out var dtid)
                && dtid.ValueKind == JsonValueKind.String && dtid.GetString() != ident.Id)
                throw V2Exception.BadRequest("id_mismatch", "decisions.transcript_id differs from the transcript id", V2Exception.Problem("decisions.transcript_id", "differs from the transcript id"));
            var problems = new V2Problems();
            var ctx = new DecisionsContext(parsed.Blocks.Count, parsed.Blocks.Select(b => b.Key).ToHashSet(StringComparer.Ordinal),
                ident.RecordedAtText, personExists);
            decisions = DecisionsFile.Parse(decisionsEl.Value, ctx, problems);
            problems.ThrowIfAny("bad_decisions", "decisions are invalid");
            // about refs fail here, at preview, exactly as the commit would refuse them (15.3)
            var aboutLists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            for (var i = 0; i < decisions!.Events.Count; i++)
                if (decisions.Events[i].About.Count > 0) aboutLists[$"decisions.events[{i}].about"] = decisions.Events[i].About.ToList();
            if (aboutLists.Count > 0) await AboutRefs.ResolveAsync(_env.Memory, aboutLists, ct).ConfigureAwait(false);
            participants = decisions!.FinalParticipants().ToList();
            unresolved = decisions.ParticipantsUnresolved.ToList();
            summary = decisions.Summary;
            status = "attributed";
            var header = new AttributedHeader(ident.Id, ident.RecordedAtText, ident.Title, participants, unresolved, sha, status);
            var r = AttributedRenderer.Render(parsed, decisions, header, summary);
            markdown = r.Markdown; turns = r.Turns; applied = r.Applied.ToList(); unmatched = r.Unmatched.ToList();
            if (r.UnmappedSpeaker) warnings.Add("unmapped_speaker");
        }
        else if (mode == "none")
        {
            participants = titleAuto;
            unresolved = titleUnresolved;
            status = "needs_review";
            var header = new AttributedHeader(ident.Id, ident.RecordedAtText, ident.Title, participants, unresolved, sha, status);
            var r = AttributedRenderer.Render(parsed, null, header, null);
            markdown = r.Markdown; turns = r.Turns;
            if (r.UnmappedSpeaker) warnings.Add("unmapped_speaker");
        }
        else
        {
            if (cleanText is null)
                throw V2Exception.BadRequest("missing_field", "clean_text is required in mode clean", V2Exception.Problem("clean_text", "required"));
            var fm = FrontMatter.Parse(cleanText);
            var bodyText = fm is null ? cleanText : fm.Rest;
            participants = titleAuto;
            unresolved = titleUnresolved;
            if (fm is not null)
            {
                if (fm.IndexOf("participants") >= 0)
                {
                    var listed = fm.List("participants");
                    if (listed.All(personExists)) participants = listed.ToList();
                }
                if (fm.IndexOf("participants_unresolved") >= 0) unresolved = fm.List("participants_unresolved").ToList();
            }
            status = "attributed";
            var header = new AttributedHeader(ident.Id, ident.RecordedAtText, ident.Title, participants, unresolved, sha, status);
            markdown = AttributedRenderer.RenderClean(bodyText, header);
            turns = AttributedRenderer.CountTurns(markdown);
        }

        if (Encoding.UTF8.GetByteCount(markdown) > AttributedRenderer.MaxBytes)
            throw V2Exception.BadRequest("attributed_too_large", "the attributed text would exceed 1048576 bytes");
        if (participants.Count == 0) warnings.Add("empty_participants");

        var year = ident.Id[..4];
        var archive = $"cervello/transcripts/{year}/{ident.Id}";
        var events = new JsonArray();
        if (decisions is not null)
            foreach (var e in decisions.Events)
            {
                var o = new JsonObject { ["kind"] = e.Kind, ["title"] = e.Title, ["text"] = e.Text, ["at"] = e.At, ["people"] = V2Json.Strings(e.People) };
                if (e.About.Count > 0) o["about"] = V2Json.Strings(e.About);   // only when present: the commit body is built from these events
                events.Add(o);
            }
        var aliases = new JsonArray();
        if (decisions is not null)
            foreach (var a in decisions.Aliases) aliases.Add(new JsonObject { ["slug"] = a.Slug, ["alias"] = a.Alias });
        var appliedJson = new JsonArray();
        foreach (var a in applied) appliedJson.Add(new JsonObject { ["index"] = a.Index, ["count"] = a.Count });
        var unmatchedJson = new JsonArray();
        foreach (var u in unmatched) unmatchedJson.Add(u);

        return new JsonObject
        {
            ["status"] = "ok",
            ["mode"] = mode,
            ["transcript_id"] = ident.Id,
            ["recorded_at"] = ident.RecordedAtText,
            ["title"] = ident.Title,
            ["transcript_status"] = status,
            ["raw_sha256"] = sha,
            ["raw_bytes"] = Encoding.UTF8.GetByteCount(text),
            ["attributed_md"] = markdown,
            ["attributed_sha256"] = Sha256Hex(markdown),
            ["decisions_json"] = decisions is null ? null : DecisionsFile.Canonical(decisions),
            ["participants"] = V2Json.Strings(participants),
            ["participants_unresolved"] = V2Json.Strings(unresolved),
            ["aliases"] = aliases,
            ["summary"] = summary,
            ["events"] = events,
            ["turns"] = turns,
            ["corrections"] = new JsonObject { ["applied"] = appliedJson, ["unmatched"] = unmatchedJson },
            ["warnings"] = V2Json.Strings(Ordered(warnings)),
            ["filing"] = new JsonObject
            {
                ["archive_dir"] = archive,
                ["original"] = archive + "/original.txt",
                ["attributed"] = archive + "/attributed.md",
                ["decisions"] = archive + "/decisions.json",
                ["audio"] = audioExt is null ? null : $"cervello/audio/{year}/{ident.Id}.{audioExt.TrimStart('.')}",
                ["index_copy"] = IndexPath(ident.Id),
            },
        };
    }

    private static readonly string[] WarningOrder = ["title_not_matched", "no_speaker_labels", "unmapped_speaker", "empty_participants"];
    private static IEnumerable<string> Ordered(List<string> w) => WarningOrder.Where(w.Contains);

    // ── POST /v2/transcripts/commit ─────────────────────────────────────────────────────────────

    public async Task<JsonObject> CommitAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var id = rq.String("transcript_id", required: true, singleLine: true, maxLen: 120)!;
        var recordedAt = rq.String("recorded_at", required: true, singleLine: true, maxLen: 16)!;
        var title = rq.String("title", required: true, singleLine: true, maxLen: 500)!;
        var status = rq.String("status", required: true, singleLine: true, maxLen: 20)!;
        var rawSha = rq.String("raw_sha256", required: true, singleLine: true, maxLen: 64)!;
        var attributed = rq.String("attributed_md", required: true)!;
        var participants = rq.Strings("participants", 30, 1, 60, required: true)!;
        var unresolved = rq.Strings("participants_unresolved", 30, 1, 120) ?? [];
        var aliasesEl = rq.Raw("aliases");
        var summaryIn = rq.String("summary", maxLen: 1200);
        var eventsEl = rq.Raw("events");
        var aboutGiven = rq.Strings("about", AboutRefs.MaxItems, 1, AboutRefs.MaxLength) ?? [];
        var tool = rq.String("tool", required: true, singleLine: true, maxLen: 40)!;
        var logged = LoggedInfo.Read(rq, _env.Clock);
        rq.RejectUnknown();

        if (!Tools.Contains(tool, StringComparer.Ordinal))
            throw V2Exception.BadRequest("invalid_field", "tool is not valid", V2Exception.Problem("tool", "must be cervello_transcript_save or cervello_inbox_process"));
        if (status is not ("attributed" or "needs_review"))
            throw V2Exception.BadRequest("invalid_field", "status must be attributed or needs_review", V2Exception.Problem("status", "must be attributed or needs_review"));
        if (!V2Request.TryMinute(recordedAt, out _))
            throw V2Exception.BadRequest("invalid_field", "recorded_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("recorded_at", "must be YYYY-MM-DDTHH:MM"));
        if (rawSha.Length != 64 || !rawSha.All(c => char.IsAsciiHexDigitLower(c)))
            throw V2Exception.BadRequest("invalid_field", "raw_sha256 must be 64 lower-case hex characters", V2Exception.Problem("raw_sha256", "64 lower-case hex characters"));
        if (!TranscriptIds.IsValid(id) || TranscriptIds.Prefix(id) != recordedAt)
            throw V2Exception.BadRequest("id_mismatch", "transcript_id is not valid or its date-time differs from recorded_at", V2Exception.Problem("transcript_id", "invalid or differs from recorded_at"));
        if (Encoding.UTF8.GetByteCount(attributed) > AttributedRenderer.MaxBytes)
            throw V2Exception.BadRequest("attributed_too_large", "the attributed text exceeds 1048576 bytes");

        // frontmatter agreement (attributed_mismatch)
        var fm = FrontMatter.Parse(attributed);
        var mismatches = new V2Problems();
        if (fm is null) mismatches.Add("attributed_md", "has no frontmatter");
        else
        {
            if (fm.Scalar("id") != id) mismatches.Add("attributed_md.id", "differs from transcript_id");
            if (fm.Scalar("recorded_at") != recordedAt) mismatches.Add("attributed_md.recorded_at", "differs from recorded_at");
            if (fm.Scalar("title") != title) mismatches.Add("attributed_md.title", "differs from title");
            if (fm.Scalar("status") != status) mismatches.Add("attributed_md.status", "differs from status");
            if (fm.Scalar("raw_sha256") != rawSha) mismatches.Add("attributed_md.raw_sha256", "differs from raw_sha256");
            if (!fm.List("participants").SequenceEqual(participants, StringComparer.Ordinal)) mismatches.Add("attributed_md.participants", "differs from participants");
            if (!fm.List("participants_unresolved").SequenceEqual(unresolved, StringComparer.Ordinal)) mismatches.Add("attributed_md.participants_unresolved", "differs from participants_unresolved");
        }
        mismatches.ThrowIfAny("attributed_mismatch", "the attributed text does not agree with the request");

        // switch off: the people files decide who exists; switch on: the layer does (contract 9.2)
        PersonRefs? layerRefs = _env.Memory is null ? null : new PersonRefs(_env.Memory);
        HashSet<string> known = layerRefs is null
            ? await _env.People.SlugsAsync(ct).ConfigureAwait(false)
            : await layerRefs.ExistingAsync(participants.Concat(PersonRefs.Candidates(aliasesEl)).Concat(PersonRefs.Candidates(eventsEl)), ct).ConfigureAwait(false);
        var problems = new V2Problems();
        var aliases = ReadAliases(aliasesEl, known.Contains, problems);
        var summary = summaryIn is null ? null : DecisionsFile.FoldSummary(summaryIn);
        if (summary is { Length: 0 }) summary = null;
        var modelEvents = ReadEvents(eventsEl, participants, recordedAt, known.Contains, problems, out var kindInvalid);
        for (var i = 0; i < participants.Count; i++)
            if (!known.Contains(participants[i])) problems.Add($"participants[{i}]", "unknown person");
        if (kindInvalid) problems.ThrowIfAny("kind_invalid", "an event kind is not allowed");
        var unknownOnly = problems.ToJson().All(n => n!["problem"]!.GetValue<string>().StartsWith("unknown person", StringComparison.Ordinal));
        problems.ThrowIfAny(unknownOnly ? "unknown_person" : "invalid_field", unknownOnly ? "some people do not exist" : "the request has invalid fields");

        // about (15.3): the transcript event and each events[] item; without the layer no entity is known, so any ref is unknown_entity
        var aboutLists = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (aboutGiven.Count > 0) aboutLists["about"] = aboutGiven;
        for (var i = 0; i < modelEvents.Count; i++)
            if (modelEvents[i].About.Count > 0) aboutLists[$"events[{i}].about"] = modelEvents[i].About.ToList();
        var aboutResolved = aboutLists.Count == 0 ? new Dictionary<string, List<string>>()
            : await AboutRefs.ResolveAsync(_env.Memory, aboutLists, ct).ConfigureAwait(false);

        if (layerRefs is not null)
            return await TranscriptLayer.CommitAsync(_env, layerRefs,
                new TranscriptCommitInput(id, recordedAt, title, status, rawSha, attributed, participants, unresolved, aliases, summary,
                    modelEvents.Select((e, i) => e with { About = aboutResolved.GetValueOrDefault($"events[{i}].about") ?? [] }).ToList(), tool, logged)
                { About = aboutResolved.GetValueOrDefault("about") ?? [] }, ct).ConfigureAwait(false);

        // PLAN before WRITING: every person patch of step 4 is computed against the current files first. When any of
        // them would be refused (a file whose keys or line endings this service does not edit), the commit is refused
        // as a whole with 400 invalid_field naming the person, and NOTHING has been written: not the index copy, not
        // the timeline, not another participant's file. (The contract's people[] entries have no per-person status,
        // so a person cannot be reported as skipped: refusing the whole commit is the only contract-true answer.)
        var plannedDate = recordedAt[..10];
        foreach (var slug in participants.Concat(aliases.Select(a => a.Slug)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal))
        {
            var file = await RepoMutator.Guard(() => _env.Repo.ReadAsync(PeopleStore.PathOf(slug), ct)).ConfigureAwait(false);
            if (file is null) continue;
            var plan = new PersonPatch { LastSeen = participants.Contains(slug, StringComparer.Ordinal) ? plannedDate : null };
            plan.AliasesAdd.AddRange(aliases.Where(a => a.Slug == slug).Select(a => a.Alias));
            try { PersonFiles.Patch(Encoding.UTF8.GetString(file.Bytes), plan, logged.Today); }
            catch (V2Exception refused) when (refused.Code == "invalid_field")
            {
                var at = participants.ToList().IndexOf(slug);
                var path = at >= 0 ? $"participants[{at}]" : $"aliases[{aliases.FindIndex(a => a.Slug == slug)}].slug";
                var why = refused.Details is JsonArray { Count: > 0 } d ? d[0]!["problem"]?.GetValue<string>() ?? refused.Note : refused.Note;
                throw V2Exception.BadRequest("invalid_field", "a person file cannot be updated by this commit; nothing was written",
                    V2Exception.Problem(path, $"person {slug}: {why}"));
            }
        }

        var written = new List<string>();
        var wrote = new List<JsonObject>();
        string? kept = null;
        var message = V2Env.Commit("transcripts/commit", id, logged.By);

        // the events this commit stands for (ids are needed by the kept answer too)
        var source = $"opencloud://cervello/transcripts/{id[..4]}/{id}/attributed.md";
        var nameOf = await _env.People.NamesAsync(participants, ct).ConfigureAwait(false);
        var titleParts = participants.Select(p => nameOf[p]).Concat(unresolved).ToList();
        var transcriptTitle = TimelineFile.NormaliseTitle(titleParts.Count > 0 ? string.Join(", ", titleParts) : title);
        var transcriptId = TimelineFile.TranscriptEventId(id);
        var loggedLine = $"{logged.By}:{tool} @ {logged.Minute}";
        var placeholder = status == "needs_review" ? PlaceholderNeedsReview : PlaceholderAttributed;

        var allEvents = new List<TimelineEvent>
        {
            new(transcriptId, recordedAt, "transcript", transcriptTitle, participants.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList(),
                source, loggedLine, summary is null ? placeholder : TimelineFile.NormaliseBody(summary)),
        };
        foreach (var e in modelEvents)
        {
            var t = TimelineFile.NormaliseTitle(e.Title);
            var slugs = e.People.Distinct(StringComparer.Ordinal).OrderBy(p => p, StringComparer.Ordinal).ToList();
            allEvents.Add(new TimelineEvent(TimelineFile.HashedEventId(e.Kind, e.At, t, slugs, source), e.At, e.Kind, t, slugs, source,
                loggedLine, TimelineFile.NormaliseBody(e.Text)));
        }
        // step 2: the index copy
        var indexPath = IndexPath(id);
        var indexBytes = Encoding.UTF8.GetBytes(attributed);
        var idx = await RepoMutator.UpdateAsync(_env.Repo, indexPath, current =>
        {
            kept = null;
            if (current is null) return indexBytes;
            var stored = Encoding.UTF8.GetString(current);
            var sfm = FrontMatter.Parse(stored);
            if (sfm?.Scalar("raw_sha256") != rawSha)
                throw V2Exception.BadRequest("id_conflict", "an archived transcript with this id has a different raw text");
            if (current.AsSpan().SequenceEqual(indexBytes)) return null;
            if (status == "needs_review" && sfm?.Scalar("status") == "attributed") { kept = "attributed"; return null; }
            return indexBytes;
        }, message, ct, written).ConfigureAwait(false);
        Record(indexPath, idx);

        // step 2, last bullet (contract 6.9): a downgrade never happens. When the attributed copy is kept,
        // NOTHING of the attributed state may change: not the index copy, not the transcript event, not the
        // people files. The answer lists what would have been touched, all unchanged, with zero repository writes.
        if (kept == "attributed")
            return await KeptAnswerAsync(id, allEvents, participants, aliases, wrote, ct).ConfigureAwait(false);

        // step 3: the timeline
        var eventActions = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var month in allEvents.Select(e => e.At[..7]).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal))
        {
            var inMonth = allEvents.Where(e => e.At[..7] == month).ToList();
            var path = TimelineFile.PathOf(month);
            var res = await RepoMutator.UpdateAsync(_env.Repo, path, current =>
            {
                eventActions.Clear();
                var textNow = current is null ? null : Encoding.UTF8.GetString(current);
                var changed = false;
                foreach (var ev0 in inMonth)
                {
                    var ev = ev0;
                    if (ev.Id == transcriptId && summary is null && textNow is not null)
                    {
                        var stored = TimelineFile.Parse(textNow).FirstOrDefault(x => x.Id == transcriptId);
                        if (stored is not null && stored.Text != PlaceholderAttributed && stored.Text != PlaceholderNeedsReview)
                            ev = ev with { Text = stored.Text };
                    }
                    var (next, action) = TimelineFile.Upsert(textNow, month, ev, logged.Today);
                    textNow = next;
                    eventActions[ev.Id] = action;
                    if (action != "unchanged") changed = true;
                }
                return changed ? Encoding.UTF8.GetBytes(textNow!) : null;
            }, message, ct, written).ConfigureAwait(false);
            Record(path, res);
        }

        // step 4: people, in slug order
        var recordedDate = recordedAt[..10];
        var peopleOut = new JsonArray();
        var aliasSlugs = aliases.Select(a => a.Slug);
        foreach (var slug in participants.Concat(aliasSlugs).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
        {
            var isParticipant = participants.Contains(slug, StringComparer.Ordinal);
            var addedNow = new List<string>();
            var lastSeen = (string?)null;
            var path = PeopleStore.PathOf(slug);
            var res = await RepoMutator.UpdateAsync(_env.Repo, path, current =>
            {
                addedNow.Clear();
                if (current is null) return null;
                var text = Encoding.UTF8.GetString(current);
                var before = PersonFiles.Parse(slug, text);
                var patch = new PersonPatch { LastSeen = isParticipant ? recordedDate : null };
                patch.AliasesAdd.AddRange(aliases.Where(a => a.Slug == slug).Select(a => a.Alias));
                var (next, changes) = PersonFiles.Patch(text, patch, logged.Today);
                var after = PersonFiles.Parse(slug, next);
                lastSeen = after?.LastSeen;
                if (before is not null && after is not null) addedNow.AddRange(after.Aliases.Except(before.Aliases, StringComparer.Ordinal));
                return changes.Count == 0 ? null : Encoding.UTF8.GetBytes(next);
            }, message, ct, written).ConfigureAwait(false);
            Record(PeopleStore.PathOf(slug), res);
            peopleOut.Add(new JsonObject { ["slug"] = slug, ["last_seen"] = lastSeen, ["aliases_added"] = V2Json.Strings(addedNow) });
        }

        var eventsOut = new JsonArray();
        foreach (var e in allEvents)
            eventsOut.Add(new JsonObject { ["id"] = e.Id, ["action"] = eventActions.GetValueOrDefault(e.Id, "unchanged") });
        var any = wrote.Any(w => w["action"]!.GetValue<string>() != "unchanged");
        return new JsonObject
        {
            ["status"] = any ? "committed" : "unchanged",
            ["kept"] = kept,
            ["transcript_id"] = id,
            ["wrote"] = new JsonArray(wrote.ToArray<JsonNode?>()),
            ["events"] = eventsOut,
            ["people"] = peopleOut,
        };

        void Record(string path, MutateResult res)
        {
            var o = new JsonObject { ["path"] = path, ["action"] = res.Action };
            if (res.Action != "unchanged")
            {
                o["commit"] = res.Commit;
                written.Add(path);
            }
            wrote.Add(o);
        }
    }

    private async Task<JsonObject> KeptAnswerAsync(
        string id, List<TimelineEvent> allEvents, IReadOnlyList<string> participants, List<AliasDecision> aliases,
        List<JsonObject> wrote, CancellationToken ct)
    {
        foreach (var month in allEvents.Select(e => e.At[..7]).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal))
            wrote.Add(new JsonObject { ["path"] = TimelineFile.PathOf(month), ["action"] = "unchanged" });
        var peopleOut = new JsonArray();
        foreach (var slug in participants.Concat(aliases.Select(a => a.Slug)).Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
        {
            var path = PeopleStore.PathOf(slug);
            var file = await RepoMutator.Guard(() => _env.Repo.ReadAsync(path, ct)).ConfigureAwait(false);
            var rec = file is null ? null : PersonFiles.Parse(slug, Encoding.UTF8.GetString(file.Bytes));
            wrote.Add(new JsonObject { ["path"] = path, ["action"] = "unchanged" });
            peopleOut.Add(new JsonObject { ["slug"] = slug, ["last_seen"] = rec?.LastSeen, ["aliases_added"] = new JsonArray() });
        }
        var eventsOut = new JsonArray();
        foreach (var e in allEvents) eventsOut.Add(new JsonObject { ["id"] = e.Id, ["action"] = "unchanged" });
        return new JsonObject
        {
            ["status"] = "unchanged",
            ["kept"] = "attributed",
            ["transcript_id"] = id,
            ["wrote"] = new JsonArray(wrote.ToArray<JsonNode?>()),
            ["events"] = eventsOut,
            ["people"] = peopleOut,
        };
    }

    private static List<AliasDecision> ReadAliases(JsonElement? el, Func<string, bool> exists, V2Problems problems)
    {
        var list = new List<AliasDecision>();
        if (el is null) return list;
        if (el.Value.ValueKind != JsonValueKind.Array) { problems.Add("aliases", "must be an array"); return list; }
        var i = 0;
        foreach (var e in el.Value.EnumerateArray())
        {
            var slug = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("slug", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var alias = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("alias", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString()?.Trim() : null;
            if (slug is null || !exists(slug)) problems.Add($"aliases[{i}].slug", "unknown person");
            else if (string.IsNullOrEmpty(alias) || alias.Length > 120 || alias.Contains('\n', StringComparison.Ordinal)) problems.Add($"aliases[{i}].alias", "1..120 characters, single line");
            else list.Add(new AliasDecision(slug, alias));
            i++;
        }
        return list;
    }

    private static List<EventDecision> ReadEvents(
        JsonElement? el, IReadOnlyList<string> participants, string recordedAt, Func<string, bool> exists, V2Problems problems, out bool kindInvalid)
    {
        kindInvalid = false;
        var list = new List<EventDecision>();
        if (el is null) return list;
        if (el.Value.ValueKind != JsonValueKind.Array) { problems.Add("events", "must be an array"); return list; }
        var i = 0;
        foreach (var e in el.Value.EnumerateArray())
        {
            string? Str(string k) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var kind = Str("kind");
            var title = Str("title");
            var text = Str("text");
            var at = Str("at") ?? recordedAt;
            if (kind is null || !CommitKinds.Contains(kind)) { kindInvalid = true; problems.Add($"events[{i}].kind", "not allowed"); }
            if (title is null || title.Trim().Length is < 1 or > 120) problems.Add($"events[{i}].title", "1..120 characters");
            if (text is null || text.Trim().Length is < 1 or > 4000) problems.Add($"events[{i}].text", "1..4000 characters");
            if (V2Request.TryDate(at, out _) && at.Length == 10) at += "T00:00";
            else if (!V2Request.TryMinute(at, out _)) problems.Add($"events[{i}].at", "must be YYYY-MM-DDTHH:MM");
            var people = participants.ToList();
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("people", out var pe) && pe.ValueKind == JsonValueKind.Array)
            {
                people = [];
                var n = 0;
                foreach (var x in pe.EnumerateArray())
                {
                    var s = x.ValueKind == JsonValueKind.String ? x.GetString() : null;
                    if (s is null || !exists(s)) problems.Add($"events[{i}].people[{n}]", "unknown person");
                    else people.Add(s);
                    n++;
                }
            }
            var about = AboutRefs.Read(e, $"events[{i}].about", problems);
            if (kind is not null && title is not null && text is not null) list.Add(new EventDecision(kind, title.Trim(), text.Trim(), at, people) { About = about });
            i++;
        }
        return list;
    }
}
