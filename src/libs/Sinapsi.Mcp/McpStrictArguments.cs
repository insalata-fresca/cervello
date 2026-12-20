using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Sinapsi.Mcp;

/// <summary>
/// Makes a tool's declared parameter list BINDING: an argument the tool does not declare is
/// refused instead of silently dropped.
///
/// <para>THE DEFECT THIS EXISTS FOR. Under MCP 2025-06-18 a tool's description plus its input
/// schema ARE its interface. The <c>ModelContextProtocol</c> SDK binds <c>tools/call</c>
/// arguments to method parameters BY NAME and ignores every argument that does not match, so
/// a caller cannot tell a typo'd, renamed or invented parameter from an honoured one. Measured
/// on SDK 1.3.0, 2026-09-24, against a two-parameter tool <c>echo(a, limit = 7)</c>:</para>
/// <code>
///   {"a":"hi","limit":3}   -> ran with limit 3        (correct)
///   {"a":"hi","slug":"x"}  -> ran with limit 7, no warning, indistinguishable from success
///   {"a":"hi","Limit":3}   -> ran with limit 7 - the binder is CASE-SENSITIVE
///   {"limit":3}            -> isError: "An error occurred invoking 'echo'." (missing required)
/// </code>
/// <para>The real incident: <c>get_learning(slug: "…")</c> against the indexer. <c>get_learning</c>
/// has no <c>slug</c> parameter; the argument was dropped and the tool ran with every default,
/// returning the WHOLE corpus. The caller read that as "the tool ignores its slug" and nearly
/// deduplicated a batch of new entries against a result that meant nothing. A ten-entry corpus
/// hid it, because an unfiltered lookup contains its target by accident.</para>
///
/// <para>WHICH ERROR CHANNEL, AND WHY <c>isError</c> RATHER THAN A JSON-RPC ERROR. MCP has two:
/// a protocol error (JSON-RPC <c>error</c>) and a tool-execution error
/// (<c>CallToolResult.IsError</c>). An unknown argument looks like a protocol-level
/// <c>InvalidParams</c>, and that was the first instinct here. It is wrong, and the SDK says so
/// in its own documentation for the two exception types: <c>McpProtocolException</c> is
/// "not intended to be used for tool execution errors, <i>including input validation failures</i>
/// … [which] should be returned in the result object with IsError set to true, allowing language
/// models to see error details and self-correct", while <c>McpException</c> "can be thrown by MCP
/// tools <i>or tool call filters</i> to propagate detailed error messages … [including] input
/// validation errors". Self-correction is exactly the outcome wanted: a model that invents a
/// parameter name should be told the real ones and get it right on the next turn, not have the
/// request aborted. It also keeps this consistent with what the SDK already does for a missing
/// or mistyped argument, which is <c>isError</c> - one argument fault, one channel.</para>
///
/// <para>SCOPE AND HONEST LIMITS.</para>
/// <list type="bullet">
/// <item><description>Only <c>params.arguments</c> is inspected. Protocol-level
/// <c>params._meta</c> (progress tokens and the like) is a SIBLING field, not an argument, and
/// is never looked at - so an intermediary that adds request metadata cannot trip this.</description></item>
/// <item><description>Comparison is ORDINAL, matching the SDK binder, which was measured to be
/// case-sensitive. A wrong-cased argument is already being silently dropped today; after this it
/// is a named, self-correctable error. That is a behaviour change, and it is the intended one.</description></item>
/// <item><description>It FAILS OPEN when the matched primitive is not an <c>McpServerTool</c> or
/// declares no <c>properties</c>: a call that cannot be checked is passed through untouched. This
/// is an interface-correctness guard, not an authorization control - blocking an uncheckable call
/// would buy no safety and would break working callers. Authorization stays where it is.</description></item>
/// <item><description>Argument NAMES are echoed back (capped and control-char-stripped); argument
/// VALUES never are. A value can carry a secret; a name is the thing the caller needs to fix.</description></item>
/// </list>
///
/// <para>This is OPT-IN per server, deliberately. Turning it on for a server changes what that
/// server's existing callers get, so it is the server author's call, made once, in the open -
/// not a silent repo-wide default that lands on every server at the next package bump.</para>
/// </summary>
public static class McpStrictArguments
{
    /// <summary>Upper bound on how many unknown argument names are echoed in one error.</summary>
    private const int MaxNamesEchoed = 10;

    /// <summary>Upper bound on the length of a single echoed name.</summary>
    private const int MaxNameLength = 64;

    /// <summary>
    /// Turn on strict argument handling for every tool this server serves:
    /// <c>tools/list</c> advertises <c>additionalProperties: false</c>, and <c>tools/call</c>
    /// refuses a call carrying an argument the tool does not declare.
    /// </summary>
    /// <param name="builder">the MCP server builder</param>
    /// <returns>the same builder, for chaining</returns>
    public static IMcpServerBuilder WithStrictToolArguments(this IMcpServerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.Configure<McpServerOptions>(Apply);
        return builder;
    }

