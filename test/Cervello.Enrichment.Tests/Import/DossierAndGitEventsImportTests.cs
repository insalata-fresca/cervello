using System.Text.Json.Nodes;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Import;

/// <summary>Contract 10.3 (dossiers: the body is kept, not read) and 9.5 (events already in git). Synthetic data only.</summary>
public sealed class DossierAndGitEventsImportTests
{
    private static async Task<ImportRig> AfterOrgChart()
    {
        var rig = new ImportRig();
        rig.SeedTree("repo-1");
        await rig.RunOrg(ImportRig.Json("import-org-1.request.json"));
        return rig;
    }

    [Fact]
    public async Task Dossiers_keep_each_body_section_verbatim_as_one_note_and_interpret_nothing()
    {
        var rig = await AfterOrgChart();
        var response = await rig.RunDossiers(ImportRig.Json("import-dossiers.request.json"));
        var expected = ImportRig.Json("import-dossiers.response.json");
        Assert.Equal("committed", response["status"]!.GetValue<string>());
        Assert.Equal(expected["files"]!.GetValue<int>(), response["files"]!.GetValue<int>());
        Assert.Equal(expected["entities"]!.GetValue<int>(), response["entities"]!.GetValue<int>());
        Assert.Equal(expected["statements"]!.GetValue<int>(), response["statements"]!.GetValue<int>());           // 17
        Assert.Equal(expected["candidate_links"]!.GetValue<int>(), response["candidate_links"]!.GetValue<int>());   // 2
        Assert.Empty(response["skipped"]!.AsArray());

        var batch = rig.Mem.Batches[^1];
        var b = batch.Request;
        Assert.Equal("dossiers-2026-12-02", b["idempotency_key"]!.GetValue<string>());
        Assert.Equal("import.dossiers", b["tool"]!.GetValue<string>());
        Assert.Equal("import", b["logged_by"]!.GetValue<string>());
        Assert.Equal("dossiers", b["import"]!["scope"]!.GetValue<string>());
        Assert.False(b["import"]!["complete"]!.GetValue<bool>());
        var ops = b["operations"]!.AsArray();

        // the body: one note per `## ` section, the text verbatim, an empty section writes nothing
        var notes = ops.Where(o => o!["predicate"]?.GetValue<string>() == "note").ToList();
        Assert.Equal(5, notes.Count);                                                                           // 3 + 2 (the empty Timeline writes nothing)
        var chi = notes.Single(n => n!["qualifiers"]!["section"]!.GetValue<string>() == "chi_e" && n["evidence"]![0]!["record_key"]!.GetValue<string>() == "dossier:iris-valdez:chi_e");
        Assert.Equal("Invented sentence one about the person.", chi!["value"]!["text"]!.GetValue<string>());
        Assert.Equal("dossier", chi["qualifiers"]!["scope"]!.GetValue<string>());
        Assert.DoesNotContain(notes, n => n!["qualifiers"]!["section"]!.GetValue<string>() == "timeline");
        Assert.Contains(notes, n => n!["qualifiers"]!["section"]!.GetValue<string>() == "da_ricordare" && n["value"]!["text"]!.GetValue<string>() == "Prefers invented written briefs.");
        // nothing of the body became another predicate: the frontmatter and the notes are all there is
        var predicates = ops.Select(o => o!["predicate"]?.GetValue<string>()).Where(p => p is not null).Distinct().OrderBy(p => p, StringComparer.Ordinal).ToList();
        Assert.Equal(new[] { "alias", "dossier.org", "dossier.role_in_my_world", "dossier.tag", "dossier.tier", "name", "note", "same_as" }, predicates);
        Assert.DoesNotContain(ops, o => o!["op"]!.GetValue<string>() == "event");
        // frontmatter: tier is a literal, `updated` bounds the claim, evidence is the source record
        var tier = ops.First(o => o!["predicate"]?.GetValue<string>() == "dossier.tier" && o["evidence"]![0]!["record_key"]!.GetValue<string>() == "dossier:iris-valdez:front")!;
        Assert.Equal(2, tier["value"]!["literal"]!.GetValue<long>());
        Assert.Equal("2026-09-30", tier["valid"]!["to"]!["date"]!.GetValue<string>());
        Assert.Equal("dossier:iris-valdez:front", tier["evidence"]![0]!["record_key"]!.GetValue<string>());
        var records = b["import"]!["records"]!.AsArray();
        Assert.Contains(records, r => r!["key"]!.GetValue<string>() == "dossier:iris-valdez:front" && r["original"]!["migrated_from"]!.GetValue<string>() == "legacy/invented-note-1");
        var section = records.First(r => r!["key"]!.GetValue<string>() == "dossier:iris-valdez:collegamenti")!;
        Assert.Equal(new[] { "path", "sha256", "migrated_from", "section" }.OrderBy(x => x), ((JsonObject)section["original"]!).Select(p => p.Key).OrderBy(x => x));
        // the entity is registered under its dossier key AND its legacy slug (9.2), not provisional
        Assert.True(rig.Mem.Keys.ContainsKey(("dossier", "iris-valdez")));
        Assert.Equal(rig.Mem.Keys[("dossier", "iris-valdez")], rig.Mem.Keys[("slug", "iris-valdez")]);

        // equal names only PROPOSE: the Iris dossier against both Iris Valdez occurrences; nothing accepted
        var links = ops.Where(o => o!["predicate"]?.GetValue<string>() == "same_as").ToList();
        Assert.Equal(2, links.Count);
        Assert.All(links, l => { Assert.Equal("proposed", l!["review"]!.GetValue<string>()); Assert.Equal("tentative", l["certainty"]!.GetValue<string>()); });
        Assert.Equal(2, links.Select(l => l!["object"]!.GetValue<string>()).Distinct().Count());
        Assert.Empty(rig.Mem.Statements.Where(s => s.Predicate == "same_as" && s.Review == "accepted"));

        // a second run with the same key repeats the batch and answers unchanged; with another key nothing new is written
        var statements = rig.Mem.Statements.Count;
        var again = await rig.RunDossiers(ImportRig.Json("import-dossiers.request.json"));
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(statements, rig.Mem.Statements.Count);
        var other = ImportRig.Json("import-dossiers.request.json");
        other["import_key"] = "dossiers-2026-12-03";
        await rig.RunDossiers(other);
        Assert.Equal(statements, rig.Mem.Statements.Count);
    }

