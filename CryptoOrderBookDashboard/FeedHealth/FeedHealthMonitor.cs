namespace CryptoOrderBookDashboard.FeedHealth;

// Once a second: logs health transitions (only changes, not every tick) and force-reconnects
// MessageAge feeds that have been silent for ReconnectAfterSeconds while claiming to be
// connected - the "silent socket" case the library would otherwise never notice.
//
// This is targeted on purpose instead of the library-wide SocketNoDataTimeout: that option applies
// to a whole socket, which combines up to 10 subscriptions we don't control, so a quiet stream
// (liquidations) alone on a socket would be reconnected over and over.
public sealed class FeedHealthMonitor(FeedHealthRegistry registry, ILogger<FeedHealthMonitor> logger) : BackgroundService
{
    private readonly Dictionary<string, FeedHealthState> _lastStates = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Check();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    internal void Check()
    {
        var options = registry.Options;
        foreach (var handle in registry.Handles)
        {
            var entry = registry.Evaluate(handle);
            LogTransition(entry);

            if (options.ReconnectAfterSeconds > 0
                && handle.Reconnect is { } reconnect
                && entry.Health.State == FeedHealthState.Stale
                && SilentFor(entry) >= TimeSpan.FromSeconds(options.ReconnectAfterSeconds)
                && CooldownElapsed(handle, options))
            {
                Interlocked.Exchange(ref handle.LastReconnectTicks, registry.UtcNow.Ticks);
                logger.LogWarning("Feed {Feed} silent for {Silence}; forcing a reconnect", entry.Name, SilentFor(entry));
                _ = RunReconnectAsync(entry.Name, reconnect);
            }
        }
    }

    private TimeSpan SilentFor(FeedStatusEntry entry)
    {
        var since = entry.LastMessageUtc ?? registry.Find(entry.Name)?.ConnectionState.SinceUtc ?? registry.UtcNow;
        return registry.UtcNow - since;
    }

    private bool CooldownElapsed(FeedHandle handle, FeedHealthOptions options)
    {
        var last = Interlocked.Read(ref handle.LastReconnectTicks);
        return last == 0 || registry.UtcNow - new DateTime(last, DateTimeKind.Utc) >= TimeSpan.FromSeconds(options.ReconnectCooldownSeconds);
    }

    private async Task RunReconnectAsync(string name, Func<Task> reconnect)
    {
        try
        {
            await reconnect();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Forced reconnect of {Feed} failed; will retry after the cooldown", name);
        }
    }

    private void LogTransition(FeedStatusEntry entry)
    {
        var state = entry.Health.State;
        if (_lastStates.TryGetValue(entry.Name, out var previous) && previous == state)
        {
            return;
        }

        _lastStates[entry.Name] = state;
        if (entry.Health.IsProblem)
        {
            logger.LogWarning("Feed {Feed} is {State}: {Reason}", entry.Name, state, entry.Health.Reason);
        }
        else if (previous is FeedHealthState.Stale or FeedHealthState.Down)
        {
            logger.LogInformation("Feed {Feed} recovered ({State})", entry.Name, state);
        }
    }
}
