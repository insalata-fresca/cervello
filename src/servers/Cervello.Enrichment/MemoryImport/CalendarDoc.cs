using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.MemoryImport;

/// <summary>One person row of a calendar event: the organizer or an attendee (<c>Type</c> is <c>organizer</c>, <c>required</c>, <c>optional</c> or <c>resource</c>).</summary>
public sealed record CalPerson(string Email, string? Name, string Type, string Response);

/// <summary>One event of a <c>cervello-calendar/1</c> document, validated. <see cref="Original"/> is the object as read (the source record's original).</summary>
public sealed class CalEvent
{
    public int Index;
    public string Key = "", Start = "", End = "", Title = "", MyResponse = "", Series = "";
    public bool AllDay, Cancelled;
    public string? Location;
    public int AttendeeCount;
    public CalPerson? Organizer;
    public List<CalPerson> Attendees = [];
    public JsonObject Original = new();

    public DateOnly StartDay => DateOnly.ParseExact(Start[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);
    public DateOnly EndDay => DateOnly.ParseExact(End[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The organizer, then the attendees without resources and without an address, one row per address (the organizer wins).</summary>
    public List<CalPerson> Invitees()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<CalPerson>();
        if (Organizer is { } o && seen.Add(o.Email)) list.Add(o with { Type = "organizer" });
        foreach (var a in Attendees)
            if (a.Type != "resource" && seen.Add(a.Email)) list.Add(a);
        return list;
    }
}

/// <summary>
/// The input contract of <c>POST /v3/import/calendar</c>: <c>cervello-calendar/1</c>. Validation names a path, never a value
/// (400 <c>bad_calendar_doc</c>).
/// </summary>
public sealed class CalendarDoc
{
    public const string Format = "cervello-calendar/1";
    public static readonly Regex SourceLabel = new("^[a-z][a-z0-9_-]{0,39}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex KeyShape = new("^[a-z0-9][a-z0-9_-]{5,63}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly string[] MyResponses = ["accepted", "organizer", "tentativelyAccepted", "notResponded"];
    private static readonly string[] SeriesKinds = ["single", "occurrence", "modified_occurrence"];
    private static readonly string[] Types = ["required", "optional", "resource"];
    private static readonly string[] Responses = ["accepted", "tentativelyAccepted", "declined", "none", "notResponded"];

    public string Source = "";
    public string? TimeZone;
    public DateOnly GeneratedOn;
    public List<CalEvent> Events = [];

    public static V2Exception Bad(string path, string problem) => V2Exception.BadRequest("bad_calendar_doc", "the calendar document is not valid", V2Exception.Problem(path, problem));

    public static CalendarDoc Parse(JsonNode? root)
    {
        if (root is not JsonObject o) throw Bad("$", "must be an object");
        if (Str(o, "format", "format") != Format) throw Bad("format", "must be " + Format);
        var doc = new CalendarDoc { Source = Str(o, "source", "source") };
        if (!SourceLabel.IsMatch(doc.Source)) throw Bad("source", "must be a short lower-case label");
        if (o["time_zone"] is not null) doc.TimeZone = Str(o, "time_zone", "time_zone", 60);
        var gen = Str(o, "generated_at", "generated_at", 16);
        if (!ImportJson.TryDate(gen.Length >= 10 ? gen[..10] : null, out var d) || (gen.Length != 10 && !(gen.Length == 16 && gen[10] == 'T' && V2Request.TryMinute(gen, out _))))
            throw Bad("generated_at", "must be YYYY-MM-DDTHH:MM");
        doc.GeneratedOn = d;
        if (o["events"] is not JsonArray evs) throw Bad("events", "must be an array");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < evs.Count; i++)
        {
            var e = ParseEvent(evs[i], i);
            if (!keys.Add(e.Key)) throw Bad($"events[{i}].key", "duplicate event key");
            doc.Events.Add(e);
        }
        return doc;
    }

    /// <summary>An event object stored earlier as a source record's original, parsed again; null when it no longer fits the contract.</summary>
    public static CalEvent? TryParseEvent(JsonObject original)
    {
        try { return ParseEvent(original, 0); }
        catch (V2Exception) { return null; }
    }

    private static CalEvent ParseEvent(JsonNode? node, int i)
    {
        var p = $"events[{i}]";
        if (node is not JsonObject o) throw Bad(p, "must be an object");
        var e = new CalEvent { Index = i, Original = (JsonObject)o.DeepClone() };
        e.Key = Str(o, "key", p + ".key", 64);
        if (!KeyShape.IsMatch(e.Key)) throw Bad(p + ".key", "must be a plain key");
        e.AllDay = Bool(o, "all_day", p + ".all_day");
        e.Start = When(o, "start", p + ".start", e.AllDay);
        e.End = When(o, "end", p + ".end", e.AllDay);
        e.Title = o["title"] is JsonValue tv && tv.TryGetValue<string>(out var t) && t.Length <= 2000 ? t : throw Bad(p + ".title", "must be a string");
        e.Cancelled = Bool(o, "cancelled", p + ".cancelled");
        Bool(o, "private", p + ".private");
        e.MyResponse = Enum(o, "my_response", p + ".my_response", MyResponses);
        e.Series = Enum(o, "series", p + ".series", SeriesKinds);
        if (o["location"] is not null)
            e.Location = o["location"] is JsonValue lv && lv.TryGetValue<string>(out var l) && l.Length <= 500 ? l : throw Bad(p + ".location", "must be a string or null");
        e.AttendeeCount = o["attendee_count"] is JsonValue cv && cv.TryGetValue<int>(out var c) && c >= 0 ? c : throw Bad(p + ".attendee_count", "must be a non-negative integer");
        e.Organizer = o["organizer"] is null ? null : Person(o["organizer"], p + ".organizer", organizer: true);
        if (o["attendees"] is not JsonArray arr) throw Bad(p + ".attendees", "must be an array");
        for (var j = 0; j < arr.Count; j++)
            if (Person(arr[j], $"{p}.attendees[{j}]", organizer: false) is { } a) e.Attendees.Add(a);
        return e;
    }

    /// <summary>A person row; an address that is not an address, or a row without one, is simply no person (null email rows stay out, never an error).</summary>
    private static CalPerson? Person(JsonNode? n, string path, bool organizer)
    {
        if (n is not JsonObject o) throw Bad(path, "must be an object");
        string? Opt(string k) => o[k] is null ? null : o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length <= 500 ? s : throw Bad(path + "." + k, "must be a string or null");
        var name = Opt("name")?.Trim();
        var email = Opt("email")?.Trim().ToLowerInvariant();
        var type = organizer ? "organizer" : Enum(o, "type", path + ".type", Types);
        var response = organizer ? "accepted" : Enum(o, "response", path + ".response", Responses);
        if (string.IsNullOrEmpty(email) || email.Contains(' ', StringComparison.Ordinal) || !email.Contains('@', StringComparison.Ordinal) || email.Length > 320) return null;
        return new CalPerson(email, string.IsNullOrWhiteSpace(name) ? null : name, type, response);
    }

    private static string Str(JsonObject o, string k, string path, int max = 200) =>
        o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 && s.Length <= max ? s : throw Bad(path, "must be a non-empty string");

    private static bool Bool(JsonObject o, string k, string path) =>
        o[k] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : throw Bad(path, "must be a boolean");

    private static string Enum(JsonObject o, string k, string path, string[] allowed) =>
        o[k] is JsonValue v && v.TryGetValue<string>(out var s) && allowed.Contains(s) ? s : throw Bad(path, "must be one of " + string.Join(", ", allowed));

    private static string When(JsonObject o, string k, string path, bool allDay)
    {
        var s = o[k] is JsonValue v && v.TryGetValue<string>(out var t) ? t : throw Bad(path, "must be a string");
        if (allDay) return ImportJson.TryDate(s, out _) ? s : throw Bad(path, "must be YYYY-MM-DD for an all-day event");
        return s.Length == 16 && V2Request.TryMinute(s, out _) ? s : throw Bad(path, "must be YYYY-MM-DDTHH:MM");
    }
}
