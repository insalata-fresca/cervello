using YamlDotNet.Serialization;

namespace CervelloLint;

/// <summary>
/// Splits a markdown file into YAML frontmatter (between the leading --- markers)
/// and body. Per SCHEMAS.md §2/§3 every dossier/index/timeline file carries
/// frontmatter with at least `type:` and `updated:`.
/// </summary>
public sealed record ParsedMarkdown(bool HasFrontmatter, string? RawFrontmatter, string Body, int BodyStartLine)
{
    public static ParsedMarkdown Parse(string content)
    {
        var lines = content.Replace("\r\n", "\n").Split('\n');
        if (lines.Length == 0 || lines[0].Trim() != "---")
        {
            return new ParsedMarkdown(false, null, content, 1);
        }

        var end = -1;
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                end = i;
                break;
            }
        }

        if (end < 0)
        {
            // Unterminated frontmatter block - treat whole file as body so
            // downstream frontmatter-required checks correctly flag it missing.
            return new ParsedMarkdown(false, null, content, 1);
        }

        var fm = string.Join('\n', lines[1..end]);
        var body = string.Join('\n', lines[(end + 1)..]);
        return new ParsedMarkdown(true, fm, body, end + 2);
    }
}

public sealed class FrontmatterFields
{
    public string? Type { get; set; }
    public string? Name { get; set; }
    public string? Updated { get; set; }
    public List<string>? Aliases { get; set; }
    public string? Org { get; set; }
    public string? RoleInMyWorld { get; set; }
    public List<string>? Tags { get; set; }
    public string? Voice { get; set; }
    public string? Status { get; set; }
    public List<string>? People { get; set; }
    public bool? Stub { get; set; }
    public string? Month { get; set; }
    // Optional person keys (accepted, not validated): title, team, reports_to, linkedin,
    // tier, last_seen, migrated_from.
    public string? Title { get; set; }
    public string? Team { get; set; }
    public string? ReportsTo { get; set; }
    public string? Linkedin { get; set; }
    public string? Tier { get; set; }
    public string? LastSeen { get; set; }
    public string? MigratedFrom { get; set; }

    public static FrontmatterFields? TryParse(string rawYaml)
    {
        try
        {
            var deserializer = new DeserializerBuilder()
                .IgnoreUnmatchedProperties()
                .Build();
            var dict = deserializer.Deserialize<Dictionary<string, object>>(rawYaml);
            if (dict is null)
            {
                return null;
            }

            var fields = new FrontmatterFields
            {
                Type = GetString(dict, "type"),
                Name = GetString(dict, "name"),
                Updated = GetString(dict, "updated"),
                Aliases = GetStringList(dict, "aliases"),
                Org = GetString(dict, "org"),
                RoleInMyWorld = GetString(dict, "role_in_my_world"),
                Tags = GetStringList(dict, "tags"),
                Voice = GetString(dict, "voice"),
                Status = GetString(dict, "status"),
                People = GetStringList(dict, "people"),
                Stub = GetBool(dict, "stub"),
                Month = GetString(dict, "month"),
                Title = GetString(dict, "title"),
                Team = GetString(dict, "team"),
                ReportsTo = GetString(dict, "reports_to"),
                Linkedin = GetString(dict, "linkedin"),
                Tier = GetString(dict, "tier"),
                LastSeen = GetString(dict, "last_seen"),
                MigratedFrom = GetString(dict, "migrated_from"),
            };
            return fields;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? GetString(Dictionary<string, object> dict, string key)
        => dict.TryGetValue(key, out var v) && v is not null ? v.ToString() : null;

    private static bool? GetBool(Dictionary<string, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v) || v is null)
        {
            return null;
        }

        if (v is bool b)
        {
            return b;
        }

        return bool.TryParse(v.ToString(), out var parsed) ? parsed : null;
    }

    private static List<string>? GetStringList(Dictionary<string, object> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v) || v is null)
        {
            return null;
        }

        if (v is List<object> list)
        {
            return list.Select(x => x?.ToString() ?? string.Empty).ToList();
        }

        return null;
    }
}
