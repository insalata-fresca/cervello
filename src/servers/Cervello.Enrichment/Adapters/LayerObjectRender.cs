using System.Text;
using System.Text.Json.Nodes;
using static Cervello.Enrichment.Adapters.LayerMapGraph;

namespace Cervello.Enrichment.Adapters;

internal static class LayerObjectRender
{
    public static LayerObject Entity(string reference, JsonObject entity,
        IReadOnlyDictionary<string, string>? names = null, IReadOnlyDictionary<string, string>? evidenceRefs = null)
    {
        var frontmatter = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (entity["resolved"] is JsonObject resolved)
        {
            foreach (var (predicate, claims) in resolved)
                frontmatter[predicate == "alias" ? "aliases" : predicate] = string.Join(", ", Objects(claims)
                    .Select(claim => Value(claim["value"] as JsonObject, names)).Distinct(StringComparer.Ordinal));
        }
        frontmatter["name"] = ReadString(entity, "display_name") ?? reference;

        var body = new StringBuilder();
        var sources = new SortedSet<string>(StringComparer.Ordinal);
        if (entity["statements"] is JsonObject statements)
        {
            if (ReadString(entity, "kind") == "goal")
            {
                var status = Objects(statements["status"]).LastOrDefault(claim =>
                    ReadString(claim, "review") == "accepted" && ReadString(claim, "polarity") == "affirmed" &&
                    claim["retracted"] is null && claim["value"]?["text"] is JsonValue);
                if (status?["value"]?["text"] is JsonValue state)
                    frontmatter["status"] = state.GetValue<string>();
            }
            body.Append("## Statements\n");
            foreach (var (predicate, claims) in statements.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            foreach (var claim in Objects(claims))
            {
                var timeClass = (claim["time"] as JsonObject)?["class"]?.GetValue<string>();
                var description = $"{ReadString(claim, "basis")}, {ReadString(claim, "certainty")}, {timeClass}";
                var review = ReadString(claim, "review") ?? "unreviewed";
                var reviewMark = review == "accepted" ? "" : $" [{review}]";
                var retractions = claim["retracted"] is JsonObject range ? [range] : Objects(claim["retracted"]).ToArray();
                var retractionMark = retractions.Length == 0 ? "" : " [retracted: " + string.Join(", ",
                    retractions.Select(r => $"{ReadString(r, "from") ?? "open"} to {ReadString(r, "to") ?? "open"}")) + "]";
                var value = Value(claim["value"] as JsonObject, names);
                if (predicate == "note")
                    body.Append("\n### Note").Append(reviewMark).Append(retractionMark)
                        .Append(" (").Append(description).Append(")\n\n").Append(value).Append("\n\n");
                else
                {
                    var polarity = ReadString(claim, "polarity") == "negated" ? "not " : "";
                    var label = predicate == "same_as" && review != "accepted" ? "candidate identity link" : predicate;
                    body.Append("- ").Append(label).Append(reviewMark).Append(retractionMark).Append(": ").Append(polarity).Append(value)
                        .Append(" (").Append(description).Append(")\n");
                }
                foreach (var evidence in Objects(claim["evidence"]))
                    if (ReadString(evidence, "id") is { } id)
                        sources.Add(evidenceRefs?.GetValueOrDefault(id) ?? $"layer:evidence/{id}");
            }
        }
        body.Append(EventMarkdown(Objects((entity["events"] as JsonObject)?["recent"])
            .Select(ev => (ReadString(ev, "occurred_at") ?? "", ReadString(ev, "title") ?? "", (string?)null))));
        return new LayerObject(ReadString(entity, "kind")!, reference, frontmatter, body.ToString(), sources.ToArray());
    }

    public static string EventMarkdown(IEnumerable<(string Date, string Title, string? Summary)> events)
    {
        var body = new StringBuilder();
        foreach (var (date, title, summary) in events)
        {
            if (body.Length == 0) body.Append("\n## Recent events\n");
            body.Append("- ").Append(date).Append(" \u2014 ").Append(title);
            if (!string.IsNullOrEmpty(summary)) body.Append(": ").Append(summary);
            body.Append('\n');
        }
        return body.ToString();
    }

    private static string Value(JsonObject? value, IReadOnlyDictionary<string, string>? names)
    {
        if (value is null) return "";
        if (value["text"] is { } text) return text.GetValue<string>();
        if (value["entity"] is { } entity)
        {
            var id = entity.GetValue<string>();
            return names is not null && names.TryGetValue(id, out var name) && name != id ? $"{name} ({id})" : id;
        }
        if (value.ContainsKey("literal")) return value["literal"]?.ToJsonString() ?? "null";
        return value.ContainsKey("none") ? "none" : "unknown";
    }
}
