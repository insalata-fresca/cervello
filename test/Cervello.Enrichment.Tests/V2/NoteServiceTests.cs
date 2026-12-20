using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>N1-note-save backend: render (pure) and commit (the only write), synthetic data only.</summary>
public sealed class NoteServiceTests
{
    private const string Id = "2026-12-02_0930_piano-di-lavoro-q1";

    private static JsonElement J(JsonNode n) => JsonDocument.Parse(n.ToJsonString()).RootElement.Clone();

    private static JsonObject RenderBody(Action<JsonObject>? tweak = null)
    {
        var o = new JsonObject
        {
            ["title"] = "Piano di lavoro Q1", ["text"] = "Contesto\r\n\r\n- punto uno\n- punto due",
            ["kind"] = "session", ["people"] = new JsonArray("stig-keller", "marta-rinaldi"),
            ["at"] = "2026-12-02T09:30", ["logged_by"] = "claude",
        };
        tweak?.Invoke(o);
        return o;
    }

    private static JsonObject CommitBody(JsonObject render, Action<JsonObject>? tweak = null)
    {
        var o = new JsonObject
        {
            ["note_id"] = render["note_id"]!.GetValue<string>(), ["content"] = render["content"]!.GetValue<string>(),
            ["title"] = "Piano di lavoro Q1", ["kind"] = "session", ["people"] = new JsonArray("stig-keller", "marta-rinaldi"),
            ["at"] = render["at"]!.GetValue<string>(), ["logged_by"] = "claude", ["tool"] = "cervello_note_save",
        };
        tweak?.Invoke(o);
        return o;
    }

    private static NoteService Svc(InMemoryRepoFiles repo) => new(V2Fixtures.Env(repo));
    private static async Task<V2Exception> Fails(Func<Task> act) => await Assert.ThrowsAsync<V2Exception>(act);

    [Fact]
    public async Task Render_is_pure_and_the_content_bytes_are_exact()
    {
        var repo = V2Fixtures.Store();
        var r = await Svc(repo).RenderAsync(J(RenderBody()), default);
        Assert.Equal(Id, r["note_id"]!.GetValue<string>());
        Assert.Equal("cervello/notes/2026/" + Id + ".md", r["path"]!.GetValue<string>());
        Assert.Equal("notes/2026/" + Id + ".md", r["index_path"]!.GetValue<string>());
        Assert.Null(r["existing"]);
        const string expected =
            "---\nid: 2026-12-02_0930_piano-di-lavoro-q1\ntype: note\nkind: session\nat: 2026-12-02T09:30\n" +
            "title: Piano di lavoro Q1\npeople: [marta-rinaldi, stig-keller]\nlogged: claude:cervello_note_save @ 2026-12-02T09:12\n" +
            "mined: false\n---\n# Piano di lavoro Q1\n\nContesto\n\n- punto uno\n- punto due\n";
        Assert.Equal(expected, r["content"]!.GetValue<string>());
        var ev = r["event"]!;
        Assert.Equal("ev_" + Id, ev["id"]!.GetValue<string>());
        Assert.Equal("opencloud://cervello/notes/2026/" + Id + ".md", ev["source"]!.GetValue<string>());
        Assert.Equal("Contesto punto uno punto due", ev["text"]!.GetValue<string>());
        Assert.Empty(repo.Writes);
    }

    [Fact]
    public async Task Render_defaults_kind_and_at_and_a_date_means_midnight()
    {
        var svc = Svc(V2Fixtures.Store());
        var r = await svc.RenderAsync(J(RenderBody(o => { o.Remove("kind"); o.Remove("at"); })), default);
        Assert.Equal("session", r["kind"]!.GetValue<string>());
        Assert.Equal("2026-12-02T09:12", r["at"]!.GetValue<string>());
        var d = await svc.RenderAsync(J(RenderBody(o => o["at"] = "2026-12-03")), default);
        Assert.StartsWith("2026-12-03_0000_", d["note_id"]!.GetValue<string>());
    }

