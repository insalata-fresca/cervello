using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>Unit tests of the pure domain classes of the v2 backend (contract sections 2 to 5).</summary>
public sealed class V2PureClassTests
{
    // ── fold (3.4) ──────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Frédéric", "frederic")]
    [InlineData("Frédérique", "frederique")]
    [InlineData("Señor Muñoz", "senor-munoz")]
    [InlineData("Straße", "strasse")]
    [InlineData("Æsop Œuvre", "aesop-oeuvre")]
    [InlineData("Ørsted đ ł", "orsted-d-l")]
    [InlineData("Jean-Luc", "jean-luc")]
    [InlineData("D'Angelo", "d-angelo")]
    [InlineData("  --Marta   Rinaldi-- ", "marta-rinaldi")]
    [InlineData("école", "ecole")] // a decomposed accent (combining mark) is dropped too
    public void Fold_maps_accents_and_separators(string input, string expected) =>
        Assert.Equal(expected, Fold.Slug(input));

    [Fact]
    public void Fold_of_a_name_in_a_non_latin_script_is_x_plus_8_hex_of_the_sha256()
    {
        var f = Fold.Slug("李明");
        Assert.Matches("^x[0-9a-f]{8}$", f);
        Assert.Equal(f, Fold.Slug("李明"));
    }

    [Fact]
    public void Match_fold_reads_dashes_as_word_separators() =>
        Assert.Equal("jean luc", Fold.Match("Jean-Luc"));

