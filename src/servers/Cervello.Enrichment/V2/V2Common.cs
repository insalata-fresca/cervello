using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.V2;

/// <summary>Who logged a write and when (global rules 7 and 8).</summary>
public sealed record LoggedInfo(string By, DateTime At)
{
    public string Minute => ZurichTime.Minute(At);
    public string Today => ZurichTime.Date(At);

    public static readonly string[] Interfaces = ["claude", "chatgpt", "other"];

    /// <summary>The write context handed to <see cref="IMemory.RememberAsync"/> (contract 12.2).</summary>
    public WriteContext Context(string tool) => new(By, tool, At);

    /// <summary>Reads <c>logged_by</c> (default <c>other</c>) and <c>logged_at</c> (default now).</summary>
    public static LoggedInfo Read(V2Request rq, IV2Clock clock)
    {
        var by = rq.String("logged_by", singleLine: true, maxLen: 20) ?? "other";
        if (!Interfaces.Contains(by))
            throw V2Exception.BadRequest("invalid_field", "logged_by must be claude, chatgpt or other", V2Exception.Problem("logged_by", "must be claude, chatgpt or other"));
        var atText = rq.String("logged_at", singleLine: true, maxLen: 16);
        var at = clock.NowLocal;
        if (atText is not null)
        {
            if (!V2Request.TryMinute(atText, out at))
                throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));
        }
        at = new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, 0, DateTimeKind.Unspecified);
        return new LoggedInfo(by, at);
    }
}

/// <summary>JSON building helpers for the response objects (property names are written exactly as given).</summary>
public static class V2Json
{
    /// <summary>A confidence in integer hundredths as a JSON number (<c>85</c> becomes <c>0.85</c>).</summary>
    public static JsonNode Confidence(int hundredths) => JsonValue.Create(hundredths / 100.0)!;

    public static JsonArray Strings(IEnumerable<string> items)
    {
        var a = new JsonArray();
        foreach (var s in items) a.Add(s);
        return a;
    }

    public static JsonObject Candidate(NameCandidate c) => new()
    {
        ["slug"] = c.Slug,
        ["name"] = c.Name,
        ["tier"] = c.Tier,
        ["confidence"] = Confidence(c.Confidence),
        ["why"] = c.Why,
    };

    public static JsonObject Resolution(NameResolution r, int cut = int.MaxValue)
    {
        var cands = new JsonArray();
        foreach (var c in r.Candidates.Take(cut)) cands.Add(Candidate(c));
        return new JsonObject { ["query"] = r.Query, ["resolution"] = r.Resolution, ["candidates"] = cands };
    }

    public static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Serialize(JsonNode node) => node.ToJsonString(Options);
}

/// <summary>Everything the V2 services share: the repository, the clock, the people and timeline readers.</summary>
public sealed class V2Env
{
    public IRepoFiles Repo { get; }
    public IV2Clock Clock { get; }
    public PeopleStore People { get; }
    public TimelineStore Timeline { get; }

    /// <summary>
    /// The knowledge layer, set only when <c>CERVELLO_LAYER_WRITES</c> is on (contract 9). Null = the old git behaviour,
    /// byte-identical to before: nothing in the V2 services calls <see cref="IMemory"/>.
    /// </summary>
    public IMemory? Memory { get; }

    public bool LayerWrites => Memory is not null;

    public V2Env(IRepoFiles repo, IV2Clock clock, Microsoft.Extensions.Logging.ILogger? log = null, IMemory? memory = null)
    {
        Memory = memory;
        Repo = repo ?? throw new ArgumentNullException(nameof(repo));
        Clock = clock ?? throw new ArgumentNullException(nameof(clock));
        People = new PeopleStore(repo, log);
        Timeline = new TimelineStore(repo);
    }

    public static string Commit(string route, string idOrSlug, string by) => $"cervello v2: {route} {idOrSlug} ({by})";

    /// <summary>Co-occurrence index over the 12 calendar months ending with the current month (5.6).</summary>
    public async Task<CoOccurrenceIndex> CoOccurrenceAsync(CancellationToken ct)
    {
        var events = await Timeline.EventsAsync(TimelineFile.LastTwelveMonths(Clock.NowLocal), ct).ConfigureAwait(false);
        return CoOccurrenceIndex.Build(events);
    }
}