    /// <summary>
    /// Same as <see cref="WithStrictToolArguments"/>, applied directly to an
    /// <see cref="McpServerOptions"/> - for a server that configures its options inline
    /// (<c>AddMcpServer(o =&gt; { …; McpStrictArguments.Apply(o); })</c>).
    /// </summary>
    /// <param name="options">the server options to mutate</param>
    public static void Apply(McpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        // ── advertise ──────────────────────────────────────────────────────────
        // Say on the wire what the server now enforces. A schema-validating client can then
        // refuse the call locally, before it is even sent. NOTE, so this is not read as more
        // than it is: the advertisement alone enforces NOTHING - the claude.ai harness was
        // measured on 2026-09-24 to forward an undeclared argument against a schema that did
        // not permit it. The filter below is what actually bites; this half keeps the
        // advertisement honest rather than decorative.
        options.Filters.Request.ListToolsFilters.Add(next => async (request, ct) =>
        {
            var result = await next(request, ct);
            if (result?.Tools is { Count: > 0 } tools)
                for (var i = 0; i < tools.Count; i++)
                    if (Closed(tools[i]) is { } closed)
                        tools[i] = closed;
            return result!;
        });

        // ── enforce ────────────────────────────────────────────────────────────
        options.Filters.Request.CallToolFilters.Add(next => async (request, ct) =>
        {
            if (request.Params?.Arguments is { Count: > 0 } args &&
                request.MatchedPrimitive is McpServerTool tool)
            {
                var declared = DeclaredParameters(tool.ProtocolTool.InputSchema);
                if (declared.Count > 0)
                {
                    var unknown = args.Keys
                        .Where(k => !declared.Contains(k))
                        .OrderBy(k => k, StringComparer.Ordinal)
                        .ToList();

                    if (unknown.Count > 0)
                        // McpException => CallToolResult { IsError = true }, message preserved,
                        // so the model sees both what it got wrong and what it may send instead.
                        throw new McpException(
                            $"unknown argument(s) {Echo(unknown)} \u2014 this tool does not declare " +
                            "them and they were NOT applied. Declared parameters: " +
                            $"{Echo(declared.OrderBy(k => k, StringComparer.Ordinal).ToList())}. " +
                            "Argument names are case-sensitive.");
                }
            }

            return await next(request, ct);
        });
    }

    /// <summary>
    /// A copy of <paramref name="tool"/> whose input schema carries
    /// <c>"additionalProperties": false</c>, or <c>null</c> when nothing needs changing.
    ///
    /// <para>The copy is a JSON round-trip rather than a hand-written clone: whatever the SDK
    /// serializes IS what the client receives, so a round-trip cannot silently drop a field a
    /// future SDK adds to <c>Tool</c>. Mutating the registered tool's own schema in place was the
    /// alternative and is rejected - <c>ProtocolTool</c> is a shared singleton and
    /// <c>InputSchema</c> is a struct, so a concurrent <c>tools/list</c> could observe a torn
    /// write.</para>
    /// </summary>
    private static Tool? Closed(Tool tool)
    {
        var schema = tool.InputSchema;
        if (schema.ValueKind != JsonValueKind.Object) return null;
        // An object schema with no declared properties is left alone: closing it would forbid
        // every argument, which is a stronger claim than "this tool takes no parameters" and is
        // not what the enforcement half does either (it fails open on an empty property set).
        if (!schema.TryGetProperty("properties", out var props) ||
            props.ValueKind != JsonValueKind.Object ||
            !props.EnumerateObject().Any()) return null;
        if (schema.TryGetProperty("additionalProperties", out _)) return null;

        var clone = JsonSerializer.SerializeToNode(tool, McpJsonUtilities.DefaultOptions)?.AsObject();
        if (clone?["inputSchema"] is not JsonObject cloned) return null;
        cloned["additionalProperties"] = false;
        return JsonSerializer.Deserialize<Tool>(clone, McpJsonUtilities.DefaultOptions);
    }

    /// <summary>The <c>properties</c> keys of an object schema - the tool's declared parameters.</summary>
    private static HashSet<string> DeclaredParameters(JsonElement schema)
    {
        var declared = new HashSet<string>(StringComparer.Ordinal);
        if (schema.ValueKind == JsonValueKind.Object &&
            schema.TryGetProperty("properties", out var props) &&
            props.ValueKind == JsonValueKind.Object)
            foreach (var property in props.EnumerateObject())
                declared.Add(property.Name);
        return declared;
    }

    /// <summary>
    /// Render a list of parameter names for an error message: count-capped, length-capped, and
    /// stripped of control characters. Unknown names come from the CALLER, so an unbounded echo
    /// would let a hostile or malformed request steer the message.
    /// </summary>
    private static string Echo(IReadOnlyList<string> names)
    {
        var shown = names.Take(MaxNamesEchoed).Select(Safe);
        var suffix = names.Count > MaxNamesEchoed ? $" (+{names.Count - MaxNamesEchoed} more)" : "";
        return string.Join(", ", shown) + suffix;
    }

    private static string Safe(string name)
    {
        var trimmed = name.Length > MaxNameLength ? name[..MaxNameLength] + "…" : name;
        return new string(trimmed.Select(c => char.IsControl(c) ? '?' : c).ToArray());
    }
}
