using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Xunit;

namespace Cervello.Enrichment.Tests.V2;

/// <summary>Access to the normative Cervello v2 fixtures (copied byte for byte into the test output) and a seeded store.</summary>
public static class V2Fixtures
{
    public static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "V2Fixtures");
    public static readonly DateTime Clock = new(2026, 12, 2, 9, 12, 0, DateTimeKind.Unspecified);

    public static string Text(string rel) => File.ReadAllText(Path.Combine(Dir, rel), new UTF8Encoding(false));
    public static byte[] Bytes(string rel) => File.ReadAllBytes(Path.Combine(Dir, rel));
    public static JsonNode Json(string rel) => JsonNode.Parse(Text(rel))!;
    public static JsonElement Element(string rel) => JsonDocument.Parse(Text(rel)).RootElement.Clone();

    /// <summary>The fixture store of contract 9.1: people at map/people/, the November timeline at map/timeline/.</summary>
    public static InMemoryRepoFiles Store()
    {
        var repo = new InMemoryRepoFiles();
        foreach (var f in Directory.GetFiles(Path.Combine(Dir, "people"), "*.md"))
            repo.Seed("map/people/" + Path.GetFileName(f), File.ReadAllBytes(f));
        repo.Seed("map/timeline/2026-11.md", File.ReadAllBytes(Path.Combine(Dir, "timeline", "2026-11.md")));
        return repo;
    }

    /// <summary>The fixture store plus the state after the mode none commit (expected.none/ and the two moved people files).</summary>
    public static InMemoryRepoFiles StoreAfterNoneCommit()
    {
        var repo = Store();
        SeedTree(repo, "expected.none");
        SeedTree(repo, "expected/map/people", "map/people");
        return repo;
    }

    public static void SeedTree(InMemoryRepoFiles repo, string folder, string? mount = null)
    {
        var root = Path.Combine(Dir, folder);
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
            repo.Seed(mount is null ? rel : mount + "/" + rel, File.ReadAllBytes(f));
        }
    }

    public static V2Env Env(InMemoryRepoFiles repo) => new(repo, new FixedV2Clock(Clock));
}

/// <summary>JSON comparison of the fixture rule: parsed equality, key order and white space irrelevant, strings byte-exact.</summary>
public static class JsonAssert
{
    /// <summary>Compare; the string <c>&lt;sha&gt;</c> in <paramref name="expected"/> matches any non-empty string.</summary>
    public static void Equal(JsonNode? expected, JsonNode? actual, string path = "$")
    {
        // service output is built from CLR values; compare the wire form
        if (path == "$")
        {
            expected = expected is null ? null : JsonNode.Parse(expected.ToJsonString());
            actual = actual is null ? null : JsonNode.Parse(actual.ToJsonString());
        }
        if (expected is null || actual is null)
        {
            Assert.True(expected is null && actual is null, $"{path}: expected {Show(expected)} but was {Show(actual)}");
            return;
        }
        switch (expected)
        {
            case JsonObject eo:
                var ao = Assert.IsType<JsonObject>(actual);
                var ek = eo.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
                var ak = ao.Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal).ToList();
                Assert.True(ek.SequenceEqual(ak), $"{path}: keys differ: expected [{string.Join(",", ek)}] actual [{string.Join(",", ak)}]");
                foreach (var (k, v) in eo) Equal(v, ao[k], $"{path}.{k}");
                break;
            case JsonArray ea:
                var aa = Assert.IsType<JsonArray>(actual);
                Assert.True(ea.Count == aa.Count, $"{path}: expected {ea.Count} items but was {aa.Count}");
                for (var i = 0; i < ea.Count; i++) Equal(ea[i], aa[i], $"{path}[{i}]");
                break;
            default:
                var ev = ((JsonValue)expected).GetValue<JsonElement>();
                var av = ((JsonValue)actual).GetValue<JsonElement>();
                if (ev.ValueKind == JsonValueKind.String)
                {
                    Assert.Equal(JsonValueKind.String, av.ValueKind);
                    if (ev.GetString() == "<sha>") Assert.False(string.IsNullOrEmpty(av.GetString()), $"{path}: <sha> must be non-empty");
                    else Assert.True(ev.GetString() == av.GetString(), $"{path}: expected \"{ev.GetString()}\" but was \"{av.GetString()}\"");
                }
                else if (ev.ValueKind == JsonValueKind.Number)
                {
                    Assert.Equal(JsonValueKind.Number, av.ValueKind);
                    Assert.True(ev.GetDecimal() == av.GetDecimal(), $"{path}: expected {ev.GetRawText()} but was {av.GetRawText()}");
                }
                else Assert.True(ev.ValueKind == av.ValueKind, $"{path}: expected {ev.GetRawText()} but was {av.GetRawText()}");
                break;
        }
    }

    private static string Show(JsonNode? n) => n is null ? "null" : n.ToJsonString();
}
