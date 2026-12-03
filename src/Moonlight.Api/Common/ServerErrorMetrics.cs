namespace Moonlight.Api.Common;

// In-process tallies of 5xx failures, surfaced on /health. They reset when the host
// restarts (on the free plan that includes every sleep), so the durable uptime signal
// is the monitor's GitHub issue, not these numbers.
public sealed class ServerErrorMetrics
{
    private long _unhandledExceptions;
    private long _serverErrorResponses;

    public long UnhandledExceptions => Interlocked.Read(ref _unhandledExceptions);

    public long ServerErrorResponses => Interlocked.Read(ref _serverErrorResponses);

    public void TrackUnhandledException() => Interlocked.Increment(ref _unhandledExceptions);

    public void TrackServerErrorResponse() => Interlocked.Increment(ref _serverErrorResponses);
}
