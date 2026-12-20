using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.MemoryImport;
using Cervello.Enrichment.Tests.Rewire;
using Cervello.Enrichment.Tests.V2;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.Tests.Import;

/// <summary>The contract fixtures of the imports (invented data) and a rig: a fake layer, an in-memory repository, the fixed clock.</summary>
public sealed class ImportRig
{
    public static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "ImportFixtures");
    public static string Text(string rel) => File.ReadAllText(Path.Combine(Dir, rel), new UTF8Encoding(false));
    public static JsonObject Json(string rel) => JsonNode.Parse(Text(rel))!.AsObject();
    public static JsonElement El(JsonNode n) => JsonDocument.Parse(n.ToJsonString()).RootElement.Clone();

    public FakeMemory Mem { get; } = new();
    public InMemoryRepoFiles Repo { get; } = new();
    public IV2Clock Clock { get; } = new FixedV2Clock(V2Fixtures.Clock);

    public OrgChartImport Org => new(Mem, Repo, Clock);
    public DossierImport Dossiers => new(Mem, Repo, Clock);
    public GitEventsImport GitEvents => new(Mem, Repo, Clock);

    public void SeedTree(string repoFolder)
    {
        var root = Path.Combine(Dir, repoFolder);
        foreach (var f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
            Repo.Seed(Path.GetRelativePath(root, f).Replace('\\', '/'), File.ReadAllBytes(f));
    }

    public Task<JsonObject> RunOrg(JsonObject request) => Org.RunAsync(El(request), default);
    public Task<JsonObject> RunDossiers(JsonObject request) => Dossiers.RunAsync(El(request), default);

    /// <summary>A one-chart document with one unit <c>u1</c> under the root. Rows: (name, job, head).</summary>
    public static string Chart(string lastModified, params (string Name, string Job, bool Head)[] rows)
    {
        var members = new JsonArray();
        foreach (var (name, job, head) in rows)
            members.Add(new JsonObject { ["name"] = name, ["job"] = job, ["site"] = "VIE", ["contract"] = "permanent", ["external"] = false, ["head"] = head });
        var doc = new JsonObject
        {
            ["charts"] = new JsonArray(new JsonObject
            {
                ["id"] = "c", ["label"] = "Chart C",
                ["source"] = new JsonObject { ["last_modified"] = lastModified + "T07:00:00Z" },
                ["root"] = new JsonObject
                {
                    ["id"] = "c", ["title"] = "Chart C", ["members"] = new JsonArray(),
                    ["units"] = new JsonArray(new JsonObject { ["id"] = "u1", ["title"] = "Unit One", ["members"] = members, ["units"] = new JsonArray() }),
                },
            }),
        };
        return doc.ToJsonString();
    }

    /// <summary>Import a synthetic snapshot of <see cref="Chart"/>; the file path carries the key so snapshots can be kept apart.</summary>
    public async Task<JsonObject> Snapshot(string key, string observed, bool complete, params (string Name, string Job, bool Head)[] rows)
    {
        var path = $"org/{key}.json";
        Repo.Seed(path, Chart(observed, rows));
        return await RunOrg(new JsonObject
        {
            ["import_key"] = "snap-" + key, ["repo_path"] = path, ["observed_on"] = new JsonObject { ["c"] = observed },
            ["complete_scopes"] = complete ? new JsonArray("c") : new JsonArray(),
        });
    }

    public static JsonObject Diff(JsonObject response, int chart = 0) => response["imports"]![chart]!["source_diff"]!.AsObject();
    public static JsonObject Resolved(JsonObject response, int chart = 0) => response["imports"]![chart]!["resolved_diff"]!.AsObject();

    /// <summary>The person entity whose <c>name</c> is <paramref name="name"/> (the first, by creation).</summary>
    public IEnumerable<string> PersonsNamed(string name) =>
        Mem.Statements.Where(s => s.Predicate == "name" && s.ValueText == name && Mem.Kinds[s.Subject] == "person").Select(s => s.Subject);
}