    [Fact]
    public async Task A_file_that_does_not_parse_is_skipped_by_code_without_its_content()
    {
        var rig = new ImportRig();
        rig.SeedTree("repo-1");
        rig.Repo.Seed("map/people/secret-broken.md", "no frontmatter at all, SECRET WORDS\n");
        var response = await rig.RunDossiers(ImportRig.Json("import-dossiers.request.json"));
        var skipped = Assert.Single(response["skipped"]!.AsArray())!;
        Assert.Equal("map/people/secret-broken.md", skipped["path"]!.GetValue<string>());
        Assert.Equal("unparsable", skipped["code"]!.GetValue<string>());
        Assert.DoesNotContain("SECRET WORDS", response.ToJsonString());
        Assert.Equal(2, response["files"]!.GetValue<int>());

        var missing = ImportRig.Json("import-dossiers.request.json");
        missing["repo_dir"] = "map/nowhere";
        Assert.Equal(404, (await Assert.ThrowsAsync<V2Exception>(() => rig.RunDossiers(missing))).Status);
    }

    private static string MonthFile(string month, params TimelineEvent[] events) =>
        TimelineFile.NewFile(month, "2026-12-01", events.Select(TimelineFile.RenderBlock));

    [Fact]
    public async Task Git_events_become_events_with_unresolved_mentions_and_never_guess_a_person()
    {
        var rig = await AfterOrgChart();
        await rig.RunDossiers(ImportRig.Json("import-dossiers.request.json"));       // registers the slugs iris-valdez and fred-okoye
        rig.Repo.Seed("map/timeline/2026-10.md", MonthFile("2026-10",
            new TimelineEvent("ev_20261005T0900_aaaaaaaa", "2026-10-05T09:00", "decision", "First", ["iris-valdez"], "chat://claude/2026-10-05 rec://r1", "claude:cervello_timeline_log @ 2026-10-05T09:01", "Body one.")));
        rig.Repo.Seed("map/timeline/2026-11.md", MonthFile("2026-11",
            new TimelineEvent("ev_20261110T1000_bbbbbbbb", "2026-11-10T10:00", "note", "Second", ["fred-okoye", "iris-valdez"], "chat://claude/2026-11-10", "claude:cervello_timeline_log @ 2026-11-10T10:01", "Body two."),
            new TimelineEvent("ev_20261111T1100_cccccccc", "2026-11-11T11:00", "event", "Third", ["someone-unknown"], "gmail://thread1", "claude:cervello_timeline_log @ 2026-11-11T11:01", "Body three.")));

        var response = await rig.GitEvents.RunAsync(new DateOnly(2026, 12, 2), V2Fixtures.Clock, default);
        Assert.Equal("committed", response["status"]!.GetValue<string>());
        Assert.Equal(3, response["counts"]!["events"]!.GetValue<int>());
        Assert.Equal(3, response["counts"]!["participants"]!.GetValue<int>());
        Assert.Equal(1, response["counts"]!["mentions"]!.GetValue<int>());

        var b = rig.Mem.Batches[^1].Request;
        Assert.Equal("git-events-2026-12-02", b["idempotency_key"]!.GetValue<string>());
        Assert.Equal("git:map/timeline", b["import"]!["scope"]!.GetValue<string>());
        Assert.False(b["import"]!["complete"]!.GetValue<bool>());
        Assert.Equal("2026-12-02", b["import"]!["observed_on"]!.GetValue<string>());
        var ops = b["operations"]!.AsArray();
        Assert.Equal(3, ops.Count);
        Assert.All(ops, o => Assert.Equal("event", o!["op"]!.GetValue<string>()));
        Assert.Equal("ev_20261110T1000_bbbbbbbb", ops[1]!["key"]!["key"]!.GetValue<string>());
        Assert.Equal("legacy_event", ops[1]!["key"]!["ns"]!.GetValue<string>());
        // a slug registered by the dossier import maps to ITS entity; an unknown slug stays a mention carrying the slug as written
        Assert.Equal(rig.Mem.Keys[("slug", "fred-okoye")], ops[1]!["participants"]![0]!.GetValue<string>());
        Assert.Equal(rig.Mem.Keys[("slug", "iris-valdez")], ops[1]!["participants"]![1]!.GetValue<string>());
        Assert.Equal("someone-unknown", ops[2]!["participants"]![0]!["text"]!.GetValue<string>());
        Assert.Equal("Body two.", ops[1]!["summary"]!.GetValue<string>());
        Assert.Equal("source_record", ops[1]!["evidence"]![0]!["kind"]!.GetValue<string>());
        Assert.DoesNotContain(ops[1]!["evidence"]!.AsArray(), e => e!["kind"]!.GetValue<string>() == "reference");     // chat ref: no pointer
        Assert.Contains(ops[2]!["evidence"]!.AsArray(), e => e!["kind"]!.GetValue<string>() == "reference" && e["ref"]!.GetValue<string>() == "gmail://thread1");
        // the slug maps to the DOSSIER entity, never silently to one of the two chart occurrences of that name
        Assert.DoesNotContain(rig.PersonsNamed("Iris Valdez").Where(p => rig.Mem.Statements.Any(s => s.Subject == p && s.Predicate == "member_of")), p => p == rig.Mem.Keys[("slug", "iris-valdez")]);

        // running again, the same day: the same key, written once; another day: the same events exist, no statement is added
        var statements = rig.Mem.Statements.Count;
        var same = await rig.GitEvents.RunAsync(new DateOnly(2026, 12, 2), V2Fixtures.Clock, default);
        Assert.Equal("unchanged", same["status"]!.GetValue<string>());
        var later = await rig.GitEvents.RunAsync(new DateOnly(2026, 12, 3), V2Fixtures.Clock, default);
        Assert.Equal("committed", later["status"]!.GetValue<string>());
        Assert.Equal(statements, rig.Mem.Statements.Count);
    }
}
