using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Cervello.Enrichment.Domain;

/// <summary>
/// One bounded page of the pending open-points queue.
///
/// <para><b>Why this type exists.</b> <c>cervello_open_points_list</c> had no bound of any kind -
/// not a high default, no parameter at all - and the queue grows monotonically as the enrichment
/// pipeline escalates questions. One live call returned 806,028 characters, which is enough to
/// force a context compaction on the caller and make everything it says afterwards rest on a lossy
/// summary. A queue that gets worse on its own every day cannot be an unbounded read.</para>
///
/// <para><b>Total is not optional.</b> A page without a total is indistinguishable from a complete
/// list to the caller: 20 of 20 and 20 of 900 look identical, so the model reports a partial view
/// as the whole queue with the same confidence either way. <see cref="Total"/> is always the full
/// filtered count, never the page length.</para>
/// </summary>
/// <param name="Items">This page's points, in queue order (oldest first).</param>
/// <param name="NextCursor">
/// Opaque cursor for the next page, or <c>null</c> when this page is the end of the queue. Absence
/// is the end-of-collection signal, per MCP's pagination model.
/// </param>
/// <param name="Total">The total number of pending points matching the filters, ignoring paging.</param>
public sealed record OpenPointPage(
    IReadOnlyList<OpenPoint> Items,
    string? NextCursor,
    int Total);

/// <summary>
/// Encodes and decodes the opaque cursor for <see cref="OpenPointPage"/>: the
/// <c>(CreatedAt, PointId)</c> of the last item already returned.
///
/// <para>Keyset, not offset. An offset cursor over a queue that is concurrently enqueued and
/// resolved silently skips and repeats rows; a keyset resumes at an exact position in a total
/// order, so a row inserted behind the cursor cannot displace the page boundary.</para>
///
/// <para>The encoding is base64url over <c>&lt;unix-ms&gt;|&lt;point-id&gt;</c>. It is opaque BY
/// CONTRACT - callers must pass it back verbatim and must not parse it. It is deliberately not
/// encrypted or signed: it carries no secret (a point id the caller was just shown, and a
/// timestamp), and signing it would buy nothing while making a restart invalidate every
/// in-flight cursor.</para>
/// </summary>
public static class OpenPointCursor
{
    /// <summary>Encode the position of <paramref name="last"/> as an opaque resume token.</summary>
    public static string Encode(OpenPoint last)
    {
        ArgumentNullException.ThrowIfNull(last);
        var ms = (last.CreatedAt ?? DateTimeOffset.UnixEpoch).ToUnixTimeMilliseconds();
        var raw = $"{ms.ToString(CultureInfo.InvariantCulture)}|{last.PointId}";
        return ToBase64Url(Encoding.UTF8.GetBytes(raw));
    }

    /// <summary>
    /// Decode a cursor. Returns false for anything malformed - a garbled cursor must be a clean
    /// <c>invalid_cursor</c> rejection, never a silent restart from the top of the queue, which
    /// would look to the caller like a successful page and quietly re-serve rows it already had.
    /// </summary>
    public static bool TryDecode(string? cursor, out DateTimeOffset createdAt, out string pointId)
    {
        createdAt = default;
        pointId = "";
        if (string.IsNullOrWhiteSpace(cursor)) return false;

        byte[] bytes;
        try { bytes = FromBase64Url(cursor); }
        catch (FormatException) { return false; }

        var raw = Encoding.UTF8.GetString(bytes);
        var sep = raw.IndexOf('|');
        if (sep <= 0 || sep == raw.Length - 1) return false;

        if (!long.TryParse(raw.AsSpan(0, sep), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
            return false;
        if (ms < 0) return false;

        try { createdAt = DateTimeOffset.FromUnixTimeMilliseconds(ms); }
        catch (ArgumentOutOfRangeException) { return false; }

        pointId = raw[(sep + 1)..];
        return pointId.Length > 0;
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", 0 => "", _ => throw new FormatException("bad base64url length") };
        return Convert.FromBase64String(padded);
    }
}
