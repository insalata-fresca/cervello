using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>Imports dated lines independently of the verbatim dossier notes (contract 15.6).</summary>
public sealed class DossierTimelineImport(IMemory memory, IRepoFiles repo, IV2Clock clock)
{
    private const string Dir = "map/people";
    private const string Scope = "git:map/people#timeline";
    private const string Tool = "import.dossier-timeline";
    private static readonly Regex WikiLink = new(@"\[\[([^\[\]]+)\]\]", RegexOptions.CultureInvariant);
    private static readonly Regex Heading = new(@"^ {0,3}(#{1,6})(?:[ \t]+(.*)|$)", RegexOptions.CultureInvariant);
    private static readonly Regex Fence = new(@"^ {0,3}(\x60{3,}|~{3,})(.*)$", RegexOptions.CultureInvariant);

    private static readonly Regex DatedBullet = new(@"^- ([0-9]{4}-[0-9]{2}(?:-[0-9]{2})?) \u2014 (.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex DatePrefix = new(@"^- [0-9]{4}-", RegexOptions.CultureInvariant);
    private static readonly Regex HyphenSeparator = new(@"^- ([0-9]{4}-[0-9]{2}(?:-[0-9]{2})?) -(?:[ \t]|$)", RegexOptions.CultureInvariant);
    private static readonly Regex BulletBoundary = new(@"^(?:[-+*]|[0-9]{1,9}[.)])(?:[ \t]|$)", RegexOptions.CultureInvariant);
    private static readonly Regex SourceMarker = new(@"(?:\u2014[ \t]*|-[ \t]*|\([ \t]*)source:", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private enum SkippedLine
    {
        Fenced, Comment, UnsupportedHeading, Continuation, UndatedBullet, InvalidDate, InvalidFact,
        TitleLimit, ParticipantLimit, InvalidLinks, SourceLimit, InvalidDossierSource,
        WrappedBullet, AmbiguousSourceMarker, HyphenSeparator,
    }

    private sealed record DatedLine(string Key, string Stem, string Path, string FileSha, string Original,
        string Date, string Fact, string[] Sources, string? SourceAsWritten, string[] Links, bool LegacyAccepted)
    {
        public bool MonthPrecision => Date.Length == 7;
    }

    public async Task<JsonObject> RunAsync(JsonElement body, CancellationToken ct)
    {
        var rq = new V2Request(body);
        var observedText = rq.String("observed_on", singleLine: true, maxLen: 10);
        var loggedAtText = rq.String("logged_at", singleLine: true, maxLen: 16);
        var confirm = rq.Bool("confirm", true);
        var allowWithoutThreads = rq.Bool("allow_without_threads");
        rq.RejectUnknown();

        var logged = clock.NowLocal;
        if (loggedAtText is not null && !V2Request.TryMinute(loggedAtText, out logged))
            throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));
        var observed = DateOnly.FromDateTime(logged);
        if (observedText is not null && !ImportJson.TryDate(observedText, out observed))
            throw V2Exception.BadRequest("invalid_field", "observed_on must be YYYY-MM-DD", V2Exception.Problem("observed_on", "must be YYYY-MM-DD"));

        // Bind prerequisite and key checks to the revision used for the final plan.
        var head = await memory.HeadAsync(ct).ConfigureAwait(false);
        if (!allowWithoutThreads)
        {
            var threads = await memory.BaselineAsync(DossierImport.ThreadScope, DateOnly.MaxValue, ct).ConfigureAwait(false);
            if (threads.ImportIds.Count == 0)
                throw new V2Exception(409, "conflict", "thread_dossiers_required", "import thread dossiers first");
        }

        var entries = await RepoMutator.Guard(() => repo.ListAsync(Dir, ct)).ConfigureAwait(false);
        if (entries.Count == 0) throw V2Exception.NotFound("not_found", "no people dossier directory");

        var lines = new Dictionary<string, DatedLine>(StringComparer.Ordinal);
        var shas = new StringBuilder();
        var skippedLines = new Dictionary<SkippedLine, int>();
        void CountSkipped(SkippedLine reason) => skippedLines[reason] = skippedLines.GetValueOrDefault(reason) + 1;
        var duplicates = 0;
        var unsupportedHeadings = 0;
        var skippedFiles = 0;
        foreach (var entry in entries.Where(e => !e.IsDirectory && e.Name.EndsWith(".md", StringComparison.Ordinal) && !e.Name.StartsWith('_'))
                     .OrderBy(e => e.Path, StringComparer.Ordinal))
        {
            var file = await ImportJson.ReadAsync(repo, entry.Path, ct).ConfigureAwait(false);
            if (file is null) { skippedFiles++; continue; }
            var sha = ImportJson.Sha256Hex(file.Bytes);
            shas.Append(sha);
            var dossier = ImportJson.DecodeUtf8(file.Bytes) is { } content ? FrontMatter.ParseLenient(content) : null;
            if (dossier is null) { skippedFiles++; continue; }

            var inTimeline = false;
            var inUnsupportedTimeline = false;
            var markdown = new MarkdownBlocks();
            using var reader = new StringReader(dossier.Rest);
            var next = reader.ReadLine();
            while (next is { } line)
            {
                next = reader.ReadLine();
                if (markdown.Hidden(line, out var hiddenReason))
                {
                    if ((inTimeline || inUnsupportedTimeline) && hiddenReason is { } hidden)
                        CountSkipped(hidden);
                    continue;
                }
                var heading = Heading.Match(line);
                if (heading.Success)
                {
                    if (heading.Groups[1].Length > 2) continue;
                    var title = heading.Groups[2].Value.TrimEnd();
                    var isSection = heading.Groups[1].Length == 2;
                    inTimeline = isSection && title == "Timeline";
                    inUnsupportedTimeline = isSection && title.StartsWith("Timeline ", StringComparison.Ordinal);
                    if (inUnsupportedTimeline) unsupportedHeadings++;
                    continue;
                }
                if ((!inTimeline && !inUnsupportedTimeline) || string.IsNullOrWhiteSpace(line)) continue;
                if (inUnsupportedTimeline)
                {
                    CountSkipped(SkippedLine.UnsupportedHeading);
                    continue;
                }
                var bullet = DatedBullet.Match(line);
                var parsed = Parse(line, bullet, entry.Name[..^3], entry.Path, sha, out var skipped);
                if (bullet.Success && TryEventDate(bullet.Groups[1].Value) && parsed?.LegacyAccepted != true)
                {
                    // A blank line only permits an indented continuation. Blank lines are never counted.
                    var wrapped = false;
                    while (true)
                    {
                        var skippedBlank = next is not null && string.IsNullOrWhiteSpace(next);
                        if (skippedBlank) next = reader.ReadLine();
                        if (next is not { } continuation || !IsContinuation(continuation, skippedBlank)) break;
                        markdown.Hidden(continuation, out _);
                        next = reader.ReadLine();
                        wrapped = true;
                    }
                    if (wrapped)
                    {
                        CountSkipped(SkippedLine.WrappedBullet);
                        continue;
                    }
                }
                if (parsed is null)
                {
                    CountSkipped(skipped);
                    continue;
                }
                if (!lines.TryAdd(parsed.Key, parsed))
                {
                    if (lines[parsed.Key].Original != parsed.Original)
                        throw V2Exception.BadRequest("duplicate_key", "two dossier lines have the same event key");
                    duplicates++;
                }
            }
        }

        var baseline = await memory.BaselineAsync(Scope, DateOnly.MaxValue, ct).ConfigureAwait(false);
        // Baseline exposes the keys with surviving support in this scope, so this is a lower bound
        // when every claim or source-record evidence for a former line has been withdrawn.
        int? unmatchedKeys = skippedFiles > 0 ? null : baseline.Records.SelectMany(record => record.RecordKeys)
            .Distinct(StringComparer.Ordinal).Count(key => !lines.ContainsKey(key));
        var pending = await FindNewLinesAsync(lines.Values, head, logged, ct).ConfigureAwait(false);
        var refs = new Dictionary<string, string?>(StringComparer.Ordinal);
        async Task<string?> ResolveAsync(string reference)
        {
            if (!refs.TryGetValue(reference, out var entity))
                refs[reference] = entity = await memory.RefToEntityAsync(reference, ct).ConfigureAwait(false);
            return entity;
        }

        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var stem in pending.Select(line => line.Stem).Distinct(StringComparer.Ordinal))
            owners[stem] = await ResolveAsync(stem).ConfigureAwait(false);

