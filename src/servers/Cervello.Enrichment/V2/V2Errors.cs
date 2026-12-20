using System.Text.Json.Nodes;

namespace Cervello.Enrichment.V2;

/// <summary>
/// A contract error (section 6.0): HTTP status, the <c>error</c> family (<c>bad_request</c>,
/// <c>not_found</c>, <c>upstream</c>), the machine <c>code</c>, a content-free <c>note</c> and optional
/// <c>details</c>. Notes and details never carry a URL, IP, port, host name or transcript text.
/// </summary>
public sealed class V2Exception : Exception
{
    public int Status { get; }
    public string Error { get; }
    public string Code { get; }
    public string Note { get; }
    public JsonNode? Details { get; }

    public V2Exception(int status, string error, string code, string note, JsonNode? details = null, Exception? inner = null)
        : base(note, inner)
    {
        Status = status; Error = error; Code = code; Note = note; Details = details;
    }

    public static V2Exception BadRequest(string code, string note, JsonNode? details = null) =>
        new(400, "bad_request", code, note, details);

    public static V2Exception NotFound(string code, string note) => new(404, "not_found", code, note);

    public static V2Exception GitUnavailable(string note = "the memory store is unavailable", JsonNode? details = null, Exception? inner = null) =>
        new(502, "upstream", "git_unavailable", note, details, inner);

    public static V2Exception Timeout() => new(504, "upstream", "timeout", "the request exceeded its time budget");

    public static V2Exception Internal(Exception? inner = null) => new(500, "upstream", "internal", "internal error", null, inner);

    /// <summary>Single-problem details list <c>[{path, problem}]</c>.</summary>
    public static JsonArray Problem(string path, string problem) =>
        new(new JsonObject { ["path"] = path, ["problem"] = problem });
}

/// <summary>Collects every violation of a validation pass so all of them are reported, not just the first.</summary>
public sealed class V2Problems
{
    private readonly JsonArray _items = [];
    public int Count => _items.Count;
    public void Add(string path, string problem) => _items.Add(new JsonObject { ["path"] = path, ["problem"] = problem });
    public JsonArray ToJson() => _items;
    public void ThrowIfAny(string code, string note)
    {
        if (_items.Count > 0) throw V2Exception.BadRequest(code, note, _items);
    }
}
