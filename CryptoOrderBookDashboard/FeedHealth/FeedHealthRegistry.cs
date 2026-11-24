using System.Collections.Concurrent;
using CryptoOrderBookDashboard.Common;
using CryptoOrderBookDashboard.OrderBooks;
using Microsoft.Extensions.Options;

namespace CryptoOrderBookDashboard.FeedHealth;

// Every live feed registers here and reports two things: each received message (MarkMessage, cheap
// enough to call on every order book update) and connection changes. Health is evaluated on
// demand against the injected clock, never from the feed's own events - a silent feed raises none.
public sealed class FeedHealthRegistry(TimeProvider clock, IOptions<FeedHealthOptions> options)
{
    private readonly ConcurrentDictionary<string, FeedHandle> _feeds = new(StringComparer.Ordinal);

    public FeedHealthOptions Options => options.Value;

    public DateTime UtcNow => clock.GetUtcNow().UtcDateTime;

    // Registering the same name again returns the existing handle.
    public FeedHandle Register(string name, string group, FeedKind kind) =>
        _feeds.GetOrAdd(name, n => new FeedHandle(n, group, kind, clock));

    public FeedHandle? Find(string name) => _feeds.TryGetValue(name, out var handle) ? handle : null;

    public FeedStatusEntry? Evaluate(string name) => Find(name) is { } handle ? Evaluate(handle) : null;

    public IReadOnlyList<FeedStatusEntry> EvaluateAll() =>
        _feeds.Values
            .Select(Evaluate)
            .OrderBy(e => e.Group, StringComparer.Ordinal)
            .ThenBy(e => e.Name, StringComparer.Ordinal)
            .ToList();

    internal IEnumerable<FeedHandle> Handles => _feeds.Values;

    internal FeedStatusEntry Evaluate(FeedHandle handle)
    {
        var (connection, since) = handle.ConnectionState;
        var last = handle.LastMessageUtc;
        var health = FeedHealthEvaluator.Evaluate(handle.Kind, connection, last, since, UtcNow, Options);
        return new FeedStatusEntry(handle.Name, handle.Group, handle.Kind, connection, last, health);
    }

    // Stable feed names, shared by the services that report and the components that display.
    public static string OrderBookFeed(MarketType market, string symbol) => $"Order book {DisplayFormat.MarketLabel(market)} {symbol}";

    public static string TradeFeed(MarketType market, string symbol) => $"Trades {DisplayFormat.MarketLabel(market)} {symbol}";

    public const string MarkPriceFeed = "Mark prices (all perpetuals)";

    public const string FundingHistoryFeed = "Funding rate history";

    public const string PositioningFeed = "Open interest and long/short ratios";

    public const string LiquidationFeed = "Liquidations (all perpetuals)";
}

public sealed class FeedHandle
{
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private long _lastMessageTicks; // 0 = never
    private FeedConnection _connection = FeedConnection.Connecting;
    private DateTime _connectionSinceUtc;

    internal FeedHandle(string name, string group, FeedKind kind, TimeProvider clock)
    {
        Name = name;
        Group = group;
        Kind = kind;
        _clock = clock;
        _connectionSinceUtc = clock.GetUtcNow().UtcDateTime;
    }

    public string Name { get; }

    public string Group { get; }

    public FeedKind Kind { get; }

    // Set by the owning service for feeds the watchdog may force-reconnect when they go silent.
    public Func<Task>? Reconnect { get; set; }

    internal long LastReconnectTicks;

    public DateTime? LastMessageUtc
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastMessageTicks);
            return ticks == 0 ? null : new DateTime(ticks, DateTimeKind.Utc);
        }
    }

    public (FeedConnection Connection, DateTime SinceUtc) ConnectionState
    {
        get
        {
            lock (_gate)
            {
                return (_connection, _connectionSinceUtc);
            }
        }
    }

    public void MarkMessage() => Interlocked.Exchange(ref _lastMessageTicks, _clock.GetUtcNow().UtcTicks);

    // Only a real change restarts the "since" clock, so repeated reports don't reset it.
    public void SetConnection(FeedConnection connection)
    {
        lock (_gate)
        {
            if (_connection != connection)
            {
                _connection = connection;
                _connectionSinceUtc = _clock.GetUtcNow().UtcDateTime;
            }
        }
    }
}
