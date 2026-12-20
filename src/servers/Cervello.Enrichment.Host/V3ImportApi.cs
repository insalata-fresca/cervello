using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cervello.Enrichment.Memory;
using Cervello.Enrichment.MemoryImport;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;
using Cervello.Enrichment.V2.Repo;
using Microsoft.AspNetCore.Http.Features;

namespace Cervello.Enrichment.Host;

// ─────────────────────────────────────────────────────────────────────────────────────────────
// The knowledge-layer IMPORT routes (contract 7.1, package B). Operator and ops routes: reached on the engine host loopback
// over the existing SSH path with the existing backend bearer; they are NOT forwarded (contract 13).
//
//   POST /v3/import/org-chart     POST /v3/import/dossiers     POST /v3/import/git-events
//   POST /v3/import/calendar      POST /v3/import/dossier-timeline
//
// Same bearer gate (IOpenPointsAuthGate, 401 fail-closed) and same error envelope as /v2/. Content-free by construction:
// logs carry route, status and duration only; an error never carries a name, title, path or value.
// ─────────────────────────────────────────────────────────────────────────────────────────────

/// <summary>Maps the guarded knowledge-layer import routes.</summary>
internal static class V3ImportApi
{
    private const string BearerPrefix = "Bearer ";
    private static readonly TimeSpan ImportBudget = TimeSpan.FromMinutes(10);
    private const long ImportBodyLimit = 16L * 1024 * 1024;

    public static void MapV3Imports(this WebApplication app)
    {
        app.MapPost("/v3/import/org-chart", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "import.org-chart", (sp, body, ct) => sp.GetRequiredService<OrgChartImport>().RunAsync(body, ct)));
        app.MapPost("/v3/import/dossiers", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "import.dossiers", (sp, body, ct) => sp.GetRequiredService<DossierImport>().RunAsync(body, ct)));
        app.MapPost("/v3/import/dossier-timeline", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "import.dossier-timeline", (sp, body, ct) => ActivatorUtilities.CreateInstance<DossierTimelineImport>(sp).RunAsync(body, ct)));
        app.MapPost("/v3/import/git-events", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "import.git-events", (sp, body, ct) => sp.GetRequiredService<GitEventsImport>().RunAsync(body, ct)));
        app.MapPost("/v3/import/calendar", (HttpContext ctx, CancellationToken _) =>
            RunBody(ctx, "import.calendar", (sp, body, ct) => sp.GetRequiredService<CalendarImport>().RunAsync(body, ct)));
    }

    private static Task<IResult> RunBody(HttpContext ctx, string route, Func<IServiceProvider, JsonElement, CancellationToken, Task<JsonObject>> handler) =>
        Run(ctx, route, async (sp, ct) =>
        {
            if (sp.GetService<IMemory>() is null)
                throw new V2Exception(503, "upstream", "layer_disabled", "the knowledge layer is not enabled");
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = ImportBodyLimit;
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
        var log = sp.GetService<ILoggerFactory>()?.CreateLogger("Cervello.V3.Import");
        var started = DateTime.UtcNow;
        var status = 200;
        try
        {
            if (AuthFails(ctx.Request, sp.GetRequiredService<IOpenPointsAuthGate>(), out var denied)) { status = 401; return denied!; }
            // an import is one change-set of any size (a 2,300 row chart measured 55 s): ops routes get their own, longer budget
            var budget = (sp.GetService<V2Options>() ?? new V2Options()).RequestBudget;
            if (budget < ImportBudget) budget = ImportBudget;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(budget);
            try { return Json(await handler(sp, cts.Token).ConfigureAwait(false), 200); }
            catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested) { throw V2Exception.Timeout(); }
        }
        catch (V2Exception ex) { status = ex.Status; return Error(ex); }
        catch (RepoUnavailableException) { status = 502; return Error(V2Exception.GitUnavailable()); }
        catch (OperationCanceledException) { status = 499; return Results.StatusCode(499); }
        catch (Exception ex)
        {
            status = 500;
            log?.LogError("cervello v3 {Route}: internal error ({Type})", route, ex.GetType().Name);
            return Error(V2Exception.Internal());
        }
        finally
        {
            log?.LogInformation("cervello v3 {Route}: {Status} in {Ms} ms", route, status, (int)(DateTime.UtcNow - started).TotalMilliseconds);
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
