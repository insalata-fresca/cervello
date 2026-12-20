using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;
using Microsoft.AspNetCore.Http.Features;

namespace Cervello.Enrichment.Host;

// ─────────────────────────────────────────────────────────────────────────────────────────────
// The Cervello knowledge layer HTTP surface on cervello-host (contract docs/design/cervello-memoria-contract.md, section 7).
// Routes of package A: POST /v3/resolve, /v3/recall, /v3/explain, /v3/remember, GET /v3/head, GET /v3/export, POST /v3/import-history.
// Same bearer gate (IOpenPointsAuthGate, 401 fail-closed) and error envelope as /v2/. Content-free: logs carry route, status,
// duration, revision and a count only; error notes carry no name, text, id, path, host or port. With CERVELLO_MEM_ENABLED off every
// route answers 503 layer_disabled (after the gate), and nothing touches the database.
// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Maps the token-gated /v3/ surface of the knowledge layer (contract section 7).</summary>
internal static class V3Api
{
    private const string BearerPrefix = "Bearer ";
    internal const int JsonBodyLimit = 1024 * 1024;
    internal const long HistoryBodyLimit = 512L * 1024 * 1024;
    /// <summary>Request budget of the ordinary routes (7.0). The two history routes move whole histories and get their own, longer one.</summary>
    internal static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);
    internal static readonly TimeSpan HistoryBudget = TimeSpan.FromMinutes(30);

    public static void MapV3(this WebApplication app)
    {
        app.MapPost("/v3/resolve", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "resolve", (sp, body, ct) => sp.GetRequiredService<IMemory>().ResolveAsync(body, ct)));

        app.MapPost("/v3/recall", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "recall", (sp, body, ct) => sp.GetRequiredService<IMemory>().RecallAsync(body, ct)));

        app.MapPost("/v3/explain", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "explain", (sp, body, ct) => sp.GetRequiredService<IMemory>().ExplainAsync(body, ct)));

        app.MapPost("/v3/remember", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "remember", (sp, body, ct) =>
            {
                if (body.ContainsKey("import")) throw V2Exception.BadRequest("import_forbidden", "the import envelope is not accepted over HTTP", V2Exception.Problem("import", "not allowed here"));
                return sp.GetRequiredService<IMemory>().RememberAsync(body, WriteContextOf(body), ct);
            }));

        app.MapGet("/v3/head", (HttpContext ctx, CancellationToken _) =>
            Run(ctx, "head", Budget, (sp, ct) => MemoryHead.GetAsync(sp.GetRequiredService<MemoryDb>(), ct)));

        app.MapGet("/v3/export", (HttpContext ctx, CancellationToken _) => Export(ctx));

        app.MapPost("/v3/import-history", (HttpContext ctx, CancellationToken _) =>
            Run(ctx, "import-history", HistoryBudget, async (sp, ct) =>
            {
                var limit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
                if (limit is { IsReadOnly: false }) limit.MaxRequestBodySize = HistoryBodyLimit;
                return await sp.GetRequiredService<IMemoryHistory>().ImportAsync(ctx.Request.Body, ct).ConfigureAwait(false);
            }));
    }

    // ── request plumbing ─────────────────────────────────────────────────────────────────────

    private static WriteContext WriteContextOf(JsonObject body)
    {
        var by = body["logged_by"] is JsonValue b && b.TryGetValue<string>(out var s) ? s : null;
        if (by is not ("claude" or "chatgpt" or "other"))
            throw V2Exception.BadRequest("invalid_field", "logged_by must be claude, chatgpt or other", V2Exception.Problem("logged_by", "must be claude, chatgpt or other"));
        var tool = body["tool"] is JsonValue t && t.TryGetValue<string>(out var ts) ? ts : null;
        if (string.IsNullOrEmpty(tool) || tool.Length > 80)
            throw V2Exception.BadRequest("invalid_field", "tool must be 1 to 80 characters", V2Exception.Problem("tool", "must be 1 to 80 characters"));
        DateTime? at = null;
        if (body["logged_at"] is { } la)
        {
            if (la is not JsonValue lv || !lv.TryGetValue<string>(out var ls)
                || !DateTime.TryParseExact(ls, "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                throw V2Exception.BadRequest("invalid_field", "logged_at must be YYYY-MM-DDTHH:MM", V2Exception.Problem("logged_at", "must be YYYY-MM-DDTHH:MM"));
            at = parsed;
        }
        return new WriteContext(by, tool, at);
    }

    private static async Task<JsonObject> ReadObject(HttpContext ctx, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buf = new byte[16 * 1024];
        int n;
        while ((n = await ctx.Request.Body.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > JsonBodyLimit) throw V2Exception.BadRequest("too_large", "the request body exceeds 1 MiB");
        }
        try
        {
            return JsonNode.Parse(ms.ToArray()) as JsonObject ?? throw V2Exception.BadRequest("invalid_json", "the request body is not a JSON object");
        }
        catch (JsonException) { throw V2Exception.BadRequest("invalid_json", "the request body is not valid JSON"); }
    }

    private static Task<IResult> RunBody(HttpContext ctx, string route, Func<IServiceProvider, JsonObject, CancellationToken, Task<JsonObject>> handler) =>
        Run(ctx, route, Budget, async (sp, ct) => await handler(sp, await ReadObject(ctx, ct).ConfigureAwait(false), ct).ConfigureAwait(false));

    private static async Task<IResult> Run(HttpContext ctx, string route, TimeSpan budget, Func<IServiceProvider, CancellationToken, Task<JsonObject>> handler)
    {
        var sp = ctx.RequestServices;
        var log = sp.GetService<ILoggerFactory>()?.CreateLogger("Cervello.V3");
        var started = DateTime.UtcNow;
        var status = 200;
        long? revision = null;
        int? count = null;
        try
        {
            if (AuthFails(ctx.Request, sp.GetRequiredService<IOpenPointsAuthGate>(), out var denied)) { status = 401; return denied!; }
            if (!sp.GetRequiredService<MemoryOptions>().Enabled) { status = 503; return Disabled(); }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(budget);
            try
            {
                var result = await handler(sp, cts.Token).ConfigureAwait(false);
                revision = result["revision"] is JsonValue rv && rv.TryGetValue<long>(out var r) ? r : null;
                count = result["results"] is JsonArray ra ? ra.Count : null;
                return Json(result, 200);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested) { throw V2Exception.Timeout(); }
        }
        catch (V2Exception ex) { status = ex.Status; return Error(ex); }
        catch (Exception ex) when (MemoryErrors.Unavailable(ex) is not null) { status = 502; return Error(MemoryErrors.Unavailable(ex)!); }
        catch (OperationCanceledException) { status = 499; return Results.StatusCode(499); }
        catch (Exception ex)
        {
            status = 500;
            log?.LogError("cervello v3 {Route}: internal error ({Type})", route, ex.GetType().Name);
            return Error(V2Exception.Internal());
        }
        finally
        {
            log?.LogInformation("cervello v3 {Route}: {Status} in {Ms} ms revision {Revision} items {Count}", route, status,
                (int)(DateTime.UtcNow - started).TotalMilliseconds, revision?.ToString(CultureInfo.InvariantCulture) ?? "-", count?.ToString(CultureInfo.InvariantCulture) ?? "-");
        }
    }

    /// <summary>GET /v3/export: streams NDJSON; the headers go out with the first byte, so an error before it is an ordinary envelope.</summary>
    private static async Task<IResult> Export(HttpContext ctx)
    {
        var sp = ctx.RequestServices;
        var log = sp.GetService<ILoggerFactory>()?.CreateLogger("Cervello.V3");
        var started = DateTime.UtcNow;
        var status = 200;
        try
        {
            if (AuthFails(ctx.Request, sp.GetRequiredService<IOpenPointsAuthGate>(), out var denied)) { status = 401; return denied!; }
            if (!sp.GetRequiredService<MemoryOptions>().Enabled) { status = 503; return Disabled(); }
            long? upto = null;
            if (ctx.Request.Query.TryGetValue("upto", out var u))
            {
                if (!long.TryParse(u.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    throw V2Exception.BadRequest("invalid_field", "upto must be a revision number", V2Exception.Problem("upto", "must be a revision number"));
                upto = n;
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(HistoryBudget);
            var body = new FirstByteStream(ctx.Response);
            try
            {
                await sp.GetRequiredService<IMemoryHistory>().ExportAsync(upto, body, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested) { throw V2Exception.Timeout(); }
            catch (Exception) when (body.Started)
            {
                status = 500;
                ctx.Abort();          // bytes are out: the only honest signal left is a broken stream (the footer never arrives)
                return Results.Empty;
            }
            return Results.Empty;
        }
        catch (V2Exception ex) { status = ex.Status; return Error(ex); }
        catch (Exception ex) when (MemoryErrors.Unavailable(ex) is not null) { status = 502; return Error(MemoryErrors.Unavailable(ex)!); }
        catch (OperationCanceledException) { status = 499; return Results.StatusCode(499); }
        catch (Exception ex)
        {
            status = 500;
            log?.LogError("cervello v3 export: internal error ({Type})", ex.GetType().Name);
            return Error(V2Exception.Internal());
        }
        finally
        {
            log?.LogInformation("cervello v3 {Route}: {Status} in {Ms} ms revision {Revision} items {Count}", "export", status, (int)(DateTime.UtcNow - started).TotalMilliseconds, "-", "-");
        }
    }

    private sealed class FirstByteStream(HttpResponse response) : Stream
    {
        public bool Started { get; private set; }
        private void Start()
        {
            if (Started) return;
            Started = true;
            response.StatusCode = 200;
            response.ContentType = "application/x-ndjson; charset=utf-8";
        }
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Start();
            await response.Body.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override Task FlushAsync(CancellationToken cancellationToken) => Started ? response.Body.FlushAsync(cancellationToken) : Task.CompletedTask;
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private static IResult Json(JsonNode node, int status) =>
        Results.Text(V2Json.Serialize(node), "application/json; charset=utf-8", Encoding.UTF8, status);

    private static IResult Disabled() =>
        Json(new JsonObject { ["error"] = "layer_disabled", ["code"] = "layer_disabled", ["note"] = "the knowledge layer is switched off" }, 503);

    private static IResult Error(V2Exception ex)
    {
        var o = new JsonObject { ["error"] = ex.Error, ["code"] = ex.Code, ["note"] = ex.Note };
        if (ex.Details is not null) o["details"] = ex.Details.DeepClone();
        return Json(o, ex.Status);
    }

    private static bool AuthFails(HttpRequest req, IOpenPointsAuthGate gate, out IResult? error)
    {
        var raw = req.Headers.Authorization.ToString();
        string? token = string.IsNullOrEmpty(raw) ? null
            : raw.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase) ? raw[BearerPrefix.Length..].Trim() : raw.Trim();
        try { gate.Authorize(token); error = null; return false; }
        catch (OpenPointsUnauthorizedException ex)
        {
            error = Results.Json(new { error = "unauthorized", note = ex.Reason }, statusCode: 401);
            return true;
        }
    }
}
