using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>The <c>about</c> targets of one event of a base batch, addressed by the event's legacy key.</summary>
public sealed record EventLinks(string EventKey, IReadOnlyList<string> Targets);

/// <summary>What the link step reported: the event ids that gained at least one link, and the revision written (null when nothing was).</summary>
public sealed record LinksWritten(JsonObject? Answer, IReadOnlySet<string> GainedEvents, long? Revision)
{
    public static readonly LinksWritten None = new(null, new HashSet<string>(StringComparer.Ordinal), null);
    public bool Wrote => Revision is not null;
}

/// <summary>
/// Step 2 of every <c>/v2/</c> write that accepts <c>about</c> (contract 15.1 as amended): the base save (step 1) is exactly the batch it was before
/// 15.3, without <c>about</c>; then <see cref="IMemory.LinkAboutAsync"/> makes sure the links exist. It is stateless: no receipt, no replay; links in
/// force are skipped, the others inserted, and a resend after a retraction inserts the link again.
/// </summary>
public static class LayerLinks
{
    /// <summary>The link request for the events of <paramref name="baseBatch"/>, or null when there is no target at all.</summary>
    public static JsonObject? Request(JsonObject baseBatch, IEnumerable<EventLinks> links, bool confirm)
    {
        var merged = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var l in links)
        {
            if (l.Targets.Count == 0) continue;
            if (!merged.TryGetValue(l.EventKey, out var set)) merged[l.EventKey] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.UnionWith(l.Targets);
        }
        if (merged.Count == 0) return null;
        var arr = new JsonArray();
        foreach (var (key, targets) in merged)
        {
            var entry = new JsonObject
            {
                ["event"] = new JsonObject { ["ns"] = LayerBatches.LegacyEventNs, ["key"] = key },
                ["about"] = new JsonArray(targets.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray()),
            };
            // the document the base save registered for this event, when it has one: the link's evidence points at it too
            if (BaseOp(baseBatch, key)?["document"] is JsonObject doc) entry["document"] = doc.DeepClone();
            arr.Add(entry);
        }
        return new JsonObject
        {
            ["confirm"] = confirm,
            ["source"] = baseBatch["source"]!.DeepClone(),
            ["links"] = arr,
            ["logged_by"] = baseBatch["logged_by"]!.DeepClone(),
            ["tool"] = baseBatch["tool"]!.DeepClone(),
            ["logged_at"] = baseBatch["logged_at"]?.DeepClone(),
        };
    }

    /// <summary>Sends the link request (a no-op without one). Errors are those of the layer, content-free.</summary>
    public static async Task<LinksWritten> WriteAsync(IMemory memory, JsonObject? request, WriteContext ctx, CancellationToken ct)
    {
        if (request is null) return LinksWritten.None;
        var answer = await memory.LinkAboutAsync(request, ctx, ct).ConfigureAwait(false);
        var gained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in answer["inserted"]?.AsArray() ?? [])
            if (r?["event"]?.GetValue<string>() is { } e) gained.Add(e);
        return new LinksWritten(answer, gained, answer["written"]?.GetValue<bool>() == true ? LayerBatches.Revision(answer) : null);
    }

    /// <summary>
    /// The action of the event op at <paramref name="opIndex"/>: <c>created</c> when the base save created it in this request, <c>updated</c> when it
    /// existed and gained a link, otherwise the base answer.
    /// </summary>
    public static string ActionFor(JsonObject baseAnswer, int opIndex, LinksWritten links)
    {
        var baseAction = LayerBatches.EventAction(baseAnswer, opIndex);
        if (BornIn(baseAnswer, opIndex)) return "created";
        var ev = (baseAnswer["results"] as JsonArray) is { } rs && opIndex < rs.Count ? rs[opIndex]?["event"]?.GetValue<string>() : null;
        return ev is not null && links.GainedEvents.Contains(ev) ? "updated" : baseAction;
    }

    private static JsonObject? BaseOp(JsonObject baseBatch, string eventKey)
    {
        foreach (var op in baseBatch["operations"]!.AsArray())
            if (op?["op"]?.GetValue<string>() == "event" && op["key"]?["key"]?.GetValue<string>() == eventKey) return op as JsonObject;
        return null;
    }

    private static bool BornIn(JsonObject baseAnswer, int opIndex)
    {
        if (LayerBatches.Replayed(baseAnswer) || baseAnswer["results"] is not JsonArray results || opIndex >= results.Count || results[opIndex] is not JsonObject r) return false;
        return r["event"]?.GetValue<string>() is { } ev && r["entities"] is JsonArray born && born.Any(x => x?.GetValue<string>() == ev);
    }

    /// <summary>The <c>wrote[]</c> entry of the links change-set.</summary>
    public static JsonObject Wrote(LinksWritten w) => new()
    {
        ["path"] = "layer:change_set/" + w.Revision, ["action"] = "created", ["commit"] = null,
    };
}
