namespace CryptoOrderBookDashboard.FeedHealth;

// The staleness rules, as a pure function so they can be tested without sockets or clocks.
public static class FeedHealthEvaluator
{
    public static FeedHealthResult Evaluate(
        FeedKind kind,
        FeedConnection connection,
        DateTime? lastMessageUtc,
        DateTime connectionSinceUtc,
        DateTime nowUtc,
        FeedHealthOptions options)
    {
        TimeSpan? age = lastMessageUtc is { } last ? Max(TimeSpan.Zero, nowUtc - last) : null;
        var inState = Max(TimeSpan.Zero, nowUtc - connectionSinceUtc);

        if (kind == FeedKind.Rest)
        {
            var restLimit = TimeSpan.FromMinutes(options.RestStaleAfterMinutes);
            if (age is { } restAge)
            {
                return restAge > restLimit
                    ? new(FeedHealthState.Stale, age, $"last successful fetch {Format(restAge)} ago")
                    : new(FeedHealthState.Healthy, age, "ok");
            }

            // Nothing fetched yet: fine for a while after startup, stale after the same limit.
            return inState > restLimit
                ? new(FeedHealthState.Stale, null, $"no successful fetch in {Format(inState)}")
                : new(FeedHealthState.Degraded, null, "waiting for the first fetch");
        }

        switch (connection)
        {
            case FeedConnection.Disconnected:
                return new(FeedHealthState.Down, age, "disconnected");

            case FeedConnection.Connecting or FeedConnection.Syncing or FeedConnection.Reconnecting:
                var what = connection.ToString().ToLowerInvariant();
                return inState > TimeSpan.FromSeconds(options.DisconnectedUnhealthyAfterSeconds)
                    ? new(FeedHealthState.Down, age, $"{what} for {Format(inState)}")
                    : new(FeedHealthState.Degraded, age, what);
        }

        // Connected.
        if (kind == FeedKind.ConnectionOnly)
        {
            return new(FeedHealthState.Healthy, age, "connected");
        }

        // MessageAge: silence since connecting counts too, so a stream that never delivers its
        // first message is caught as well.
        var silence = age ?? inState;
        if (lastMessageUtc is { } lastMsg && lastMsg < connectionSinceUtc)
        {
            silence = inState; // the last message predates this connection
        }

        return silence > TimeSpan.FromSeconds(options.StaleAfterSeconds)
            ? new(FeedHealthState.Stale, age, $"connected but no update for {Format(silence)}")
            : new(FeedHealthState.Healthy, age, "ok");
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static string Format(TimeSpan span) =>
        span.TotalMinutes < 1 ? $"{(int)span.TotalSeconds}s"
        : span.TotalHours < 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s"
        : $"{(int)span.TotalHours}h {span.Minutes}m";
}
