using System.Text.Json;
using System.Text.RegularExpressions;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryRewire;

/// <summary>
/// Reference resolution of contract 9.2. A person parameter is an entity id returned by <c>cervello_resolve</c>
/// (<c>^e_[0-9a-f]{32}$</c>) or, during the transition, a legacy slug looked up through <see cref="IMemory.RefToEntityAsync"/>.
/// Responses return the legacy slug when one is registered for the entity, else the <c>e_</c> id. Nothing here logs a value.
/// </summary>
public sealed class PersonRefs
{
    public static readonly Regex EntityIdRx = new("^e_[0-9a-f]{32}$", RegexOptions.CultureInvariant);
    private static readonly Regex SlugRx = new("^[a-z0-9]+(-[a-z0-9]+)*$", RegexOptions.CultureInvariant);

    private readonly IMemory _memory;
    private readonly Dictionary<string, string?> _toEntity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _toOut = new(StringComparer.Ordinal);

    public PersonRefs(IMemory memory) => _memory = memory;

    /// <summary>Grammar only: an entity id or a slug of at most 60 characters.</summary>
    public static bool HasPersonGrammar(string s) => s.Length is > 0 and <= 60 && (EntityIdRx.IsMatch(s) || SlugRx.IsMatch(s));

    public static bool IsSlug(string s) => !EntityIdRx.IsMatch(s);

    /// <summary>The entity id of a reference, or null when it is unknown (the caller answers 400 <c>unknown_person</c>).</summary>
    public async Task<string?> EntityAsync(string reference, CancellationToken ct)
    {
        if (_toEntity.TryGetValue(reference, out var hit)) return hit;
        string? id = null;
        if (HasPersonGrammar(reference))
            id = await _memory.RefToEntityAsync(reference, ct).ConfigureAwait(false);
        _toEntity[reference] = id;
        return id;
    }

    /// <summary>The set of given references that exist (used as the synchronous <c>PersonExists</c> of the decisions parser).</summary>
    public async Task<HashSet<string>> ExistingAsync(IEnumerable<string> references, CancellationToken ct)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in references.Distinct(StringComparer.Ordinal))
            if (await EntityAsync(r, ct).ConfigureAwait(false) is not null) known.Add(r);
        return known;
    }

    /// <summary>The legacy slug if one is registered for the entity, else the <c>e_</c> id.</summary>
    public async Task<string> OutAsync(string entityId, CancellationToken ct)
    {
        if (_toOut.TryGetValue(entityId, out var o)) return o;
        o = await _memory.EntityRefForOutputAsync(entityId, ct).ConfigureAwait(false);
        _toOut[entityId] = o;
        return o;
    }

    /// <summary>Every string of a JSON tree that could be a person reference, <c>about</c> arrays excepted (bounded: a pre-scan for the decisions parser).</summary>
    public static IEnumerable<string> Candidates(JsonElement? el)
    {
        if (el is null) yield break;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<JsonElement>();
        stack.Push(el.Value);
        while (stack.Count > 0 && seen.Count < 400)
        {
            var cur = stack.Pop();
            switch (cur.ValueKind)
            {
                case JsonValueKind.String:
                    var s = cur.GetString();
                    if (s is not null && HasPersonGrammar(s) && seen.Add(s)) yield return s;
                    break;
                case JsonValueKind.Array:
                    foreach (var x in cur.EnumerateArray()) stack.Push(x);
                    break;
                case JsonValueKind.Object:
                    // about refs are not people: they have their own resolver and must not use up the bound of this scan (15.3)
                    foreach (var p in cur.EnumerateObject()) if (p.Name != "about") stack.Push(p.Value);
                    break;
            }
        }
    }

    /// <summary>The 400 <c>unknown_person</c> of the old services, same shape.</summary>
    public static V2Exception UnknownPeople(IEnumerable<string> unknown) =>
        V2Exception.BadRequest("unknown_person", "some people do not exist",
            new System.Text.Json.Nodes.JsonArray(unknown.Select(s => (System.Text.Json.Nodes.JsonNode)new System.Text.Json.Nodes.JsonObject
                { ["path"] = "people", ["problem"] = "unknown person: " + s }).ToArray()));
}
