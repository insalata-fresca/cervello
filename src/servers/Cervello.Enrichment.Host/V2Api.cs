using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;

namespace Cervello.Enrichment.Host;

// ─────────────────────────────────────────────────────────────────────────────────────────────
// The Cervello v2 HTTP surface on cervello-host (contract docs/design/cervello-v2-contracts.md, section 6).
// Eleven token-gated routes under /v2/, same bearer gate (IOpenPointsAuthGate, 401 fail-closed) and same
// error-envelope style as CaptureApi, plus a machine `code` and optional `details`:
//
//   GET  /v2/guide/{task}            POST /v2/people/resolve        GET  /v2/people/{slug}
//   POST /v2/people/upsert           POST /v2/timeline/log          GET  /v2/timeline/events
//   POST /v2/transcripts/open        POST /v2/transcripts/render    POST /v2/transcripts/commit
//   POST /v2/notes/render            POST /v2/notes/commit          (session notes, N1-note-save)
//
// Memory lives in git (decision A3): every read and write goes through IRepoFiles (Forgejo contents API).
// Content-free by construction (decision A5): logs carry route, status, duration only; error text never
// carries a URL, host, port, name or transcript text; nothing is published to NATS.
// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Maps the token-gated /v2/ surface (contract section 6).</summary>
internal static class V2Api
{
    private const string BearerPrefix = "Bearer ";

    public static void MapV2(this WebApplication app)
    {
        app.MapGet("/v2/guide/{task}", (HttpContext ctx, string task, CancellationToken _) =>
            Run(ctx, "guide", (sp, ct) => sp.GetRequiredService<GuideService>().GetAsync(task, ct)));

        app.MapPost("/v2/people/resolve", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "people.resolve", (sp, body, ct) => sp.GetRequiredService<PeopleService>().ResolveAsync(body, ct)));

        app.MapGet("/v2/people/{slug}", (HttpContext ctx, string slug, CancellationToken _) =>
            Run(ctx, "people.get", (sp, ct) =>
            {
                var q = ctx.Request.Query;
                var includeBody = true;
                if (q.TryGetValue("include_body", out var ib) && !bool.TryParse(ib.ToString(), out includeBody))
                    throw V2Exception.BadRequest("invalid_field", "include_body must be true or false", V2Exception.Problem("include_body", "must be true or false"));
                var events = 5;
                if (q.TryGetValue("events", out var ev) && !int.TryParse(ev.ToString(), out events))
                    throw V2Exception.BadRequest("invalid_field", "events must be an integer", V2Exception.Problem("events", "must be an integer"));
                return sp.GetRequiredService<PeopleService>().GetAsync(slug, includeBody, events, ct);
            }));

        app.MapPost("/v2/people/upsert", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "people.upsert", (sp, body, ct) => sp.GetRequiredService<PeopleService>().UpsertAsync(body, ct)));

        app.MapPost("/v2/timeline/log", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "timeline.log", (sp, body, ct) => sp.GetRequiredService<TimelineService>().LogAsync(body, ct)));

        app.MapGet("/v2/timeline/events", (HttpContext ctx, CancellationToken _) =>
            Run(ctx, "timeline.events", (sp, ct) =>
            {
                var q = ctx.Request.Query;
                int? limit = null;
                if (q.TryGetValue("limit", out var l))
                {
                    if (!int.TryParse(l.ToString(), out var n))
                        throw V2Exception.BadRequest("invalid_field", "limit must be an integer", V2Exception.Problem("limit", "must be an integer"));
                    limit = n;
                }
                static string? Opt(IQueryCollection c, string k) => c.TryGetValue(k, out var v) && v.ToString().Length > 0 ? v.ToString() : null;
                return sp.GetRequiredService<TimelineService>().EventsAsync(
                    Opt(q, "person"), Opt(q, "from"), Opt(q, "to"), Opt(q, "kind"), Opt(q, "q"), limit, Opt(q, "order"), ct, about: Opt(q, "about"));
            }));

        app.MapPost("/v2/transcripts/open", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "transcripts.open", (sp, body, ct) => sp.GetRequiredService<TranscriptService>().OpenAsync(body, ct)));

        app.MapPost("/v2/transcripts/render", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "transcripts.render", (sp, body, ct) => sp.GetRequiredService<TranscriptService>().RenderAsync(body, ct)));

        app.MapPost("/v2/transcripts/commit", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "transcripts.commit", (sp, body, ct) => sp.GetRequiredService<TranscriptService>().CommitAsync(body, ct)));

        app.MapPost("/v2/notes/render", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "notes.render", (sp, body, ct) => sp.GetRequiredService<NoteService>().RenderAsync(body, ct)));

        app.MapPost("/v2/notes/commit", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "notes.commit", (sp, body, ct) => sp.GetRequiredService<NoteService>().CommitAsync(body, ct)));
    }

    // ── plumbing ─────────────────────────────────────────────────────────────────────────────

    private static Task<IResult> RunBody(HttpContext ctx, string route, Func<IServiceProvider, JsonElement, CancellationToken, Task<JsonObject>> handler) =>
        Run(ctx, route, async (sp, ct) =>
        {
            string raw;
            using (var reader = new StreamReader(ctx.Request.Body, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false))
                raw = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
            JsonDocument doc;
            try { doc = JsonDocument.Parse(raw); }
            catch (JsonException) { throw V2Exception.BadRequest("invalid_json", "the request body is not valid JSON"); }
            using (doc)
                return await handler(sp, doc.RootElement.Clone(), ct).ConfigureAwait(false);
        });

    private static async Task<IResult> Run(HttpContext ctx, string route, Func<IServiceProvider, CancellationToken, Task<JsonObject>> handler)
    {
        var sp = ctx.RequestServices;
        var log = sp.GetService<ILoggerFactory>()?.CreateLogger("Cervello.V2");
        var started = DateTime.UtcNow;
        var status = 200;
        try
        {
            if (AuthFails(ctx.Request, sp.GetRequiredService<IOpenPointsAuthGate>(), out var denied))
            {
                status = 401;
                return denied!;
            }
            var budget = (sp.GetService<V2Options>() ?? new V2Options()).RequestBudget;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(budget);
            try
            {
                var result = await handler(sp, cts.Token).ConfigureAwait(false);
                return Json(result, 200);
            }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                throw V2Exception.Timeout();
            }
        }
        catch (V2Exception ex)
        {
            status = ex.Status;
            return Error(ex);
        }
        catch (RepoUnavailableException)
        {
            status = 502;
            return Error(V2Exception.GitUnavailable());
        }
        catch (OperationCanceledException)
        {
            status = 499;
            return Results.StatusCode(499);
        }
        catch (Exception ex)
        {
            status = 500;
            log?.LogError("cervello v2 {Route}: internal error ({Type})", route, ex.GetType().Name);
            return Error(V2Exception.Internal());
        }
        finally
        {
            log?.LogInformation("cervello v2 {Route}: {Status} in {Ms} ms", route, status, (int)(DateTime.UtcNow - started).TotalMilliseconds);
        }
    }

    private static IResult Json(JsonNode node, int status) =>
        Results.Text(V2Json.Serialize(node), "application/json; charset=utf-8", Encoding.UTF8, status);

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
