using Cervello.Enrichment.MemoryRewire;
using Cervello.Enrichment.Pipeline;
using Cervello.Enrichment.Ports;
using Cervello.Enrichment.V2;

namespace Cervello.Enrichment.Host;

/// <summary>Maps the token-gated capture and goal routes. Unconfirmed requests preview the write.</summary>
internal static class CaptureApi
{
    private const string BearerPrefix = "Bearer ";

    public static void MapCapture(this WebApplication app)
    {
        app.MapPost("/capture", async (
            HttpRequest req,
            IOpenPointsAuthGate gate,
            CaptureBody? body,
            CancellationToken ct) =>
        {
            if (AuthFails(req, gate, out var authErr)) return authErr!;
            if (body is null || string.IsNullOrWhiteSpace(body.Fact))
                return BadRequest("fact required");
            var layer = LayerService(req);
            try
            {
                IReadOnlyList<string> relatesTo = body.Relates_to ?? [];
                var r = layer is not null
                    ? await layer.CaptureAsync(body.Fact, body.Source_hint, relatesTo, body.Confirm, body.Logged_by, ct)
                    : await req.HttpContext.RequestServices.GetRequiredService<CaptureService>().CaptureAsync(
                        body.Fact, body.Source_hint, relatesTo, body.Confirm, DateOnly.FromDateTime(DateTime.UtcNow), ct);
                return Results.Json(new
                {
                    status = r.Status,
                    deposit_id = r.DepositId,
                    path = r.Path,
                    commit = r.Commit,
                    will_enter = r.WillEnter,
                    basis = r.Basis,
                    source = r.Source,
                    preview = r.Preview,
                }, statusCode: 200);
            }
            catch (ArgumentException ex) { return BadRequest(layer is null ? ex.Message : "invalid request"); }
            catch (V2Exception ex) when (layer is not null) { return LayerError(ex); }
        });

        app.MapPost("/goal", async (
            HttpRequest req,
            IOpenPointsAuthGate gate,
            SetGoalBody? body,
            CancellationToken ct) =>
        {
            if (AuthFails(req, gate, out var authErr)) return authErr!;
            if (body is null || string.IsNullOrWhiteSpace(body.Name))
                return BadRequest("name required");
            var layer = LayerService(req);
            try
            {
                var request = new SetGoalRequest(body.Name, body.Status, body.Horizon, body.Objective,
                    body.People, body.Threads, body.Tags, body.Next_steps, body.Source_hint, body.Confirm);
                var r = layer is not null
                    ? await layer.SetGoalAsync(request, body.Logged_by, ct)
                    : await req.HttpContext.RequestServices.GetRequiredService<GoalService>().SetGoalAsync(
                        request, DateOnly.FromDateTime(DateTime.UtcNow), ct);
                var response = new Dictionary<string, object?>
                {
                    ["status"] = r.Status, ["goal_slug"] = r.GoalSlug, ["pr_branch"] = r.PrBranch,
                    ["path"] = r.Path, ["basis"] = r.Basis, ["preview"] = r.Preview,
                };
                if (r.Unresolved is not null) response["unresolved"] = r.Unresolved;
                return Results.Json(response, statusCode: 200);
            }
            catch (ArgumentException ex) { return BadRequest(layer is null ? ex.Message : "invalid request"); }
            catch (V2Exception ex) when (layer is not null) { return LayerError(ex); }
        });

        app.MapPost("/goal/{slug}/evidence", async (
            HttpRequest req,
            IOpenPointsAuthGate gate,
            string slug,
            EvidenceBody? body,
            CancellationToken ct) =>
        {
            if (AuthFails(req, gate, out var authErr)) return authErr!;
            if (body is null || string.IsNullOrWhiteSpace(body.Evidence_ref) || string.IsNullOrWhiteSpace(body.Fact))
                return BadRequest("evidence_ref and fact required");
            var layer = LayerService(req);
            try
            {
                var request = new LinkEvidenceRequest(slug, body.Evidence_ref, body.Fact, body.Date, body.Confirm);
                if (layer is not null)
                {
                    var result = await layer.LinkEvidenceAsync(request, body.Kind, body.Logged_by, ct);
                    var found = result.Status != "unknown_goal";
                    return Results.Json(new
                    {
                        status = result.Status, goal_slug = found ? result.GoalSlug : null, line = result.Line,
                        source = result.Source, pr_branch = result.PrBranch, basis = result.Basis, path = found ? result.Path : null,
                    }, statusCode: found ? 200 : 404);
                }
                var r = await req.HttpContext.RequestServices.GetRequiredService<GoalService>().LinkEvidenceAsync(
                    request, DateOnly.FromDateTime(DateTime.UtcNow), ct);
                var status = r.Status == "unknown_goal" ? 404 : 200;
                return Results.Json(new
                {
                    status = r.Status, goal_slug = r.GoalSlug, line = r.Line,
                    source = r.Source, pr_branch = r.PrBranch, basis = r.Basis,
                }, statusCode: status);
            }
            catch (ArgumentException ex) { return BadRequest(layer is null ? ex.Message : "invalid request"); }
            catch (V2Exception ex) when (layer is not null) { return LayerError(ex); }
        });
    }

    // ── helpers ──────────────────────────────────────────────────────────────────────────────

    private static LayerCaptureService? LayerService(HttpRequest req)
    {
        var services = req.HttpContext.RequestServices;
        return services.GetService<LayerWrites>() is { Enabled: true }
            ? services.GetRequiredService<LayerCaptureService>()
            : null;
    }

    private static IResult LayerError(V2Exception error) =>
        Results.Json(new { error = error.Error, code = error.Code, note = error.Note }, statusCode: error.Status);

    private static bool AuthFails(HttpRequest req, IOpenPointsAuthGate gate, out IResult? error)
    {
        var token = ExtractBearer(req);
        try { gate.Authorize(token); error = null; return false; }
        catch (OpenPointsUnauthorizedException ex)
        {
            error = Results.Json(new { error = "unauthorized", note = ex.Reason }, statusCode: 401);
            return true;
        }
    }

    private static string? ExtractBearer(HttpRequest req)
    {
        var raw = req.Headers.Authorization.ToString();
        if (string.IsNullOrEmpty(raw)) return null;
        return raw.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase) ? raw[BearerPrefix.Length..].Trim() : raw.Trim();
    }

    private static IResult BadRequest(string note) => Results.Json(new { error = "bad_request", note }, statusCode: 400);

    // Request bodies (design §5.5/§5.6/§5.7). Field names carry the wire's snake_case so a
    // System.Text.Json bind (web defaults) matches both camel + snake incoming keys.
    public sealed record CaptureBody(string? Fact, string? Source_hint, List<string>? Relates_to, bool Confirm = false, string? Logged_by = null);
    public sealed record SetGoalBody(
        string? Name, string? Status, string? Horizon, string? Objective,
        List<string>? People, List<string>? Threads, List<string>? Tags, List<string>? Next_steps,
        string? Source_hint, bool Confirm = false, string? Logged_by = null);
    public sealed record EvidenceBody(string? Evidence_ref, string? Fact, string? Date, bool Confirm = false, string? Kind = null, string? Logged_by = null);
}