        var targets = new Dictionary<string, (string? Entity, bool Ambiguous)>(StringComparer.Ordinal);
        foreach (var target in pending.SelectMany(line => line.Links).Select(LinkTarget).Distinct(StringComparer.Ordinal))
        {
            var direct = await ResolveAsync(target).ConfigureAwait(false);
            var thread = target.Contains(':') ? null : await ResolveAsync("thread:" + target).ConfigureAwait(false);
            targets[target] = direct is not null && thread is not null ? (null, true) : (direct ?? thread, false);
        }

        var kinds = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entity in owners.Values.Concat(targets.Values.Select(t => t.Entity)).OfType<string>().Distinct(StringComparer.Ordinal))
            kinds.Add(entity, await memory.EntityKindAsync(entity, ct).ConfigureAwait(false));

        // The event writer deduplicates raw ids. Use the identity closure at the plan revision
        // to avoid a second about statement when different ids already name the same target.
        var canonical = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in kinds.Where(k => k.Value is not (null or "person" or "event")).Select(k => k.Key).Chunk(10))
        {
            var result = await memory.RecallAsync(new JsonObject
            {
                ["entities"] = V2Json.Strings(chunk),
                ["predicates"] = new JsonArray("kind"),
                ["revision"] = head,
            }, ct).ConfigureAwait(false);
            foreach (var entity in result["entities"]!.AsArray())
                canonical.Add(entity!["entity"]!.GetValue<string>(), entity["canonical"]!.GetValue<string>());
        }

        var operations = new JsonArray();
        var records = new JsonArray();
        var participants = 0;
        var about = 0;
        var mentions = 0;
        var peopleLinks = 0;
        var otherLinks = 0;
        var ambiguousLinks = 0;
        var missingDossier = 0;
        var linkLimitLines = 0;
        var withRefs = 0;
        var dossierOnly = 0;
        var monthPrecision = 0;
        var writtenKeys = new List<string>();
        var exists = lines.Count - pending.Count;
        foreach (var line in pending)
        {
            if (owners[line.Stem] is not { } owner || kinds[owner] is null or "event")
            {
                missingDossier++;
                continue;
            }

            var parts = new JsonArray();
            var aboutEntities = new Dictionary<string, string>(StringComparer.Ordinal);
            var people = new HashSet<string>(StringComparer.Ordinal);
            var linePeopleLinks = 0;
            var lineOtherLinks = 0;
            var lineMentions = 0;
            var lineAmbiguousLinks = 0;
            void AddEntity(string entity)
            {
                if (kinds[entity] == "person")
                {
                    if (people.Add(entity)) parts.Add(entity);
                }
                else aboutEntities.TryAdd(canonical[entity], entity);
            }

            AddEntity(owner);
            foreach (var link in line.Links)
            {
                var (entity, ambiguous) = targets[LinkTarget(link)];
                if (entity is not null && kinds[entity] is not (null or "event"))
                {
                    if (kinds[entity] == "person") linePeopleLinks++;
                    else lineOtherLinks++;
                    AddEntity(entity);
                }
                else
                {
                    parts.Add(new JsonObject { ["text"] = link });
                    lineMentions++;
                    if (ambiguous) lineAmbiguousLinks++;
                }
            }
            if (aboutEntities.Count > 50)
            {
                linkLimitLines++;
                continue;
            }
            participants += people.Count;
            about += aboutEntities.Count;
            mentions += lineMentions;
            peopleLinks += linePeopleLinks;
            otherLinks += lineOtherLinks;
            ambiguousLinks += lineAmbiguousLinks;

            var evidence = new JsonArray(ImportJson.SourceRecordEvidence(line.Key));
            foreach (var source in line.Sources)
                evidence.Add(new JsonObject { ["kind"] = "reference", ["ref"] = source, ["limitation"] = "unverified pointer, content not established" });
            var evt = EventOperation(line);
            evt["participants"] = parts;
            if (aboutEntities.Count > 0) evt["about"] = V2Json.Strings(aboutEntities.Values);
            evt["evidence"] = evidence;
            var locator = new JsonObject { ["sources"] = V2Json.Strings(line.Sources) };
            if (line.Sources.Length > 0) withRefs++;
            else
            {
                dossierOnly++;
                // The event's document path is its display source. Support still comes from the source record.
                evt["document"] = new JsonObject { ["archive_path"] = line.Path, ["sha256"] = line.FileSha };
            }
            if (!line.LegacyAccepted && line.SourceAsWritten is not null) locator["source_as_written"] = line.SourceAsWritten;
            if (line.MonthPrecision) monthPrecision++;
            evt["locator"] = locator;
            operations.Add(evt);
            records.Add(new JsonObject
            {
                ["key"] = line.Key, ["path"] = line.Path,
                ["original"] = new JsonObject { ["line"] = line.Original, ["sha256"] = line.FileSha },
            });
            writtenKeys.Add(line.Key);
        }

        JsonObject Answer(string status, long revision, bool wrote) => new()
        {
            ["status"] = status, ["revision"] = revision,
            ["counts"] = new JsonObject
            {
                ["events"] = wrote ? writtenKeys.Count : 0,
                ["events_with_refs"] = wrote ? withRefs : 0,
                ["events_dossier_only"] = wrote ? dossierOnly : 0,
                ["events_month_precision"] = wrote ? monthPrecision : 0,
                ["exists"] = exists + (wrote ? 0 : writtenKeys.Count),
                ["participants"] = wrote ? participants : 0, ["about"] = wrote ? about : 0,
                ["mentions"] = wrote ? mentions : 0, ["parsed_lines"] = lines.Count + duplicates,
                ["unparsed_lines"] = skippedLines.Values.Sum(), ["duplicate_lines"] = duplicates,
                ["fenced_lines"] = skippedLines.GetValueOrDefault(SkippedLine.Fenced),
                ["comment_lines"] = skippedLines.GetValueOrDefault(SkippedLine.Comment),
                ["unsupported_heading_lines"] = skippedLines.GetValueOrDefault(SkippedLine.UnsupportedHeading),
                ["continuation_lines"] = skippedLines.GetValueOrDefault(SkippedLine.Continuation),
                ["wrapped_bullet_lines"] = skippedLines.GetValueOrDefault(SkippedLine.WrappedBullet),
                ["ambiguous_source_marker_lines"] = skippedLines.GetValueOrDefault(SkippedLine.AmbiguousSourceMarker),
                ["hyphen_separator_lines"] = skippedLines.GetValueOrDefault(SkippedLine.HyphenSeparator),
                ["undated_bullet_lines"] = skippedLines.GetValueOrDefault(SkippedLine.UndatedBullet),
                ["invalid_date_lines"] = skippedLines.GetValueOrDefault(SkippedLine.InvalidDate),
                ["invalid_fact_lines"] = skippedLines.GetValueOrDefault(SkippedLine.InvalidFact),
                ["title_limit_lines"] = skippedLines.GetValueOrDefault(SkippedLine.TitleLimit),
                ["participant_limit_lines"] = skippedLines.GetValueOrDefault(SkippedLine.ParticipantLimit),
                ["invalid_link_lines"] = skippedLines.GetValueOrDefault(SkippedLine.InvalidLinks),
                ["source_limit_lines"] = skippedLines.GetValueOrDefault(SkippedLine.SourceLimit),
                ["invalid_dossier_source_lines"] = skippedLines.GetValueOrDefault(SkippedLine.InvalidDossierSource),
                ["unmatched_event_keys_lower_bound"] = unmatchedKeys,
                ["unsupported_timeline_headings"] = unsupportedHeadings,
                ["people_links"] = wrote ? peopleLinks : 0, ["other_links"] = wrote ? otherLinks : 0,
                ["ambiguous_links"] = wrote ? ambiguousLinks : 0,
                ["link_limit_lines"] = linkLimitLines,
                ["missing_dossier_lines"] = missingDossier, ["skipped_files"] = skippedFiles,
            },
        };
        if (writtenKeys.Count == 0)
        {
            var currentHead = await memory.HeadAsync(ct).ConfigureAwait(false);
            if (currentHead != head)
                throw new V2Exception(409, "conflict", "stale_revision", "the memory has moved on since the expected revision",
                    new JsonObject { ["head"] = currentHead, ["expected_revision"] = head });
            return Answer(confirm ? "unchanged" : "preview", head, false);
        }

        var key = "dossier-timeline:" + ImportJson.Sha256Hex(string.Join('\n', writtenKeys.Order(StringComparer.Ordinal)));
        var import = ImportJson.Envelope("dossiers", Scope, ImportJson.Sha256Hex(shas.ToString()), observed, false,
            baseline.ImportIds.LastOrDefault(), new JsonObject { ["repo_dir"] = Dir }, records);
        var request = ImportJson.Request(key, "import:" + key, import, operations, logged, Tool, confirm);
        request["expected_revision"] = head;
        var answer = await memory.RememberAsync(request, new WriteContext("import", Tool, logged), ct).ConfigureAwait(false);
        ImportJson.RequireOutcome(answer, confirm);
        var replay = LayerBatches.Replayed(answer);
        return Answer(replay ? "unchanged" : confirm ? "committed" : "preview", LayerBatches.Revision(answer), !replay);
    }

    // IMemory has no generic external-key read. A rolled-back event-only plan reports a
    // created entity exactly when the key is absent, even when the current version is void.
    private async Task<List<DatedLine>> FindNewLinesAsync(IEnumerable<DatedLine> lines, long head, DateTime logged, CancellationToken ct)
    {
        var pending = new List<DatedLine>();
        foreach (var chunk in lines.Chunk(100))
        {
            var request = new JsonObject
            {
                ["idempotency_key"] = "dossier-timeline-key-check:" + Guid.NewGuid().ToString("N"),
                ["confirm"] = false, ["expected_revision"] = head,
                ["operations"] = new JsonArray(chunk.Select(line => (JsonNode)EventOperation(line)).ToArray()),
            };
            var result = await memory.RememberAsync(request, new WriteContext("import", Tool, logged), ct).ConfigureAwait(false);
            if (result["status"]?.GetValue<string>() != "preview" || result["results"] is not JsonArray rows || rows.Count != chunk.Length)
                throw V2Exception.Internal();
            for (var i = 0; i < chunk.Length; i++)
                if (rows[i]!["entities"]!.AsArray().Count > 0) pending.Add(chunk[i]);
        }
        return pending;
    }

    private static JsonObject EventOperation(DatedLine line) => new()
    {
        ["op"] = "event",
        ["key"] = new JsonObject { ["ns"] = "legacy_dossier_line", ["key"] = line.Key },
        ["kind"] = "event", ["title"] = line.Fact,
        ["occurred"] = new JsonObject { ["at"] = line.Date, ["precision"] = line.MonthPrecision ? "month" : "day" },
    };

    private static string LinkTarget(string link)
    {
        var suffix = link.AsSpan().IndexOfAny('|', '#');
        return suffix < 0 ? link : link[..suffix];
    }

    private static bool IsContinuation(string line, bool afterBlank) =>
        !string.IsNullOrWhiteSpace(line) && !Heading.IsMatch(line) && !Fence.IsMatch(line)
        && !line.TrimStart().StartsWith("<!--", StringComparison.Ordinal)
        && (line[0] is ' ' or '\t' || !afterBlank && !BulletBoundary.IsMatch(line));

    // Month participation ends on the day before the next month, which must be representable.
    private static bool TryEventDate(string date) =>
        date != "9999-12" && ImportJson.TryDate(date.Length == 7 ? date + "-01" : date, out _);

    private static DatedLine? Parse(string line, Match bullet, string stem, string path, string sha, out SkippedLine skipped)
    {
        const string separator = " \u2014 source:";
        skipped = SkippedLine.Continuation;
        if (!line.StartsWith("- ", StringComparison.Ordinal)) return null;

        skipped = DatePrefix.IsMatch(line) ? SkippedLine.InvalidDate : SkippedLine.UndatedBullet;
        if (!bullet.Success)
        {
            var hyphen = HyphenSeparator.Match(line);
            if (hyphen.Success && TryEventDate(hyphen.Groups[1].Value)) skipped = SkippedLine.HyphenSeparator;
            return null;
        }
        skipped = SkippedLine.InvalidDate;
        var date = bullet.Groups[1].Value;
        if (!TryEventDate(date)) return null;

        var fact = bullet.Groups[2].Value;
        string? sourceAsWritten = null;
        var sourceAt = fact.LastIndexOf(separator, StringComparison.Ordinal);
        var hasLegacySeparator = false;
        if (sourceAt >= 0)
        {
            var suffix = fact[(sourceAt + separator.Length)..];
            // Consume the separator's single space and retain any other whitespace in the original payload.
            hasLegacySeparator = suffix.StartsWith(' ');
            sourceAsWritten = hasLegacySeparator ? suffix[1..] : suffix;
            fact = fact[..sourceAt];
        }
        else if (fact.StartsWith("\u2014 source:", StringComparison.Ordinal))
        {
            // The date separator already consumed the whitespace before an empty fact's source marker.
            skipped = SkippedLine.InvalidFact;
            return null;
        }
        skipped = SkippedLine.InvalidFact;
        if (line.Contains('\0') || string.IsNullOrWhiteSpace(fact)) return null;
        skipped = SkippedLine.TitleLimit;
        if (fact.Length > 500) return null;

        var sources = sourceAsWritten is null ? [] : ParseSources(sourceAsWritten);
        // The previous parser required day precision, a space after the marker, and exactly one space between refs.
        var legacyAccepted = date.Length == 10 && hasLegacySeparator && sources.Length > 0
            && sourceAsWritten == sourceAsWritten!.Trim() && !sourceAsWritten.Contains("  ", StringComparison.Ordinal);
        skipped = SkippedLine.AmbiguousSourceMarker;
        if (!legacyAccepted && SourceMarker.Matches(line).Any(m =>
                m.Value != "\u2014 source:" || m.Index == 0 || line[m.Index - 1] != ' ')) return null;
        skipped = SkippedLine.SourceLimit;
        if (sources.Length > 9) return null; // leave room for source_record in the evidence array
        skipped = SkippedLine.InvalidDossierSource;
        if (sources.Length == 0 && !SourceRefs.IsValidRef(path)) return null;

        var links = WikiLink.Matches(fact).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
        skipped = SkippedLine.ParticipantLimit;
        if (links.Length > 199 || links.Any(l => l.Length > 200)) return null; // up to 199 links plus the dossier entity
        var withoutLinks = WikiLink.Replace(fact, "");
        skipped = SkippedLine.InvalidLinks;
        if (links.Any(l => l != l.Trim() || string.IsNullOrWhiteSpace(LinkTarget(l)))
            || withoutLinks.Contains("[[", StringComparison.Ordinal) || withoutLinks.Contains("]]", StringComparison.Ordinal)) return null;

        var key = stem + ":" + ImportJson.Sha256Hex(line)[..16];
        return new DatedLine(key, stem, path, sha, line, date, fact, sources, sourceAsWritten, links, legacyAccepted);
    }

    private static string[] ParseSources(string source)
    {
        var sources = new List<string>();
        var tokens = source.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (!IsTimelineSource(token)) return [];
            sources.Add(token);
            // The schema's parenthesized pin provenance remains in the original line.
            if (token.StartsWith("pin://", StringComparison.Ordinal) && i + 1 < tokens.Length
                && IsPinProvenance(tokens[i + 1])) i++;
        }
        return sources.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static bool IsTimelineSource(string token) =>
        token.Length is > 0 and <= 2000 && token[^1] is not (',' or ';' or '.') && !token.Any(char.IsWhiteSpace)
        && (token.Contains('/') || token.EndsWith(".md", StringComparison.Ordinal)) && SourceRefs.IsValidRef(token);

    private static bool IsPinProvenance(string token) =>
        token.EndsWith(')') && (token.StartsWith("(drive://", StringComparison.Ordinal) || token.StartsWith("(gmail://", StringComparison.Ordinal))
        && IsTimelineSource(token[1..^1]);

    private sealed class MarkdownBlocks
    {
        private string? _fence;
        private bool _inComment;

        public bool Hidden(string line, out SkippedLine? reason)
        {
            reason = null;
            var fence = Fence.Match(line);
            var marker = fence.Groups[1].Value;
            var tail = fence.Groups[2].Value;
            if (_fence is not null)
            {
                if (marker.Length >= _fence.Length && marker[0] == _fence[0] && string.IsNullOrWhiteSpace(tail))
                    _fence = null;
                else if (!string.IsNullOrWhiteSpace(line)) reason = SkippedLine.Fenced;
                return true;
            }
            if (!_inComment && fence.Success && (marker[0] == '~' || !tail.Contains('\u0060')))
            {
                _fence = marker;
                return true;
            }

            var hidden = _inComment;
            var cursor = 0;
            while (cursor < line.Length)
            {
                var delimiter = _inComment ? "-->" : "<!--";
                var at = line.IndexOf(delimiter, cursor, StringComparison.Ordinal);
                if (at < 0) break;
                hidden = true;
                _inComment = !_inComment;
                cursor = at + delimiter.Length;
            }
            if (hidden && line.Trim() is not ("" or "<!--" or "-->")) reason = SkippedLine.Comment;
            return hidden;
        }
    }
}