    // ── clock ───────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("2026-12-02T08:00:00Z", "2026-12-02T09:00")]   // winter UTC+1
    [InlineData("2026-07-04T09:00:00Z", "2026-07-04T11:00")]   // summer UTC+2
    [InlineData("2026-03-29T00:59:00Z", "2026-03-29T01:59")]   // just before the switch
    [InlineData("2026-03-29T01:00:00Z", "2026-03-29T03:00")]   // the switch
    [InlineData("2026-10-25T00:59:00Z", "2026-10-25T02:59")]   // still summer
    [InlineData("2026-10-25T01:00:00Z", "2026-10-25T02:00")]   // back to winter
    public void Zurich_time_follows_the_eu_summer_time_rule(string utc, string local) =>
        Assert.Equal(local, ZurichTime.Minute(ZurichTime.FromOffset(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture))));

    // ── title parser extras (3.1, 3.2) ──────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Dec. 1 at 09:31 Marta", "2026-12-01T09:31")]
    [InlineData("DECEMBER 1 AT 9.31 Marta", "2026-12-01T09:31")]
    [InlineData("Sept 3 at 9.05 Paolo", "2026-09-03T09:05")]
    public void Title_datetime_accepts_dots_full_names_and_any_case(string stem, string recorded) =>
        Assert.Equal(recorded, ZurichTime.Minute(TitleParser.Parse(stem, DateTimeOffset.Parse("2026-12-02T08:00:00Z")).RecordedAt));

    [Theory]
    [InlineData("Nov 10 at 09-06 Ada Bo", "2026-11-10T09:06")]
    [InlineData("Nov 11 at 08-30", "2026-11-11T08:30")]
    [InlineData("Copy of Nov 25 at 10-05 retro", "2026-11-25T10:05")]
    public void Title_datetime_accepts_a_hyphen_between_hours_and_minutes(string stem, string recorded)
    {
        var p = TitleParser.Parse(stem, DateTimeOffset.Parse("2026-12-02T08:00:00Z"));
        Assert.True(p.Matched);
        Assert.Equal(recorded, ZurichTime.Minute(p.RecordedAt));
    }

    [Fact]
    public void Hyphen_time_keeps_the_names_and_drops_copy_of()
    {
        var now = DateTimeOffset.Parse("2026-12-02T08:00:00Z");
        Assert.Equal(["Ada", "Bo"], TitleParser.Parse("Nov 10 at 09-06 Ada Bo", now).Tokens);
        Assert.Empty(TitleParser.Parse("Nov 11 at 08-30", now).Tokens);
        var copy = TitleParser.Parse("Copy of Nov 25 at 10-05 retro", now);
        Assert.Equal(["retro"], copy.Tokens);
        Assert.Contains("Copy", copy.IgnoredTokens);
        Assert.Contains("of", copy.IgnoredTokens);
        var (matched, tokens, _) = TitleParser.TokensOfStoredTitle("Nov 10 at 09-06 Ada Bo");
        Assert.True(matched);
        Assert.Equal(["Ada", "Bo"], tokens);
    }

    [Theory]
    [InlineData("Nov 10 at 09:06 Jean-Luc", "2026-11-10T09:06", "Jean-Luc")]
    [InlineData("Nov 10 at 09.06 Jean-Luc", "2026-11-10T09:06", "Jean-Luc")]
    [InlineData("Nov 10 at 09:06-retro Ada", "2026-11-10T09:06", "retro")]
    public void Colon_and_dot_times_are_unchanged_by_the_hyphen_form(string stem, string recorded, string firstToken)
    {
        var p = TitleParser.Parse(stem, DateTimeOffset.Parse("2026-12-02T08:00:00Z"));
        Assert.True(p.Matched);
        Assert.Equal(recorded, ZurichTime.Minute(p.RecordedAt));
        Assert.Equal(firstToken, p.Tokens[0]);
    }

    [Fact]
    public void Only_the_leftmost_datetime_is_considered()
    {
        // the leftmost has an invalid day: not matched even though a later one is valid (3.1)
        var p = TitleParser.Parse("Feb 30 at 10:00 Dec 1 at 09:31", DateTimeOffset.Parse("2026-12-02T08:00:00Z"));
        Assert.False(p.Matched);
        Assert.Equal("fallback", p.YearSource);
    }

    [Fact]
    public void The_year_is_the_most_recent_non_future_occurrence_down_to_eight_steps()
    {
        // a 29 Feb candidate skips non-leap years (2026, 2025) and lands on 2024
        var p = TitleParser.Parse("Feb 29 at 10:00 Marta", DateTimeOffset.Parse("2026-12-02T08:00:00Z"));
        Assert.Equal(2024, p.Year);
        // across 2100 (not a leap year) the eight-step search still reaches 2096
        Assert.Equal(2096, TitleParser.Parse("Feb 29 at 10:00", DateTimeOffset.Parse("2103-03-01T08:00:00Z")).Year);
    }

    [Fact]
    public void Tokenise_drops_stopwords_digits_short_pieces_and_later_duplicates()
    {
        var (tokens, ignored) = TitleParser.Tokenise("Marta, w Paolo & e marta (x) 121 24:10 A. Jean-Luc");
        Assert.Equal(["Marta", "Paolo", "Jean-Luc"], tokens);
        Assert.Equal(["w", "e", "x", "121", "24:10", "A"], ignored);
    }

    // ── transcript id (2.3) ─────────────────────────────────────────────────────────────────────

    [Fact]
    public void Transcript_id_comes_from_tokens_only_and_is_truncated_by_whole_parts()
    {
        var at = new DateTime(2026, 12, 1, 9, 31, 0);
        Assert.Equal("2026-12-01_0931_unknown", TranscriptIds.Build(at, []));
        var tokens = Enumerable.Range(0, 30).Select(i => "Participant" + i).ToList();
        var id = TranscriptIds.Build(at, tokens);
        Assert.True(id.Length <= 100);
        Assert.StartsWith("2026-12-01_0931_participant0-participant1", id);
        Assert.DoesNotContain("--", id);
        Assert.True(TranscriptIds.IsValid(id));
        // one giant part: cut inside the part
        var giant = TranscriptIds.Build(at, [new string('a', 300)]);
        Assert.Equal(100, giant.Length);
    }

    [Fact]
    public void Transcript_id_prefix_is_the_recorded_at()
    {
        Assert.Equal("2026-12-01T09:31", TranscriptIds.Prefix("2026-12-01_0931_marta-paolo"));
        Assert.Null(TranscriptIds.Prefix("not-an-id"));
    }

    // ── speaker blocks (section 4) ──────────────────────────────────────────────────────────────

    [Fact]
    public void Blocks_follow_the_fixture_numbering_and_stats()
    {
        var parsed = BlockParser.Parse(V2Fixtures.Text("raw.txt"));
        Assert.Equal(12, parsed.Blocks.Count);
        Assert.Equal(103, parsed.TotalWords);
        Assert.True(parsed.HasSpeakerLabels);
        Assert.Equal("2", parsed.Blocks[6].Key); // block 7 keeps the raw (wrong) label
        Assert.Contains("\n\n", parsed.Blocks[3].Text); // block 4 has two paragraphs
        var stats = parsed.Speakers();
        Assert.Equal(2, stats.Count);
        Assert.Equal(0.4m, stats[0].Share);
        Assert.Equal(0.6m, stats[1].Share);
    }

    [Fact]
    public void Text_before_the_first_header_is_a_block_with_key_0()
    {
        var p = BlockParser.Parse("intro words\n\n[Speaker 1]\nHello\n");
        Assert.Equal(["0", "1"], p.Blocks.Select(b => b.Key));
        Assert.Null(p.Speakers()[0].Speaker);
    }

    [Fact]
    public void Without_any_header_every_paragraph_is_its_own_block()
    {
        var p = BlockParser.Parse("one\nline\n\ntwo\n   \nthree");
        Assert.False(p.HasSpeakerLabels);
        Assert.Equal(["one line", "two", "three"], p.Blocks.Select(b => b.Text));
        Assert.All(p.Blocks, b => Assert.Equal("0", b.Key));
    }

    [Fact]
    public void A_header_with_no_paragraph_creates_no_block_and_numbers_have_no_gaps()
    {
        var p = BlockParser.Parse("[Speaker 1]\n\n[Speaker 2]\nHi\n\n[Speaker 3]\n");
        Assert.Single(p.Blocks);
        Assert.Equal(1, p.Blocks[0].N);
        Assert.Equal("2", p.Blocks[0].Key);
    }

    [Theory]
    [InlineData("[Speaker 1] ")]
    [InlineData("[Speaker 01]")]
    [InlineData("[Speaker 0]")]
    [InlineData("[speaker 1]")]
    public void Lookalike_headers_are_ordinary_text(string line)
    {
        var p = BlockParser.Parse(line + "\nHello");
        Assert.False(p.HasSpeakerLabels);
        Assert.Single(p.Blocks);
    }

    [Fact]
    public void Crlf_lone_cr_and_a_leading_bom_are_normalised()
    {
        var p = BlockParser.Parse("﻿[Speaker 1]\r\nHello\r\nthere\r\r[Speaker 2]\rBye\r");
        Assert.Equal(["Hello there", "Bye"], p.Blocks.Select(b => b.Text));
    }

    [Fact]
    public void Share_is_rounded_half_up_on_exact_decimals()
    {
        // 1 word of 8 = 0.125 -> 0.13 (half up), 7 of 8 = 0.875 -> 0.88
        var p = BlockParser.Parse("[Speaker 1]\nA\n\n[Speaker 2]\nb c d e f g h\n");
        var s = p.Speakers();
        Assert.Equal(0.13m, s[0].Share);
        Assert.Equal(0.88m, s[1].Share);
    }

    // ── render (2.5) ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Replace_all_is_literal_left_to_right_and_non_overlapping()
    {
        Assert.Equal(("ba", 1), AttributedRenderer.ReplaceAll("aaa", "aa", "b", true));
        Assert.Equal(("x", 1), AttributedRenderer.ReplaceAll("a.b", "a.b", "x", true));
        Assert.Equal(("ab", 0), AttributedRenderer.ReplaceAll("ab", "A", "z", true));
        Assert.Equal(("zb", 1), AttributedRenderer.ReplaceAll("Ab", "a", "z", false));
        // simple case folding per code point: the sharp s does not match "ss"
        Assert.Equal(("Strasse", 0), AttributedRenderer.ReplaceAll("Strasse", "STRAßE", "x", false));
        // empty replacement deletes
        Assert.Equal(("", 1), AttributedRenderer.ReplaceAll("gone", "gone", "", true));
    }

    [Fact]
    public void A_replacement_sees_the_text_of_the_previous_rule_and_can_match_across_paragraphs()
    {
        var parsed = BlockParser.Parse("[Speaker 1]\nfirst para\n\nsecond para\n");
        var d = Decisions("""
            { "version":1,"transcript_id":"2026-12-01_0931_x","speakers":[{"speaker":"1","slug":null,"name":"A"}],
            "replacements":[{"find":"para\n\nsecond","replace":"X"},{"find":"X","replace":"Y"},{"find":"nothing","replace":"z"}],"participants":[] }
            """, parsed);
        var header = new AttributedHeader("2026-12-01_0931_x", "2026-12-01T09:31", "t", [], [], new string('0', 64), "attributed");
        var r = AttributedRenderer.Render(parsed, d, header, null);
        Assert.Contains("first Y para", r.Markdown);
        Assert.Equal([new CorrectionApplied(0, 1), new CorrectionApplied(1, 1)], r.Applied);
        Assert.Equal([2], r.Unmatched);
    }

    [Fact]
    public void Empty_blocks_add_no_paragraph_and_a_turn_left_empty_is_dropped_without_re_merging()
    {
        var parsed = BlockParser.Parse("[Speaker 1]\nA\n\n[Speaker 2]\ngone\n\n[Speaker 1]\nB\n");
        var d = Decisions("""
            { "version":1,"transcript_id":"2026-12-01_0931_x","speakers":[{"speaker":"1","slug":null,"name":"One"},{"speaker":"2","slug":null,"name":"Two"}],
            "replacements":[{"find":"gone","replace":""}],"participants":[] }
            """, parsed);
        var header = new AttributedHeader("2026-12-01_0931_x", "2026-12-01T09:31", "t", [], [], new string('0', 64), "attributed");
        var r = AttributedRenderer.Render(parsed, d, header, null);
        Assert.Equal(2, r.Turns); // One, One again: not re-merged
        Assert.Equal(2, r.Markdown.Split("**One**").Length - 1);
    }

    [Fact]
    public void Unlabelled_blocks_are_named_unknown_speaker_and_flagged()
    {
        var parsed = BlockParser.Parse("plain text\n");
        var header = new AttributedHeader("2026-12-01_0931_x", "2026-12-01T09:31", "t", [], [], new string('0', 64), "needs_review");
        var r = AttributedRenderer.Render(parsed, null, header, null);
        Assert.Contains("**Unknown speaker**", r.Markdown);
        Assert.True(r.UnmappedSpeaker);
    }

    [Fact]
    public void Frontmatter_escapes_the_title_and_unresolved_texts_as_json_strings()
    {
        var h = new AttributedHeader("2026-12-01_0931_x", "2026-12-01T09:31", "He said \"hi\" \\ é", ["a-b"], ["X \"y\""], new string('0', 64), "attributed");
        var fm = AttributedRenderer.Frontmatter(h);
        Assert.Contains("title: \"He said \\\"hi\\\" \\\\ é\"\n", fm);
        Assert.Contains("participants: [a-b]\n", fm);
        Assert.Contains("participants_unresolved: [\"X \\\"y\\\"\"]\n", fm);
    }

    private static Decisions Decisions(string json, ParsedBlocks parsed)
    {
        var problems = new V2Problems();
        var ctx = new DecisionsContext(parsed.Blocks.Count, parsed.Blocks.Select(b => b.Key).ToHashSet(), "2026-12-01T09:31", _ => true);
        var d = DecisionsFile.Parse(JsonDocument.Parse(json).RootElement, ctx, problems);
        Assert.Equal(0, problems.Count);
        return d!;
    }

    // ── decisions (2.6) ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Canonical_decisions_json_is_the_fixture_byte_for_byte()
    {
        var parsed = BlockParser.Parse(V2Fixtures.Text("raw.txt"));
        var el = V2Fixtures.Element("render.request.json").GetProperty("decisions");
        var problems = new V2Problems();
        var ctx = new DecisionsContext(12, new HashSet<string> { "1", "2" }, "2026-12-01T09:31", s => s is "marta-rinaldi" or "paolo-bianchi");
        var d = DecisionsFile.Parse(el, ctx, problems);
        Assert.Equal(0, problems.Count);
        Assert.Equal(V2Fixtures.Text("decisions.json"), DecisionsFile.Canonical(d!));
        Assert.Equal(12, parsed.Blocks.Count);
    }

    [Fact]
    public void Canonical_form_materialises_every_default_and_folds_summary_newlines()
    {
        var parsed = BlockParser.Parse("[Speaker 1]\nHi\n");
        var d = Decisions("""
            { "version":1,"transcript_id":"2026-12-01_0931_x","speakers":[{"speaker":"1","name":"A"}],"participants":["p"],
            "summary":"line one\n  line two","events":[{"kind":"note","title":"t","text":"x"}] }
            """, parsed);
        var json = DecisionsFile.Canonical(d);
        Assert.Contains("\"slug\": null", json);
        Assert.Contains("\"summary\": \"line one line two\"", json);
        Assert.Contains("\"at\": \"2026-12-01T09:31\"", json);
        Assert.Contains("\"people\": [\n        \"p\"\n      ]", json);
        Assert.Contains("\"block_overrides\": []", json);
        Assert.EndsWith("}\n", json);
        Assert.DoesNotContain("\r", json);
    }

    [Fact]
    public void Decisions_report_every_violation_with_a_path()
    {
        var parsed = BlockParser.Parse("[Speaker 1]\nHi\n");
        var problems = new V2Problems();
        var ctx = new DecisionsContext(1, new HashSet<string> { "1" }, "2026-12-01T09:31", s => s == "known");
        var el = JsonDocument.Parse("""
            { "version": 2, "transcript_id": "x", "extra": 1,
              "speakers": [ {"speaker":"9","name":"A"}, {"speaker":"1","name":""}, {"speaker":"1","name":"B"} ],
              "block_overrides": [ {"block": 5, "speaker":"1"}, {"block":1,"speaker":"zz"} ],
              "replacements": [ {"find":"","replace":"x"}, {"find":"a","replace":"b","blocks":[7]} ],
              "participants": ["nobody"], "summary": 5,
              "events": [ {"kind":"transcript","title":"t","text":"x"}, {"kind":"note","title":"","text":"x","at":"bad"} ] }
            """).RootElement;
        DecisionsFile.Parse(el, ctx, problems);
        var paths = problems.ToJson().Select(n => n!["path"]!.GetValue<string>()).ToList();
        foreach (var expected in new[] { "extra", "version", "speakers[0].speaker", "speakers[1].name", "speakers[2].speaker", "block_overrides[0].block",
                     "block_overrides[1].speaker", "replacements[0].find", "replacements[1].blocks[0]", "participants[0]", "summary",
                     "events[0].kind", "events[1].title", "events[1].at" })
            Assert.Contains(expected, paths);
        Assert.True(parsed.Blocks.Count == 1);
    }

    // ── person file (2.1) ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void Person_patch_never_rewrites_the_body_and_edits_in_place()
    {
        var text = V2Fixtures.Text("people/marta-rinaldi.md");
        var patch = new PersonPatch { LastSeen = "2026-12-01", Team = "Procurement" };
        patch.AliasesAdd.Add("M. Rinaldi");
        var (next, changes) = PersonFiles.Patch(text, patch, "2026-12-02");
        Assert.Equal(PersonFiles.BodyOf(text), PersonFiles.BodyOf(next));
        Assert.Contains("aliases: [M. Rinaldi]\n", next);
        Assert.Contains("team: Procurement\nupdated: 2026-12-02\n", next); // a missing key lands right before updated
        Assert.Contains("last_seen: 2026-12-01\n", next);
        Assert.Contains(changes, c => c.Field == "team");
    }

    [Fact]
    public void Person_patch_with_no_change_returns_the_same_bytes_and_keeps_updated()
    {
        var text = V2Fixtures.Text("people/frederic-aubert.md");
        var patch = new PersonPatch { LastSeen = "2026-11-01", Org = "Fabrikam Consulting", Tier = "dossier" };
        patch.AliasesAdd.Add("fred");           // equal to the alias Fred after folding: skipped
        patch.AliasesAdd.Add("Frédéric Aubert"); // equal to the name
        var (next, changes) = PersonFiles.Patch(text, patch, "2027-01-01");
        Assert.Equal(text, next);
        Assert.Empty(changes);
    }

    [Fact]
    public void Last_seen_only_moves_forward()
    {
        var text = V2Fixtures.Text("people/marta-rinaldi.md");
        var (back, c1) = PersonFiles.Patch(text, new PersonPatch { LastSeen = "2026-01-01" }, "2026-12-02");
        Assert.Equal(text, back);
        Assert.Empty(c1);
        var (fwd, _) = PersonFiles.Patch(text, new PersonPatch { LastSeen = "2026-12-01" }, "2026-12-02");
        Assert.Contains("last_seen: 2026-12-01", fwd);
    }

    [Fact]
    public void A_note_is_appended_once_at_the_end_of_da_ricordare()
    {
        var text = V2Fixtures.Text("people/marta-rinaldi.md");
        var patch = new PersonPatch { Note = "Prefers Monday meetings", NoteSource = "chat://claude/2026-12-02" };
        var (next, _) = PersonFiles.Patch(text, patch, "2026-12-02");
        Assert.EndsWith("## Da ricordare\n- Prefers Monday meetings *(source: chat://claude/2026-12-02)*\n", next);
        var (again, changes) = PersonFiles.Patch(next, patch, "2026-12-03");
        Assert.Equal(next, again);
        Assert.Empty(changes);
    }

    [Fact]
    public void Created_person_file_has_the_key_order_and_the_four_sections()
    {
        var patch = new PersonPatch { Org = "Acme Legal", Title = "Legal Counsel", Tier = "network", LastSeen = "2026-12-01" };
        patch.TagsAdd.Add("supplier");
        patch.AliasesAdd.Add("Chiara F.");
        var text = PersonFiles.Create("Chiara Fontana", patch, "Counsel for supplier contracts.", "chat://claude/2026-12-02", "2026-12-02");
        Assert.Equal("""
            ---
            type: person
            name: Chiara Fontana
            aliases: [Chiara F.]
            org: Acme Legal
            title: Legal Counsel
            tier: network
            tags: [supplier]
            voice: none
            last_seen: 2026-12-01
            updated: 2026-12-02
            ---

            # Chiara Fontana

            ## Chi è
            Counsel for supplier contracts.
            *(source: chat://claude/2026-12-02)*

            ## Collegamenti

            ## Timeline

            ## Da ricordare

            """.Replace("\r\n", "\n"), text);
        var rec = PersonFiles.Parse("chiara-fontana", text)!;
        Assert.Equal("Chiara Fontana", rec.Name);
        Assert.Equal(["Chiara F."], rec.Aliases);
        Assert.Equal("network", rec.Tier);
    }

    [Theory]
    [InlineData("marta-rinaldi", true)]
    [InlineData("a", true)]
    [InlineData("Marta", false)]
    [InlineData("marta--rinaldi", false)]
    [InlineData("-marta", false)]
    [InlineData("", false)]
    public void Slug_grammar(string slug, bool ok) => Assert.Equal(ok, PersonFiles.IsValidSlug(slug));

    [Fact]
    public void Slug_longer_than_60_is_invalid() => Assert.False(PersonFiles.IsValidSlug(new string('a', 61)));

    [Fact]
    public void Scalars_that_would_be_misread_are_quoted_and_round_trip()
    {
        foreach (var v in new[] { "a: b", "# c", "yes", "123", "x, y", "[z]", " pad" })
        {
            var f = FrontMatter.FormatScalar(v);
            Assert.NotEqual(v, f);
            Assert.Equal(v, FrontMatter.ParseScalar(f));
        }
        Assert.Equal("Chiara F.", FrontMatter.FormatScalar("Chiara F."));
        Assert.Equal(["a, b", "c"], FrontMatter.ParseFlowList(FrontMatter.FormatList(["a, b", "c"])));
    }

    // ── timeline (2.2) ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Event_ids_match_the_fixtures()
    {
        Assert.Equal("ev_20261201T0931_593b9625", TimelineFile.HashedEventId("decision", "2026-12-01T09:31",
            "Supplier contract signing moved to next Monday", ["paolo-bianchi", "marta-rinaldi"],
            "opencloud://cervello/transcripts/2026/2026-12-01_0931_marta-paolo/attributed.md"));
        Assert.Equal("ev_20261130T1500_bf1ec596", TimelineFile.HashedEventId("note", "2026-11-30T15:00",
            "Roadmap sync with Stig", ["silvano-moretti", "stig-keller"], "chat://claude/2026-11-30"));
        Assert.Equal("ev_2026-12-01_0931_marta-paolo", TimelineFile.TranscriptEventId("2026-12-01_0931_marta-paolo"));
    }

    [Fact]
    public void Normalisation_of_title_and_body()
    {
        Assert.Equal("a / b c", TimelineFile.NormaliseTitle("  a \u00b7  b\t c  "));
        Assert.Equal("x / y", TimelineFile.NormaliseTitle("x \u00b7 y"));
        Assert.Equal(120, TimelineFile.NormaliseTitle(new string('a', 200)).Length);
        Assert.Equal("one\ntwo\n\\### not a heading", TimelineFile.NormaliseBody("\r\n one\r\ntwo\r\n### not a heading \r\n").Replace("\n one", "\none"));
    }

    [Fact]
    public void The_fixture_month_file_round_trips_through_parse_and_the_block_renderer()
    {
        var text = V2Fixtures.Text("timeline/2026-11.md");
        var ev = Assert.Single(TimelineFile.Parse(text));
        Assert.Equal("ev_20261130T1500_bf1ec596", ev.Id);
        Assert.Equal(["silvano-moretti", "stig-keller"], ev.People);
        Assert.Equal("claude:cervello_timeline_log @ 2026-11-30T15:05", ev.Logged);
        Assert.Contains(TimelineFile.RenderBlock(ev), text);
    }

    [Fact]
    public void Upsert_inserts_in_order_without_re_serialising_and_dedupes_by_id()
    {
        var existing = V2Fixtures.Text("timeline/2026-11.md");
        var early = new TimelineEvent("ev_a", "2026-11-02T08:00", "note", "Early", [], "chat://claude/2026-11-02", "claude:cervello_timeline_log @ 2026-12-02T09:12", "first");
        var late = new TimelineEvent("ev_z", "2026-11-30T15:00", "note", "Same minute", [], "chat://claude/2026-11-30", "claude:cervello_timeline_log @ 2026-12-02T09:12", "tie broken by id");
        var (t1, a1) = TimelineFile.Upsert(existing, "2026-11", early, "2026-12-02");
        var (t2, a2) = TimelineFile.Upsert(t1, "2026-11", late, "2026-12-02");
        Assert.Equal(("created", "created"), (a1, a2));
        Assert.Equal(["ev_a", "ev_20261130T1500_bf1ec596", "ev_z"], TimelineFile.Parse(t2).Select(e => e.Id));
        Assert.Contains("updated: 2026-12-02", t2);
        Assert.Contains(existing[existing.IndexOf("### ", StringComparison.Ordinal)..].TrimEnd('\n'), t2); // the old block is spliced verbatim
        Assert.EndsWith("\n", t2);
        Assert.DoesNotContain("\n\n\n", t2);

        // same id, same content, later clock: unchanged and the old logged line stays
        var retry = early with { Logged = "claude:cervello_timeline_log @ 2027-01-01T00:00" };
        var (t3, a3) = TimelineFile.Upsert(t2, "2026-11", retry, "2027-01-01");
        Assert.Equal("unchanged", a3);
        Assert.Equal(t2, t3);
        // same id, new text: updated in place with the new logged line
        var (t4, a4) = TimelineFile.Upsert(t2, "2026-11", retry with { Text = "changed" }, "2027-01-01");
        Assert.Equal("updated", a4);
        Assert.Contains("@ 2027-01-01T00:00", t4);
        Assert.Contains("updated: 2027-01-01", t4);
        Assert.Equal(3, TimelineFile.Parse(t4).Count);
    }

    [Fact]
    public void Months_between_and_the_twelve_month_window()
    {
        Assert.Equal(["2025-12", "2026-01", "2026-02"], TimelineFile.MonthsBetween(new DateTime(2025, 12, 31), new DateTime(2026, 2, 1)));
        var w = TimelineFile.LastTwelveMonths(new DateTime(2026, 12, 2));
        Assert.Equal(12, w.Count);
        Assert.Equal("2026-01", w[0]);
        Assert.Equal("2026-12", w[^1]);
    }

    // ── sources (2.7) ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("chat://claude/2026-12-02", true)]
    [InlineData("chat://chatgpt/2026-02-28", true)]
    [InlineData("chat://other/2026-12-02", false)]
    [InlineData("chat://claude/2026-02-30", false)]
    [InlineData("chat://claude", false)]
    [InlineData("opencloud://cervello/transcripts/2026/x/attributed.md", true)]
    [InlineData("opencloud:///etc/passwd", false)]
    [InlineData("opencloud://cervello/../x", false)]
    [InlineData("opencloud://cervello/with\tspace", false)]
    [InlineData("pin://abc123 chat://claude/2026-12-02", true)]
    [InlineData("pin://abc123  chat://claude/2026-12-02", false)]
    [InlineData("rec://r1#t=10", true)]
    [InlineData("rec://r1#", false)]
    [InlineData("ftp://x/y", false)]
    [InlineData("map/people/marta-rinaldi.md", true)]
    [InlineData("../secret", false)]
    [InlineData("", false)]
    [InlineData(" chat://claude/2026-12-02", false)]
    public void Source_reference_grammar(string source, bool ok) => Assert.Equal(ok, SourceRefs.IsValid(source));

    // ── resolver details (section 5) ────────────────────────────────────────────────────────────

    [Fact]
    public void Edit_distance_is_optimal_string_alignment()
    {
        Assert.Equal(1, NameResolver.EditDistance("marta", "mrta"));
        Assert.Equal(1, NameResolver.EditDistance("marta", "matra")); // adjacent transposition
        Assert.Equal(3, NameResolver.EditDistance("ca", "abc"));      // OSA (unrestricted Damerau would give 2)
        Assert.Equal(0, NameResolver.EditDistance("x", "x"));
    }

    [Fact]
    public void A_person_without_last_seen_sorts_after_any_date_within_a_tier()
    {
        var people = new List<PersonRecord>
        {
            P("anna-b", "Anna B", null), P("anna-a", "Anna A", "2020-01-01"), P("anna-c", "Anna C", "2026-01-01"),
        };
        var r = NameResolver.Resolve(people, CoOccurrenceIndex.Empty, ["Anna"], [], 5)[0];
        Assert.Equal(["anna-c", "anna-a", "anna-b"], r.Candidates.Select(c => c.Slug));
        Assert.Equal("ambiguous", r.Resolution);
        Assert.All(r.Candidates, c => Assert.EndsWith("; 2 other candidate(s) at tier 3", c.Why));
    }

    [Fact]
    public void The_co_occurrence_bonus_never_turns_a_weak_match_into_auto_and_is_capped_at_two()
    {
        var people = new List<PersonRecord> { P("pat-x", "Pat X", "2026-01-01"), P("a", "A Aa", null), P("b", "B Bb", null), P("c", "C Cc", null) };
        var co = CoOccurrenceIndex.Build([new TimelineEvent("e", "2026-01-01T00:00", "note", "t", ["pat-x", "a", "b", "c"], "chat://claude/2026-01-01", "x", "t")]);
        var r = NameResolver.Resolve(people, co, ["Pa", "A", "B", "C"], [], 5);
        // "Pa" is only a prefix of "Pat" (tier 5, len 2 < 3 so not even that): none
        Assert.Equal("none", r[0].Resolution);
        var r2 = NameResolver.Resolve(people, co, ["Pat", "A", "B", "C"], [], 5);
        Assert.Equal("auto", r2[0].Resolution);
        Assert.Equal(95, r2[0].Candidates[0].Confidence); // 85 + 5 * min(3, 2)
    }

    [Fact]
    public void A_one_letter_query_matches_nothing_by_prefix_and_context_slugs_count_for_co_occurrence()
    {
        var people = new List<PersonRecord> { P("pat-x", "Pat X", null), P("ctx", "Ctx Person", null) };
        var co = CoOccurrenceIndex.Build([new TimelineEvent("e", "2026-01-01T00:00", "note", "t", ["pat-x", "ctx"], "chat://claude/2026-01-01", "x", "t")]);
        var r = NameResolver.Resolve(people, co, ["Pat"], ["ctx"], 5)[0];
        Assert.Equal(90, r.Candidates[0].Confidence);
        Assert.EndsWith("; co-occurs with ctx", r.Candidates[0].Why);
        Assert.Equal("none", NameResolver.Resolve(people, co, ["P"], [], 5)[0].Resolution);
    }

    private static PersonRecord P(string slug, string name, string? lastSeen) =>
        new(slug, name, [], lastSeen, null, null, null, null, null, null, null, null, "none", null);
}
