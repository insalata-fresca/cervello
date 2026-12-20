using System.Diagnostics;
using System.Threading.Channels;

namespace Cervello.Enrichment.Host.Tests;

/// <summary>Waits for hosting diagnostics on a single host with one request in flight at a time.</summary>
internal sealed class RequestLogCompletion : IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EndRequest = "Microsoft.AspNetCore.Hosting.EndRequest";
    private readonly Channel<bool> _completed = Channel.CreateUnbounded<bool>();
    private readonly IDisposable _subscription;

    public RequestLogCompletion(DiagnosticListener listener) =>
        _subscription = listener.Subscribe(this, name => name == EndRequest);

    public async Task WaitAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _completed.Reader.ReadAsync(timeout.Token);
    }

    // Hosting emits EndRequest after the request-finished and unhandled-request logs,
    // even when the guard suppresses those log lines.
    public void OnNext(KeyValuePair<string, object?> diagnostic)
    {
        if (diagnostic.Key == EndRequest)
            _completed.Writer.TryWrite(true);
    }

    public void OnCompleted() => _completed.Writer.TryComplete();
    public void OnError(Exception error) => _completed.Writer.TryComplete(error);
    public void Dispose() => _subscription.Dispose();
}
