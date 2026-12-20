using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Xunit;

namespace Cervello.Enrichment.Tests.Import;

/// <summary>Contract 10.1 and 10.2 against the fixture snapshots and the three "tests to write" of fixtures/scenarios.md section 4. Synthetic data only.</summary>
public sealed class OrgChartImportTests
{
    private static ImportRig Seeded()
    {
        var rig = new ImportRig();
        rig.SeedTree("repo-1");
        return rig;
    }

    [Fact]
    public async Task The_first_snapshot_makes_every_row_its_own_provisional_entity_and_only_proposes_identity_links()
    {
        var rig = Seeded();
        var response = await rig.RunOrg(ImportRig.Json("import-org-1.request.json"));
        var expected = ImportRig.Json("import-org-1.response.json");

        Assert.Equal("committed", response["status"]!.GetValue<string>());
        Assert.Equal(expected["entities"]!.ToJsonString(), response["entities"]!.ToJsonString());         // 14 persons, 6 units
        Assert.Equal(2, response["candidate_links"]!.GetValue<int>());
        for (var c = 0; c < 2; c++)
        {
            Assert.Equal(expected["imports"]![c]!["scope"]!.GetValue<string>(), response["imports"]![c]!["scope"]!.GetValue<string>());
            Assert.Equal(expected["imports"]![c]!["observed_on"]!.GetValue<string>(), response["imports"]![c]!["observed_on"]!.GetValue<string>());
            Assert.Equal(expected["imports"]![c]!["complete"]!.GetValue<bool>(), response["imports"]![c]!["complete"]!.GetValue<bool>());
            Assert.Equal(expected["imports"]![c]!["source_diff"]!.ToJsonString(), ImportRig.Diff(response, c).ToJsonString());
            Assert.Equal(expected["imports"]![c]!["resolved_diff"]!.ToJsonString(), ImportRig.Resolved(response, c).ToJsonString());
        }
        // one change-set per chart, in the import shape of contract 4.7 and 10.1
        Assert.Equal(2, rig.Mem.Batches.Count);
        var alpha = rig.Mem.Batches[0].Request;
        Assert.Equal("org-2026-10-12:alpha", alpha["idempotency_key"]!.GetValue<string>());
        Assert.Equal("import", alpha["logged_by"]!.GetValue<string>());
        Assert.Equal("import.org-chart", alpha["tool"]!.GetValue<string>());
        Assert.Equal("import", rig.Mem.Batches[0].Ctx.LoggedBy);
        Assert.Equal("org_chart", alpha["import"]!["kind"]!.GetValue<string>());
        Assert.Equal("chart:alpha", alpha["import"]!["scope"]!.GetValue<string>());
        Assert.Equal("2026-10-12", alpha["import"]!["observed_on"]!.GetValue<string>());
        Assert.True(alpha["import"]!["complete"]!.GetValue<bool>());
        Assert.False(rig.Mem.Batches[1].Request["import"]!["complete"]!.GetValue<bool>());
        Assert.Equal("90a459e47341a8ed76c83e81908c6561cc8d9839562cd6b0100f8be794b2372c", alpha["import"]!["file_sha256"]!.GetValue<string>());
        Assert.Equal(10, alpha["import"]!["records"]!.AsArray().Count);                                 // 3 units and 7 member rows
        Assert.Contains(alpha["import"]!["records"]!.AsArray(), r => r!["key"]!.GetValue<string>() == "alpha|u-a1|iris valdez|0");
        Assert.Contains(alpha["import"]!["records"]!.AsArray(), r => r!["key"]!.GetValue<string>() == "alpha|unit|u-a1");

        // every member row is its own provisional entity: the two Iris Valdez rows are two entities, joined only by a PROPOSED link
        Assert.Equal(2, rig.PersonsNamed("Iris Valdez").Count());
        Assert.Equal(2, rig.PersonsNamed("Jo Marek").Count());
        var links = rig.Mem.Batches[1].Request["operations"]!.AsArray().Where(o => o!["predicate"]?.GetValue<string>() == "same_as").ToList();
        Assert.Equal(2, links.Count);
        Assert.All(links, l =>
        {
            Assert.Equal("proposed", l!["review"]!.GetValue<string>());
            Assert.Equal("tentative", l["certainty"]!.GetValue<string>());
            Assert.Equal("inferred", l["basis"]!.GetValue<string>());
            Assert.Equal("agent_inference", l["evidence"]![0]!["kind"]!.GetValue<string>());
            Assert.Equal(2, l["evidence"]![0]!["premises"]!.AsArray().Count);
            Assert.Equal("equal normalised full name", l["evidence"]![0]!["rationale"]!.GetValue<string>());
        });
        Assert.DoesNotContain(rig.Mem.Statements, s => s.Predicate == "same_as" && s.Review != "proposed");
        Assert.DoesNotContain(rig.Mem.Batches.SelectMany(b => b.Request["operations"]!.AsArray()), o => o!["op"]!.GetValue<string>() is "merge" or "review");
        // the claims are supported on the observation date only: start unknown, end last_seen D
        var member = rig.Mem.Batches[0].Request["operations"]!.AsArray().First(o => o!["predicate"]?.GetValue<string>() == "member_of")!;
        Assert.Equal("unknown", member["valid"]!["from"]!["precision"]!.GetValue<string>());
        Assert.Equal("last_seen", member["valid"]!["to"]!["precision"]!.GetValue<string>());
        Assert.Equal("2026-10-12", member["valid"]!["to"]!["date"]!.GetValue<string>());
        Assert.Equal("declared", member["basis"]!.GetValue<string>());
        Assert.Equal("source_record", member["evidence"]![0]!["kind"]!.GetValue<string>());
        // derived report lines are inferred, likely, with their premises
        var derived = rig.Mem.Batches[0].Request["operations"]!.AsArray().Where(o => o!["predicate"]?.GetValue<string>() == "reports_to").ToList();
        Assert.Equal(6, derived.Count);
        Assert.All(derived, d => { Assert.Equal("inferred", d!["basis"]!.GetValue<string>()); Assert.Equal("likely", d["certainty"]!.GetValue<string>()); });
        // the operator is the entity of Tomas Berg (T3)
        var self = rig.Mem.Statements.Single(s => s.Predicate == "self");
        Assert.Equal(response["operator"]!.GetValue<string>(), self.Subject);
        Assert.Equal("Tomas Berg", rig.Mem.Of(self.Subject, "name").Single().ValueText);
        Assert.Equal("decision T3: the operator is this entity", self.Evidence[0].Ev["wording"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_second_snapshot_matches_by_unit_and_name_and_ends_memberships_only_where_declared_complete()
    {
        var rig = Seeded();
        await rig.RunOrg(ImportRig.Json("import-org-1.request.json"));
        var headBefore = await rig.Mem.HeadAsync(default);
        rig.SeedTree("repo-2");
        var response = await rig.RunOrg(ImportRig.Json("import-org-2.request.json"));
        var expected = ImportRig.Json("import-org-2.response.json");

        Assert.Equal("committed", response["status"]!.GetValue<string>());
        Assert.Equal(expected["entities"]!.ToJsonString(), response["entities"]!.ToJsonString());         // one new person
        Assert.Equal(0, response["candidate_links"]!.GetValue<int>());
        Assert.Null(response["operator"]);
        for (var c = 0; c < 2; c++)
        {
            Assert.Equal(expected["imports"]![c]!["observed_on"]!.GetValue<string>(), response["imports"]![c]!["observed_on"]!.GetValue<string>());
            Assert.Equal(expected["imports"]![c]!["source_diff"]!.ToJsonString(), ImportRig.Diff(response, c).ToJsonString());
            Assert.Equal(expected["imports"]![c]!["resolved_diff"]!.ToJsonString(), ImportRig.Resolved(response, c).ToJsonString());
        }
        Assert.Equal(headBefore + 2, await rig.Mem.HeadAsync(default));

        var noor = rig.PersonsNamed("Noor Fenwick").Single();
        var jobs = rig.Mem.Of(noor, "job_title").OrderBy(s => s.Revision).ToList();
        Assert.Equal(2, jobs.Count);
        Assert.Equal("Analyst", jobs[0].ValueText);
        Assert.Single(jobs[0].Retractions);
        Assert.Equal(new DateOnly(2026, 11, 20), jobs[0].Retractions[0].From);
        Assert.Null(jobs[0].Retractions[0].To);                                                          // [2026-11-20, infinity)
        Assert.Equal("Senior Analyst", jobs[1].ValueText);
        Assert.Equal("2026-10-13..2026-11-20", jobs[1].Vf);                                              // approx window after the previous COMPLETE import
        Assert.Equal(new DateOnly(2026, 11, 20), jobs[1].Vt);

        // Tomas Lindqvist (alpha is complete): his claims end on the observation date, his name stays
        var tomas = rig.PersonsNamed("Tomas Lindqvist").Single();
        foreach (var p in new[] { "member_of", "job_title", "site", "contract_kind", "is_external", "reports_to" })
            Assert.Equal(new DateOnly(2026, 11, 20), Assert.Single(rig.Mem.Of(tomas, p)).Retractions.Single().From);
        Assert.Empty(rig.Mem.Of(tomas, "name").Single().Retractions);

        // Lea Abate is absent from beta, which is NOT complete: removed in the diff, nothing ended
        var lea = rig.PersonsNamed("Lea Abate").Single();
        Assert.All(rig.Mem.Statements.Where(s => s.Subject == lea), s => Assert.Empty(s.Retractions));

        // a re-run of the same key answers unchanged and writes nothing
        var statements = rig.Mem.Statements.Count;
        var again = await rig.RunOrg(ImportRig.Json("import-org-2.request.json"));
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(statements, rig.Mem.Statements.Count);
    }

    [Fact]
    public async Task Homonym_rows_reordered_or_swapped_between_snapshots_change_nothing()
    {
        var rig = new ImportRig();
        var x = ("Jo Marek", "Operator", false); var y = ("Jo Marek", "Analyst", false); var lead = ("Dario Lenz", "Lead", true);
        await rig.Snapshot("s1", "2026-10-01", true, lead, x, y);
        var jo = rig.PersonsNamed("Jo Marek").ToList();
        Assert.Equal(2, jo.Count);
        var retractedBefore = rig.Mem.Statements.Count(s => s.Retractions.Count > 0);
        var statementsBefore = rig.Mem.Statements.Count;

        // the same two rows, the other way round: the record keys are ranked by content, never by source order
        var second = await rig.Snapshot("s2", "2026-10-15", true, y, lead, x);
        Assert.Equal(0, ImportRig.Diff(second)["ambiguous"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Diff(second)["changed"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Diff(second)["removed"]!.GetValue<int>());
        Assert.Equal(3, ImportRig.Diff(second)["unchanged"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Resolved(second)["retractions_added"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Resolved(second)["statements_added"]!.GetValue<int>());
        Assert.Equal(statementsBefore, rig.Mem.Statements.Count);
        Assert.Equal(retractedBefore, rig.Mem.Statements.Count(s => s.Retractions.Count > 0));
        Assert.Equal(jo, rig.PersonsNamed("Jo Marek").ToList());
    }

    [Fact]
    public async Task Homonym_rows_that_cannot_be_told_apart_are_ambiguous_and_nothing_is_ended()
    {
        var rig = new ImportRig();
        await rig.Snapshot("s1", "2026-10-01", true, ("Jo Marek", "Operator", false), ("Jo Marek", "Analyst", false));
        // both rows changed at once: which old row is which new row cannot be known
        var second = await rig.Snapshot("s2", "2026-10-15", true, ("Jo Marek", "Planner", false), ("Jo Marek", "Auditor", false));
        Assert.Equal(2, ImportRig.Diff(second)["ambiguous"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Diff(second)["removed"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Resolved(second)["retractions_added"]!.GetValue<int>());
        Assert.Empty(rig.Mem.Statements.Where(s => s.Retractions.Count > 0));
        Assert.Equal(4, rig.PersonsNamed("Jo Marek").Count());                                           // the new rows are new occurrences
        Assert.True(ImportRig.Resolved(second)["candidate_links_added"]!.GetValue<int>() >= 4);          // each new one proposed against the old ones
    }

    [Fact]
    public async Task A_member_seen_then_omitted_by_an_incomplete_snapshot_ends_only_at_the_complete_one()
    {
        var rig = new ImportRig();
        var keep = ("Dario Lenz", "Lead", true); var q = ("Quinn Hale", "Analyst", false);
        await rig.Snapshot("d1", "2026-10-01", true, keep, q);
        var d2 = await rig.Snapshot("d2", "2026-10-15", false, keep);                                    // omits Quinn, NOT complete
        Assert.Equal(1, ImportRig.Diff(d2)["removed"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Resolved(d2)["retractions_added"]!.GetValue<int>());
        var quinn = rig.PersonsNamed("Quinn Hale").Single();
        Assert.All(rig.Mem.Statements.Where(s => s.Subject == quinn), s => Assert.Empty(s.Retractions));

        var d3 = await rig.Snapshot("d3", "2026-11-01", true, keep);                                     // omits Quinn, complete: the D1 claim ends at D3
        Assert.Equal(1, ImportRig.Diff(d3)["removed"]!.GetValue<int>());
        var member = Assert.Single(rig.Mem.Of(quinn, "member_of"));
        var r = Assert.Single(member.Retractions);
        Assert.Equal(new DateOnly(2026, 11, 1), r.From);
        Assert.Null(r.To);
        Assert.Equal(new DateOnly(2026, 10, 1), member.Vt);                                              // the claim itself still says last_seen D1
        Assert.Empty(rig.Mem.Of(quinn, "name").Single().Retractions);

        // a fourth snapshot that also omits him ends nothing again: his row no longer carries support
        var d4 = await rig.Snapshot("d4", "2026-11-15", true, keep);
        Assert.Equal(0, ImportRig.Diff(d4)["removed"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Resolved(d4)["retractions_added"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_snapshot_that_arrives_late_changes_no_existing_statement_and_its_removals_end_at_the_later_observation()
    {
        var rig = new ImportRig();
        var keep = ("Dario Lenz", "Lead", true); var q = ("Quinn Hale", "Analyst", false);
        await rig.Snapshot("l1", "2026-10-01", true, keep, q);
        await rig.Snapshot("l3", "2026-12-01", true, keep, q);                                           // already imported, later
        var quinn = rig.PersonsNamed("Quinn Hale").Single();
        var before = rig.Mem.Statements.Select(s => (s.Id, s.Value, s.Vt, s.Vf, s.Retractions.Count)).ToList();

        var late = await rig.Snapshot("l2", "2026-11-01", true, keep);                                   // omits Quinn, observed between the two
        Assert.Equal(1, ImportRig.Diff(late)["removed"]!.GetValue<int>());
        Assert.Equal(0, ImportRig.Resolved(late)["statements_added"]!.GetValue<int>());                  // no existing statement changed, none added
        var after = rig.Mem.Statements.Select(s => (s.Id, s.Value, s.Vt, s.Vf, s.Retractions.Count)).ToList();
        Assert.Equal(before.Count, after.Count);
        var member = Assert.Single(rig.Mem.Of(quinn, "member_of"));
        var r = Assert.Single(member.Retractions);
        Assert.Equal(new DateOnly(2026, 11, 1), r.From);
        Assert.Equal(new DateOnly(2026, 12, 1), r.To);                                                   // [D2, D3): the later observation stands
    }

    [Fact]
    public async Task A_dry_run_validates_without_writing_and_a_bad_request_writes_nothing()
    {
        var rig = Seeded();
        var req = ImportRig.Json("import-org-1.request.json");
        req["dry_run"] = true;
        var dry = await rig.RunOrg(req);
        Assert.Equal("dry_run", dry["status"]!.GetValue<string>());
        Assert.Empty(rig.Mem.Statements);
        Assert.All(rig.Mem.Batches, b => Assert.False(b.Request["confirm"]!.GetValue<bool>()));

        var rig2 = Seeded();
        var wrongSha = ImportRig.Json("import-org-1.request.json");
        wrongSha["expected_sha256"] = new string('0', 64);
        Assert.Equal("sha_mismatch", (await Assert.ThrowsAsync<V2Exception>(() => rig2.RunOrg(wrongSha))).Code);
        var absent = ImportRig.Json("import-org-1.request.json");
        absent["repo_path"] = "org/missing.json";
        var nf = await Assert.ThrowsAsync<V2Exception>(() => rig2.RunOrg(absent));
        Assert.Equal(404, nf.Status);
        var badOp = ImportRig.Json("import-org-1.request.json");
        badOp["operator"]!["name"] = "Nobody At All";
        Assert.Equal("operator_not_found", (await Assert.ThrowsAsync<V2Exception>(() => rig2.RunOrg(badOp))).Code);
        var unknownKey = ImportRig.Json("import-org-1.request.json");
        unknownKey["surprise"] = 1;
        Assert.Equal("invalid_field", (await Assert.ThrowsAsync<V2Exception>(() => rig2.RunOrg(unknownKey))).Code);
        Assert.Empty(rig2.Mem.Batches);
    }

    [Fact]
    public async Task Errors_name_a_path_and_never_a_value()
    {
        var rig = new ImportRig();
        rig.Repo.Seed("org/bad.json", """{"charts":[{"id":"c","root":{"id":"r","title":"Secret Title","members":[{"job":"Secret Job"}],"units":[]}}]}""");
        var ex = await Assert.ThrowsAsync<V2Exception>(() => rig.RunOrg(new JsonObject { ["import_key"] = "bad-1", ["repo_path"] = "org/bad.json" }));
        Assert.Equal("bad_chart_doc", ex.Code);
        var shown = ex.Note + ex.Details!.ToJsonString();
        Assert.DoesNotContain("Secret", shown);
        Assert.Contains("charts[0]", shown);
        Assert.Empty(rig.Mem.Batches);
    }
}
