namespace CryptoOrderBookDashboard.FeedHealth;

public sealed class FeedHealthOptions
{
    public const string SectionName = "FeedHealth";

    // MessageAge feeds (order books, mark price) are stale when connected but silent this long.
    public int StaleAfterSeconds { get; set; } = 10;

    // Rest feeds are stale when the last successful fetch is older than this.
    public int RestStaleAfterMinutes { get; set; } = 15;

    // Connecting / syncing / reconnecting is "degraded" at first (startup, a normal reconnect) and
    // becomes "down" once it has lasted this long.
    public int DisconnectedUnhealthyAfterSeconds { get; set; } = 30;

    // A stale MessageAge feed is force-reconnected after it has been silent this long, at most
    // once per ReconnectCooldownSeconds. 0 disables the watchdog.
    public int ReconnectAfterSeconds { get; set; } = 30;

    public int ReconnectCooldownSeconds { get; set; } = 120;
}

// How silence on a feed is judged (see FeedHealthEvaluator).
public enum FeedKind
{
    // Always busy (order book diffs every 100ms, mark prices every second): silence means trouble.
    MessageAge,

    // Legitimately quiet at times (trades on a slow pair, liquidations): only the connection
    // state counts; message age is shown for information.
    ConnectionOnly,

    // Polled over REST: judged by the age of the last successful fetch.
    Rest,
}

public enum FeedConnection
{
    Connecting,
    Syncing,
    Connected,
    Reconnecting,
    Disconnected,
}

public enum FeedHealthState
{
    Healthy,

    // Starting up or recovering, not yet a problem.
    Degraded,

    // Connected but silent (or REST data too old): the numbers on screen can't be trusted.
    Stale,

    // Disconnected, or stuck connecting for too long.
    Down,
}

public sealed record FeedHealthResult(FeedHealthState State, TimeSpan? Age, string Reason)
{
    public bool IsProblem => State is FeedHealthState.Stale or FeedHealthState.Down;
}

public sealed record FeedStatusEntry(
    string Name,
    string Group,
    FeedKind Kind,
    FeedConnection Connection,
    DateTime? LastMessageUtc,
    FeedHealthResult Health);