    [Fact]
    public void Derived_summary_strips_markdown_and_cuts_at_a_word()
    {
        var s = NoteService.DeriveSummary("# Titolo\n\n> **Importante**: vedi [il link](http://x.example/a)\n- `codice` ok\n1. primo " + string.Join(' ', Enumerable.Repeat("parola", 100)));
        Assert.StartsWith("Titolo Importante: vedi il link codice ok primo parola", s);
        Assert.True(s.Length <= 400);
        Assert.EndsWith("parola", s);
        Assert.DoesNotContain("*", s);
    }

    [Fact]
    public async Task Render_reports_existing_and_whether_it_is_the_same_content()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        var r = await svc.RenderAsync(J(RenderBody()), default);
        await svc.CommitAsync(J(CommitBody(r)), default);
        var again = await svc.RenderAsync(J(RenderBody(o => o["logged_at"] = "2026-12-02T11:00")), default);
        Assert.True(again["existing"]!["same_content"]!.GetValue<bool>());   // only the logged minute differs
        var other = await svc.RenderAsync(J(RenderBody(o => o["text"] = "altro")), default);
        Assert.False(other["existing"]!["same_content"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("people", "nobody-here", "unknown_person")]
    [InlineData("kind", "decision", "kind_invalid")]
    [InlineData("at", "02.12.2026", "invalid_field")]
    [InlineData("title", "", "invalid_field")]
    [InlineData("title", "x\ny", "invalid_field")]
    public async Task Render_refuses_invalid_input(string field, string value, string code)
    {
        var body = RenderBody(o => o[field] = field == "people" ? new JsonArray(value) : value);
        var ex = await Fails(() => Svc(V2Fixtures.Store()).RenderAsync(J(body), default));
        Assert.Equal(400, ex.Status);
        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public async Task Render_refuses_a_text_over_the_limit_and_a_title_over_120_and_unknown_keys()
    {
        var svc = Svc(V2Fixtures.Store());
        var big = await Fails(() => svc.RenderAsync(J(RenderBody(o => o["text"] = new string('a', NoteService.MaxTextBytes + 1))), default));
        Assert.Equal("note_too_large", big.Code);
        // multi-byte characters count as bytes
        var wide = await Fails(() => svc.RenderAsync(J(RenderBody(o => o["text"] = new string('è', NoteService.MaxTextBytes / 2 + 1))), default));
        Assert.Equal("note_too_large", wide.Code);
        await svc.RenderAsync(J(RenderBody(o => o["text"] = new string('a', NoteService.MaxTextBytes))), default);
        Assert.Equal("invalid_field", (await Fails(() => svc.RenderAsync(J(RenderBody(o => o["title"] = new string('t', 121))), default))).Code);
        Assert.Equal("invalid_field", (await Fails(() => svc.RenderAsync(J(RenderBody(o => o["extra"] = 1)), default))).Code);
        Assert.Equal("invalid_field", (await Fails(() => svc.RenderAsync(J(RenderBody(o => o["summary"] = new string('s', 601))), default))).Code);
    }

    [Fact]
    public void Note_id_is_date_time_folded_title_and_at_most_100_characters()
    {
        Assert.Equal("2026-12-02_0930_caffe-e-citta", NoteService.BuildId("2026-12-02T09:30", "Caffè e Città!"));
        var long100 = NoteService.BuildId("2026-12-02T09:30", string.Join(' ', Enumerable.Repeat("lungo", 40)));
        Assert.True(long100.Length <= 100);
        Assert.True(TranscriptIds.IsValid(long100));
        Assert.True(TranscriptIds.IsValid(NoteService.BuildId("2026-12-02T09:30", "???")));
    }

    [Fact]
    public async Task Commit_writes_index_and_event_then_repeat_is_unchanged_with_zero_writes()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        var r = await svc.RenderAsync(J(RenderBody()), default);
        var c = await svc.CommitAsync(J(CommitBody(r)), default);
        Assert.Equal("committed", c["status"]!.GetValue<string>());
        Assert.Equal("created", c["event"]!["action"]!.GetValue<string>());
        Assert.Equal(2, repo.Writes.Count);
        Assert.Equal(r["content"]!.GetValue<string>(), repo.Text("notes/2026/" + Id + ".md"));
        var tl = repo.Text("map/timeline/2026-12.md")!;
        Assert.Contains("### 2026-12-02T09:30 · session · Piano di lavoro Q1\n- id: ev_" + Id + "\n- people: [[marta-rinaldi]] [[stig-keller]]\n- source: opencloud://cervello/notes/2026/" + Id + ".md\n- logged: claude:cervello_note_save @ 2026-12-02T09:12\n\nContesto punto uno punto due", tl);

        var again = await svc.CommitAsync(J(CommitBody(r)), default);
        Assert.Equal("unchanged", again["status"]!.GetValue<string>());
        Assert.Equal(2, repo.Writes.Count);
        // the same note a minute later (another logged minute) is also a no-op
        var later = await svc.RenderAsync(J(RenderBody(o => o["logged_at"] = "2026-12-02T10:00")), default);
        var c3 = await svc.CommitAsync(J(CommitBody(later, o => o["logged_at"] = "2026-12-02T10:00")), default);
        Assert.Equal("unchanged", c3["status"]!.GetValue<string>());
        Assert.Equal(2, repo.Writes.Count);
    }

    [Fact]
    public async Task Commit_with_a_different_content_under_the_same_id_is_a_conflict_and_writes_nothing()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        var r = await svc.RenderAsync(J(RenderBody()), default);
        await svc.CommitAsync(J(CommitBody(r)), default);
        var before = repo.Writes.Count;
        var r2 = await svc.RenderAsync(J(RenderBody(o => o["text"] = "un altro testo")), default);
        var ex = await Fails(() => svc.CommitAsync(J(CommitBody(r2)), default));
        Assert.Equal(409, ex.Status);
        Assert.Equal("id_conflict", ex.Code);
        Assert.Equal(before, repo.Writes.Count);
        Assert.Equal(r["content"]!.GetValue<string>(), repo.Text("notes/2026/" + Id + ".md"));
    }

