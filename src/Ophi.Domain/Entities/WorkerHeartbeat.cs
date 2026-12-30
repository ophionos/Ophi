namespace Ophi.Domain.Entities;

/// <summary>
/// The one row the worker stamps after each dispatch cycle, so the API can tell users that price checks
/// stopped. The worker writes <see cref="StaleAfter"/> too, because only it knows its interval.
/// </summary>
public class WorkerHeartbeat
{
    public const int SingletonId = 1;

    /// <summary>Time for a worker that starts together with the API to finish its first cycle.</summary>
    public static readonly TimeSpan StartupGrace = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan MinStaleAfter = TimeSpan.FromMinutes(10);

    public int Id { get; init; } = SingletonId;
    public DateTime LastSeenAt { get; set; }
    public DateTime StaleAfter { get; set; }

    public static DateTime StaleAfterFor(DateTime now, TimeSpan dispatchInterval) =>
        now + (3 * dispatchInterval > MinStaleAfter ? 3 * dispatchInterval : MinStaleAfter);

    /// <summary>Since when no check has run, or null while the worker is fine or may still be starting.</summary>
    public static DateTime? StalledSince(WorkerHeartbeat? heartbeat, DateTime apiStartedAt, DateTime now)
    {
        if (now < apiStartedAt + StartupGrace) return null;
        if (heartbeat is null) return apiStartedAt;
        return now > heartbeat.StaleAfter ? heartbeat.LastSeenAt : null;
    }
}
