using System.Text;
using System.Text.RegularExpressions;

namespace Cervello.Enrichment.V2;

/// <summary>A person as the resolver and the routes see it: the frontmatter keys of contract 2.1.</summary>
public sealed record PersonRecord(
    string Slug,
    string Name,
    IReadOnlyList<string> Aliases,
    string? LastSeen,
    string? Org,
    string? Role,
    string? Title,
    string? Team,
    string? ReportsTo,
    string? Linkedin,
    string? Tier,
    IReadOnlyList<string>? Tags,
    string? Voice,
    string? Updated);

/// <summary>The scalar and list changes <c>people_upsert</c> may ask for (contract 6.4 step 4).</summary>
public sealed class PersonPatch
{
    public string? Org, Role, Title, Team, ReportsTo, Linkedin, Tier, LastSeen;
    public List<string> AliasesAdd { get; } = [];
    public List<string> TagsAdd { get; } = [];
    /// <summary>One bullet appended to <c>## Da ricordare</c> (text only, the source suffix is added here).</summary>
    public string? Note;
    public string? NoteSource;
}

public sealed record FieldChange(string Field, object? From, object? To);

/// <summary>
/// Person file parse / patch / create (contract 2.1). The body of an existing file is NEVER rewritten:
/// edits touch frontmatter lines in place; the single body edit is one appended bullet in
/// <c>## Da ricordare</c>.
/// </summary>
public static class PersonFiles
{
    public static readonly string[] KeyOrder =
        ["type", "name", "aliases", "org", "role_in_my_world", "title", "team", "reports_to", "linkedin", "tier", "tags", "voice", "last_seen", "updated"];

    private static readonly string[] ReadKeys =
        ["name", "aliases", "last_seen", "org", "role_in_my_world", "title", "team", "reports_to", "linkedin", "tier", "tags", "voice", "updated"];

