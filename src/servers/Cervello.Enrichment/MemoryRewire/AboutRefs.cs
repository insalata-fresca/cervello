using System.Text.Json;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>
/// The optional <c>about</c> list of the <c>/v2/</c> write routes (contract 15.3): each item is an <c>e_</c> id, a registered legacy person slug or a
/// registered legacy key <c>&lt;kind&gt;:&lt;stem&gt;</c> (the imports register threads as <c>thread:&lt;stem&gt;</c>), naming an entity of any kind except <c>event</c>. Unknown: 400 <c>unknown_entity</c>; an event: 400 <c>about_event</c>. Without the layer there is no entity
/// to point at, so every item is unknown. Problems carry the path only, never the given value (contract global rule 3).
/// </summary>
public static class AboutRefs
{
    public const int MaxItems = 20;
    public const int MaxLength = 160;
    private static readonly Regex KeyRx = new(@"^[a-z][a-z0-9_]{0,39}:[^\s:]{1,119}$", RegexOptions.CultureInvariant);

    /// <summary>The ref grammar of <c>about</c>: an entity id, a legacy person slug, or a legacy key <c>&lt;kind&gt;:&lt;stem&gt;</c>.</summary>
    public static bool HasGrammar(string s) => s.Length is > 0 and <= MaxLength && (PersonRefs.HasPersonGrammar(s) || KeyRx.IsMatch(s));

    /// <summary>THE one form of an <c>about</c> list: distinct, ordinal order. Used for the idempotency key and for the operation, so a reordered or repeated list is the same request.</summary>
    public static List<string> Canonical(IEnumerable<string> refs) => refs.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>The entity a single ref names (grammar, then the person slug lookup or the legacy key lookup), or null.</summary>
    /// <remarks>A qualified legacy key <c>&lt;kind&gt;:&lt;stem&gt;</c> names an entity only when that entity's kind is <c>&lt;kind&gt;</c>; a bare slug only a person.</remarks>
    public static async Task<string?> EntityAsync(IMemory memory, string reference, CancellationToken ct)
    {
        if (!HasGrammar(reference)) return null;
        var entity = await memory.RefToEntityAsync(reference, ct).ConfigureAwait(false);
        if (entity is null || PersonRefs.EntityIdRx.IsMatch(reference)) return entity;
        // a bare slug names a person only; any other kind needs its e_ id or its qualified <kind>:<stem> key
        var kind = PersonRefs.HasPersonGrammar(reference) ? "person" : reference[..reference.IndexOf(':')];
        return await memory.EntityKindAsync(entity, ct).ConfigureAwait(false) == kind ? entity : null;
    }

    /// <summary>Reads an optional string array item of a JSON object (<c>events[i].about</c>), reporting a wrong shape into <paramref name="problems"/>.</summary>
    public static List<string> Read(JsonElement item, string path, V2Problems problems)
    {
        var list = new List<string>();
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("about", out var a) || a.ValueKind == JsonValueKind.Null) return list;
        if (a.ValueKind != JsonValueKind.Array) { problems.Add(path, "must be an array"); return list; }
        var n = 0;
        foreach (var x in a.EnumerateArray())
        {
            var s = x.ValueKind == JsonValueKind.String ? x.GetString() : null;
            if (s is null || s.Length is < 1 or > MaxLength) problems.Add($"{path}[{n}]", $"must be a string of 1..{MaxLength} characters");
            else list.Add(s);
            n++;
        }
        if (n > MaxItems) problems.Add(path, $"at most {MaxItems} items");
        return list;
    }

    /// <summary>
    /// Resolves every list (keyed by its request path) to entity ids in <see cref="Canonical"/> form. Throws 400 <c>unknown_entity</c> when any item is
    /// unknown (or out of grammar), else 400 <c>about_event</c> when any item is an event.
    /// </summary>
    public static async Task<Dictionary<string, List<string>>> ResolveAsync(IMemory? memory, IReadOnlyDictionary<string, List<string>> lists, CancellationToken ct)
    {
        var unknown = new V2Problems();
        var events = new V2Problems();
        var kinds = new Dictionary<string, string?>(StringComparer.Ordinal);
        var res = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (path, given) in lists)
        {
            var ids = new List<string>();
            for (var i = 0; i < given.Count; i++)
            {
                var entity = memory is null ? null : await EntityAsync(memory, given[i], ct).ConfigureAwait(false);
                if (entity is null) { unknown.Add($"{path}[{i}]", "unknown entity"); continue; }
                if (!kinds.TryGetValue(entity, out var kind)) kinds[entity] = kind = await memory!.EntityKindAsync(entity, ct).ConfigureAwait(false);
                if (kind is null) { unknown.Add($"{path}[{i}]", "unknown entity"); continue; }
                if (kind == "event") { events.Add($"{path}[{i}]", "an event cannot be about an event"); continue; }
                ids.Add(entity);
            }
            res[path] = Canonical(ids);
        }
        unknown.ThrowIfAny("unknown_entity", "some about references do not name a known entity");
        events.ThrowIfAny("about_event", "an about reference names an event");
        return res;
    }
}
