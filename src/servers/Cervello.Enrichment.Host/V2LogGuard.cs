using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Cervello.Enrichment.Host;

// ─────────────────────────────────────────────────────────────────────────────────────────────
// Decision A5 for Cervello reads: no log line, at any level, may carry a request URL, a path with a slug or
// an id, a query string or a host. ASP.NET's own request diagnostics do exactly that (Request starting/finished,
// the DfaMatcher candidate lines, and the `RequestPath` logging SCOPE it puts on every line written during the
// request), so diagnostics for /v2, /v3, and the legacy map routes are dropped here.
//
// The mechanism is a thin decorator of ILoggerFactory (a category filter cannot see the path, and a filter at
// Warning would also silence the existing routes). The named Forgejo HttpClient is silenced separately, by
// category, in AddCervelloV2 (its lines carry the Forgejo URL, a person slug or a transcript id on every call).
// ─────────────────────────────────────────────────────────────────────────────────────────────

internal static class V2LogGuardExtensions
{
    /// <summary>Wrap the host's <see cref="ILoggerFactory"/> to drop ASP.NET diagnostics about private routes.</summary>
    public static WebApplicationBuilder AddV2RequestLogGuard(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var services = builder.Services;
        var original = services.LastOrDefault(d => d.ServiceType == typeof(ILoggerFactory))
            ?? throw new InvalidOperationException("logging is not registered");
        if (original.ImplementationType is not { } implementation)
            throw new InvalidOperationException("the logger factory registration is not a plain type registration");
        // the original factory stays what it was, registered under its own type; ILoggerFactory now resolves to the guard around it
        services.Remove(original);
        services.AddSingleton(implementation);
        services.AddSingleton<ILoggerFactory>(sp => new V2GuardLoggerFactory((ILoggerFactory)sp.GetRequiredService(implementation)));
        return builder;
    }
}

internal sealed class V2GuardLoggerFactory(ILoggerFactory inner) : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal)
            ? new V2GuardLogger(inner.CreateLogger(categoryName))
            : inner.CreateLogger(categoryName);

    public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

    // the wrapped factory is owned (and disposed) by the container
    public void Dispose() { }
}

internal sealed class V2GuardLogger(ILogger inner) : ILogger
{
    // Whole /v2 and /v3 prefixes, plus the exact legacy route paths with their optional trailing slash.
    private static readonly System.Text.RegularExpressions.Regex ProtectedPath =
        new("/(?:v[23](?![a-z0-9_.~-])|goal(?=/)|(?:object|timeline|context-pack|capture|goal)/?(?=$|[?#\\s'\"]))",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>True when the decoded, case-insensitive text names a protected request path.</summary>
    internal static bool MentionsV2(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var s = text;
        for (var i = 0; i < 4; i++)
        {
            if (ProtectedPath.IsMatch(s.ToLowerInvariant())) return true;
            if (s.IndexOf('%', StringComparison.Ordinal) < 0) return false;
            string decoded;
            try { decoded = Uri.UnescapeDataString(s); } catch (UriFormatException) { return false; }
            if (decoded == s) return false;
            s = decoded;
        }
        return ProtectedPath.IsMatch(s.ToLowerInvariant());
    }

    /// <summary>True for any state or scope that names a protected request path.</summary>
    internal static bool MentionsV2(object? state)
    {
        if (state is null) return false;
        if (state is string str) return MentionsV2(str);
        if (MentionsV2(state.ToString())) return true;
        if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            foreach (var p in pairs)
                if (MentionsV2(p.Value?.ToString())) return true;
        return false;
    }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
        MentionsV2(state) ? NullScope.Instance : inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!inner.IsEnabled(logLevel)) return;
        // a null formatter is the caller's contract violation, not ours: decide on the state alone and hand it on
        if (MentionsV2(state) || (formatter is not null && MentionsV2(formatter(state, exception)))) return;
        inner.Log(logLevel, eventId, state, exception, formatter!);
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