    [Fact]
    public async Task Commit_refuses_a_mismatching_id_content_tool_or_unknown_person_before_any_write()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        var r = await svc.RenderAsync(J(RenderBody()), default);
        Assert.Equal("id_mismatch", (await Fails(() => svc.CommitAsync(J(CommitBody(r, o => o["note_id"] = "2026-12-02_0930_altro")), default))).Code);
        Assert.Equal("id_mismatch", (await Fails(() => svc.CommitAsync(J(CommitBody(r, o => o["at"] = "2026-12-02T09:31")), default))).Code);
        Assert.Equal("content_mismatch", (await Fails(() => svc.CommitAsync(J(CommitBody(r, o => o["content"] = r["content"]!.GetValue<string>() + "extra")), default))).Code);
        Assert.Equal("content_mismatch", (await Fails(() => svc.CommitAsync(J(CommitBody(r, o => o["kind"] = "note")), default))).Code);
        Assert.Equal("invalid_field", (await Fails(() => svc.CommitAsync(J(CommitBody(r, o => o["tool"] = "x")), default))).Code);
        Assert.Equal("unknown_person", (await Fails(() => svc.CommitAsync(J(CommitBody(r, o => o["people"] = new JsonArray("nobody-here"))), default))).Code);
        Assert.Empty(repo.Writes);
    }

    [Fact]
    public async Task Commit_converges_after_a_partial_write_and_never_touches_a_people_file()
    {
        var repo = V2Fixtures.Store();
        var svc = Svc(repo);
        var r = await svc.RenderAsync(J(RenderBody()), default);
        repo.FailWritesAfter = 1;                       // index lands, the timeline write fails
        var ex = await Fails(() => svc.CommitAsync(J(CommitBody(r)), default));
        Assert.Equal(502, ex.Status);
        Assert.NotNull(repo.Text("notes/2026/" + Id + ".md"));
        repo.FailWritesAfter = -1;
        var c = await svc.CommitAsync(J(CommitBody(r)), default);
        Assert.Equal("committed", c["status"]!.GetValue<string>());
        Assert.Contains("ev_" + Id, repo.Text("map/timeline/2026-12.md"));
        Assert.DoesNotContain(repo.Writes, w => w.Path.StartsWith("map/people/", StringComparison.Ordinal));
    }
}