    private static readonly Regex SlugRx = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant);
    public static bool IsValidSlug(string slug) => slug.Length is > 0 and <= 60 && SlugRx.IsMatch(slug);

    public static PersonRecord? Parse(string slug, string text)
    {
        var fm = FrontMatter.ParseLenient(text);
        if (fm is null) return null;
        // a file a YAML parser would read differently from this class (duplicate or oddly spelled keys, tab
        // indentation) is NOT read: it counts as unreadable (PeopleSnapshot.Unreadable) rather than answer a partial list
        if (fm.FindKeyProblem(ReadKeys) is not null) return null;
        var name = fm.Scalar("name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var hasTags = fm.IndexOf("tags") >= 0;
        return new PersonRecord(
            slug, name, fm.List("aliases"), Nz(fm.Scalar("last_seen")),
            Nz(fm.Scalar("org")), Nz(fm.Scalar("role_in_my_world")), Nz(fm.Scalar("title")), Nz(fm.Scalar("team")),
            Nz(fm.Scalar("reports_to")), Nz(fm.Scalar("linkedin")), Nz(fm.Scalar("tier")),
            hasTags ? fm.List("tags") : null, Nz(fm.Scalar("voice")), Nz(fm.Scalar("updated")));
    }

    private static string? Nz(string? s) => string.IsNullOrEmpty(s) ? null : s;

    /// <summary>The body of a person file: everything after the frontmatter, without the blank line that follows it.</summary>
    public static string? BodyOf(string text)
    {
        var fm = FrontMatter.ParseLenient(text);
        if (fm is null) return null;
        return fm.Rest.StartsWith('\n') ? fm.Rest[1..] : fm.Rest;
    }

    /// <summary>
    /// Apply <paramref name="patch"/> to an existing file. Returns the new text (identical to the input
    /// when nothing changes, so <c>updated</c> stays) plus the list of field changes.
    /// </summary>
    public static (string text, List<FieldChange> changes) Patch(string text, PersonPatch patch, string today)
    {
        var fm = FrontMatter.ParseLenient(text) ?? throw new InvalidOperationException("person file has no frontmatter");
        var changes = new List<FieldChange>();
        var body = fm.Rest;

        // refuse, before anything is edited, a file whose keys a YAML parser would read differently from the
        // line lookup used here (blanks before the colon, quoted key, duplicates, tab indentation)
        var touched = new List<string>();
        void Touch(bool asked, string key) { if (asked) touched.Add(key); }
        Touch(patch.Org is not null, "org"); Touch(patch.Role is not null, "role_in_my_world"); Touch(patch.Title is not null, "title");
        Touch(patch.Team is not null, "team"); Touch(patch.ReportsTo is not null, "reports_to"); Touch(patch.Linkedin is not null, "linkedin");
        Touch(patch.Tier is not null, "tier"); Touch(patch.AliasesAdd.Count > 0, "aliases"); Touch(patch.TagsAdd.Count > 0, "tags");
        Touch(patch.LastSeen is not null, "last_seen");
        if (touched.Count > 0 || patch.Note is not null)
        {
            touched.Add("updated");
            if (fm.FindKeyProblem(touched) is { } bad)
                throw V2Exception.BadRequest("invalid_field", $"{bad.Key} cannot be edited in this file; nothing was written", V2Exception.Problem(bad.Key, bad.Problem + ": edit the file by hand"));
        }

        void Scalar(string key, string? value)
        {
            if (value is null) return;
            var old = fm.Scalar(key);
            if (old == value) return;
            fm.Set(key, FrontMatter.FormatScalar(value, flow: false, key));
            changes.Add(new FieldChange(key, old, value));
        }

        // missing keys are inserted before `updated` in canonical order; present keys are edited in place.
        Scalar("org", patch.Org);
        Scalar("role_in_my_world", patch.Role);
        Scalar("title", patch.Title);
        Scalar("team", patch.Team);
        Scalar("reports_to", patch.ReportsTo);
        Scalar("linkedin", patch.Linkedin);
        Scalar("tier", patch.Tier);

        if (patch.AliasesAdd.Count > 0)
        {
            var name = fm.Scalar("name") ?? "";
            var existing = fm.List("aliases").ToList();
            var before = existing.ToList();
            var added = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal) { Fold.Slug(name) };
            foreach (var a in existing) seen.Add(Fold.Slug(a));
            foreach (var a in patch.AliasesAdd)
                if (seen.Add(Fold.Slug(a))) { existing.Add(a); added.Add(a); }
            if (added.Count > 0)
            {
                fm.AppendToList("aliases", added);
                changes.Add(new FieldChange("aliases", before, existing));
            }
        }

        if (patch.TagsAdd.Count > 0)
        {
            var existing = fm.List("tags").ToList();
            var before = existing.ToList();
            var addedTags = new List<string>();
            foreach (var t in patch.TagsAdd)
                if (!existing.Contains(t, StringComparer.Ordinal)) { existing.Add(t); addedTags.Add(t); }
            if (addedTags.Count > 0)
            {
                fm.AppendToList("tags", addedTags);
                changes.Add(new FieldChange("tags", before, existing));
            }
        }

        if (patch.LastSeen is not null)
        {
            var old = fm.Scalar("last_seen");
            if (old is null || string.CompareOrdinal(patch.LastSeen, old) > 0)
            {
                fm.Set("last_seen", patch.LastSeen);
                changes.Add(new FieldChange("last_seen", old, patch.LastSeen));
            }
        }

        if (patch.Note is not null)
        {
            var bullet = $"- {patch.Note} *(source: {patch.NoteSource})*";
            var newBody = AppendBullet(body, bullet);
            if (newBody is not null)
            {
                body = newBody;
                changes.Add(new FieldChange("note", null, patch.Note));
            }
        }

        if (changes.Count == 0) return (text, changes);

        // a file with mixed line endings cannot be rewritten without changing bytes that are not ours: refuse, write nothing
        if (fm.MixedEol)
            throw V2Exception.BadRequest("invalid_field", "the person file mixes line endings and is not edited; nothing was written",
                V2Exception.Problem("file", "mixed line endings: edit the file by hand"));
        var old2 = fm.Scalar("updated");
        fm.Set("updated", today);
        if (old2 != today) changes.Add(new FieldChange("updated", old2, today));
        return (fm.Render(body), changes);
    }

    /// <summary>Append one bullet at the end of <c>## Da ricordare</c>; null when an identical line already exists.</summary>
    internal static string? AppendBullet(string body, string bullet)
    {
        // a CRLF body keeps its line endings: every line carries a trailing CR that comparisons ignore
        var cr = body.Contains("\r\n", StringComparison.Ordinal) ? "\r" : "";
        var lines = body.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1); // trailing newline
        if (lines.Any(l => l.TrimEnd('\r') == bullet)) return null;
        var h = lines.FindIndex(l => l.TrimEnd('\r') == "## Da ricordare");
        if (h < 0)
        {
            if (lines.Count > 0 && lines[^1].TrimEnd('\r').Length != 0) lines.Add(cr);
            lines.Add("## Da ricordare" + cr);
            lines.Add(bullet + cr);
            return string.Join('\n', lines) + "\n";
        }
        var end = lines.Count;
        for (var i = h + 1; i < lines.Count; i++)
            if (lines[i].StartsWith("## ", StringComparison.Ordinal)) { end = i; break; }
        var last = h;
        for (var i = h + 1; i < end; i++) if (lines[i].Trim().Length > 0) last = i;
        lines.Insert(last + 1, bullet + cr);
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>Create a new person file (contract 2.1 key order and body grammar).</summary>
    public static string Create(string name, PersonPatch p, string? bio, string? bioSource, string today)
    {
        var sb = new StringBuilder("---\n");
        sb.Append("type: person\n");
        sb.Append("name: ").Append(FrontMatter.FormatScalar(name)).Append('\n');
        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { Fold.Slug(name) };
        foreach (var a in p.AliasesAdd) if (seen.Add(Fold.Slug(a))) aliases.Add(a);
        sb.Append("aliases: ").Append(FrontMatter.FormatList(aliases, "aliases")).Append('\n');
        Line("org", p.Org); Line("role_in_my_world", p.Role); Line("title", p.Title); Line("team", p.Team);
        Line("reports_to", p.ReportsTo); Line("linkedin", p.Linkedin);
        sb.Append("tier: ").Append(p.Tier ?? "dossier").Append('\n');
        var tags = p.TagsAdd.Distinct(StringComparer.Ordinal).ToList();
        sb.Append("tags: ").Append(FrontMatter.FormatList(tags, "tags")).Append('\n');
        sb.Append("voice: none\n");
        if (p.LastSeen is not null) sb.Append("last_seen: ").Append(p.LastSeen).Append('\n'); // a validated YYYY-MM-DD, written bare as the contract shows
        sb.Append("updated: ").Append(today).Append('\n');
        sb.Append("---\n\n");
        sb.Append("# ").Append(name).Append("\n\n");
        sb.Append("## Chi è\n");
        if (!string.IsNullOrEmpty(bio)) sb.Append(bio).Append("\n*(source: ").Append(bioSource).Append(")*\n");
        sb.Append("\n## Collegamenti\n\n## Timeline\n\n## Da ricordare\n");
        if (p.Note is not null) sb.Append("- ").Append(p.Note).Append(" *(source: ").Append(p.NoteSource).Append(")*\n");
        return sb.ToString();

        void Line(string key, string? v)
        {
            if (v is not null) sb.Append(key).Append(": ").Append(FrontMatter.FormatScalar(v)).Append('\n');
        }
    }
}
