using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>
/// Title hints to participants through <see cref="IMemory.ResolveAsync"/> (contract 9.1, <c>cervello_transcript_open</c>).
/// Old <c>resolution: auto</c> is the top label <c>high</c>, else <c>ambiguous</c>; a candidate keeps <c>{slug, name, tier, confidence, why}</c>
/// with <c>slug</c> the entity ref (legacy slug if registered, else the <c>e_</c> id), <c>tier</c> 0, confidence 0.9 / 0.6 / 0.3.
/// </summary>
public static class LayerHints
{
    /// <summary>Two adjacent hints are one name when the pair alone resolves to exactly one candidate that matches a full name.</summary>
    private const int FullNameQuality = 90;

    public static async Task<IReadOnlyList<NameResolution>> ResolveAsync(
        IMemory memory, PersonRefs refs, IReadOnlyList<string> hints, string meetingDate, CancellationToken ct)
    {
        if (hints.Count == 0) return [];
        var singles = await ResolveTextsAsync(memory, hints, meetingDate, ct).ConfigureAwait(false);
        var pairTexts = new List<string>();
        for (var i = 0; i + 1 < hints.Count; i++) pairTexts.Add(hints[i] + " " + hints[i + 1]);
        var pairs = pairTexts.Count == 0 ? [] : await ResolveTextsAsync(memory, pairTexts, meetingDate, ct).ConfigureAwait(false);

        var results = new List<NameResolution>();
        for (var i = 0; i < hints.Count; i++)
        {
            if (i + 1 < hints.Count && pairs[i]["candidates"] is JsonArray pc && pc.Count == 1
                && (pc[0]?["signals"]?["name_quality"]?.GetValue<int>() ?? 0) >= FullNameQuality)
            {
                results.Add(await ToResolutionAsync(pairTexts[i], pairs[i], refs, ct).ConfigureAwait(false));
                i++;
                continue;
            }
            results.Add(await ToResolutionAsync(hints[i], singles[i], refs, ct).ConfigureAwait(false));
        }
        return results;
    }

    private static async Task<List<JsonObject>> ResolveTextsAsync(IMemory memory, IReadOnlyList<string> texts, string meetingDate, CancellationToken ct)
    {
        var all = new List<JsonObject>();
        for (var at = 0; at < texts.Count; at += 10)
        {
            var chunk = texts.Skip(at).Take(10).ToList();
            var req = new JsonObject
            {
                ["texts"] = V2Json.Strings(chunk), ["kind"] = "person", ["context_entities"] = new JsonArray(),
                ["meeting_date"] = meetingDate, ["limit"] = 5,
            };
            var answer = await memory.ResolveAsync(req, ct).ConfigureAwait(false);
            var results = answer["results"] as JsonArray ?? [];
            for (var i = 0; i < chunk.Count; i++)
                all.Add(i < results.Count && results[i] is JsonObject o ? o : new JsonObject { ["candidates"] = new JsonArray() });
        }
        return all;
    }

    private static async Task<NameResolution> ToResolutionAsync(string query, JsonObject result, PersonRefs refs, CancellationToken ct)
    {
        var cands = new List<NameCandidate>();
        var first = true;
        var topHigh = false;
        foreach (var c in (result["candidates"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var label = c["label"]?.GetValue<string>() ?? "low";
            if (first) { topHigh = label == "high"; first = false; }
            var entity = c["entity"]?.GetValue<string>();
            if (entity is null) continue;
            cands.Add(new NameCandidate(
                await refs.OutAsync(entity, ct).ConfigureAwait(false),
                c["display_name"]?.GetValue<string>() ?? "",
                0,
                label switch { "high" => 90, "medium" => 60, _ => 30 },
                Why(c["reasons"] as JsonArray)));
        }
        var resolution = cands.Count == 0 ? "none" : topHigh ? "auto" : "ambiguous";
        return new NameResolution(query, resolution, cands);
    }

    private static string Why(JsonArray? reasons)
    {
        if (reasons is null || reasons.Count == 0) return "no reason given";
        var parts = new List<string>();
        foreach (var r in reasons.OfType<JsonObject>())
        {
            var signal = r["signal"]?.GetValue<string>() ?? "signal";
            var detail = r["detail"] as JsonObject;
            var d = detail is null || detail.Count == 0 ? "" :
                " (" + string.Join(", ", detail.Where(p => p.Value is JsonValue).Select(p => $"{p.Key} {p.Value!.ToJsonString().Trim('"')}")) + ")";
            parts.Add(signal + (d == " ()" ? "" : d));
        }
        return string.Join("; ", parts);
    }
}
