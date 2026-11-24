using CryptoOrderBookDashboard.FeedHealth;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CryptoOrderBookDashboard.Tests;

public sealed class FeedHealthTests
{
    private static readonly FeedHealthOptions Defaults = new()
    {
        StaleAfterSeconds = 10,
        RestStaleAfterMinutes = 15,
        DisconnectedUnhealthyAfterSeconds = 30,
        ReconnectAfterSeconds = 30,
        ReconnectCooldownSeconds = 120,
    };

    private static readonly DateTime T0 = new(2026, 11, 24, 12, 0, 0, DateTimeKind.Utc);

    // A clock the test moves by hand.
    private sealed class ManualClock(DateTime start) : TimeProvider
    {
        public DateTime Now { get; private set; } = start;

        public override DateTimeOffset GetUtcNow() => new(Now);

        public void Advance(TimeSpan by) => Now += by;
    }

    private static FeedHealthState Evaluate(FeedKind kind, FeedConnection connection, DateTime? last, DateTime since, DateTime now) =>
        FeedHealthEvaluator.Evaluate(kind, connection, last, since, now, Defaults).State;

    [Theory]
    [InlineData(9, FeedHealthState.Healthy)]
    [InlineData(10, FeedHealthState.Healthy)] // exactly at the limit is still fine
    [InlineData(11, FeedHealthState.Stale)]
    public void Connected_message_feed_goes_stale_after_the_threshold(int secondsSinceLastMessage, FeedHealthState expected)
    {
        var now = T0.AddMinutes(5);
        Assert.Equal(expected, Evaluate(FeedKind.MessageAge, FeedConnection.Connected, now.AddSeconds(-secondsSinceLastMessage), T0, now));
    }

    [Fact]
    public void Silent_socket_that_never_delivered_a_message_is_stale_too()
    {
        Assert.Equal(FeedHealthState.Healthy, Evaluate(FeedKind.MessageAge, FeedConnection.Connected, null, T0, T0.AddSeconds(5)));
        Assert.Equal(FeedHealthState.Stale, Evaluate(FeedKind.MessageAge, FeedConnection.Connected, null, T0, T0.AddSeconds(15)));
    }

    [Fact]
    public void Message_from_before_a_reconnect_does_not_count_as_fresh()
    {
        // Reconnected 20s ago; the last message is from the previous connection.
        var now = T0.AddMinutes(1);
        var reconnectedAt = now.AddSeconds(-20);
        Assert.Equal(FeedHealthState.Stale, Evaluate(FeedKind.MessageAge, FeedConnection.Connected, reconnectedAt.AddSeconds(-1), reconnectedAt, now));
    }

    [Fact]
    public void Quiet_connection_only_feed_is_not_stale_while_connected()
    {
        // A trade feed on a quiet pair: an hour without trades is fine if the connection is up.
        Assert.Equal(FeedHealthState.Healthy, Evaluate(FeedKind.ConnectionOnly, FeedConnection.Connected, T0, T0, T0.AddHours(1)));
    }

    [Theory]
    [InlineData(FeedConnection.Connecting, 5, FeedHealthState.Degraded)]
    [InlineData(FeedConnection.Syncing, 29, FeedHealthState.Degraded)]
    [InlineData(FeedConnection.Reconnecting, 31, FeedHealthState.Down)]
    [InlineData(FeedConnection.Disconnected, 1, FeedHealthState.Down)]
    public void Connecting_is_degraded_at_first_and_down_when_it_takes_too_long(FeedConnection connection, int secondsInState, FeedHealthState expected)
    {
        foreach (var kind in new[] { FeedKind.MessageAge, FeedKind.ConnectionOnly })
        {
            Assert.Equal(expected, Evaluate(kind, connection, null, T0, T0.AddSeconds(secondsInState)));
        }
    }

    [Fact]
    public void Rest_feed_is_judged_by_its_last_successful_fetch()
    {
        Assert.Equal(FeedHealthState.Degraded, Evaluate(FeedKind.Rest, FeedConnection.Connecting, null, T0, T0.AddMinutes(2)));
        Assert.Equal(FeedHealthState.Healthy, Evaluate(FeedKind.Rest, FeedConnection.Connected, T0.AddMinutes(10), T0, T0.AddMinutes(20)));
        Assert.Equal(FeedHealthState.Stale, Evaluate(FeedKind.Rest, FeedConnection.Connected, T0, T0, T0.AddMinutes(16)));
        Assert.Equal(FeedHealthState.Stale, Evaluate(FeedKind.Rest, FeedConnection.Connecting, null, T0, T0.AddMinutes(16)));
    }

    [Fact]
    public async Task Health_check_is_unhealthy_as_soon_as_one_feed_goes_stale()
    {
        var clock = new ManualClock(T0);
        var registry = new FeedHealthRegistry(clock, Options.Create(Defaults));
        var check = new FeedsHealthCheck(registry);

        var book = registry.Register("Order book Spot BTCUSDT", "Order books", FeedKind.MessageAge);
        var trades = registry.Register("Trades Spot BTCUSDT", "Trades", FeedKind.ConnectionOnly);

        // Startup: still connecting -> Degraded (HTTP 200), not Unhealthy.
        Assert.Equal(HealthStatus.Degraded, (await check.CheckHealthAsync(new HealthCheckContext())).Status);

        book.SetConnection(FeedConnection.Connected);
        trades.SetConnection(FeedConnection.Connected);
        book.MarkMessage();
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);

        // The book claims to be connected but goes silent.
        clock.Advance(TimeSpan.FromSeconds(11));
        var result = await check.CheckHealthAsync(new HealthCheckContext());
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("Order book Spot BTCUSDT", result.Description);
        Assert.Equal(FeedHealthState.Stale, registry.Evaluate("Order book Spot BTCUSDT")!.Health.State);

        // An update arrives: healthy again.
        book.MarkMessage();
        Assert.Equal(HealthStatus.Healthy, (await check.CheckHealthAsync(new HealthCheckContext())).Status);
    }

    [Fact]
    public void Monitor_force_reconnects_a_silent_feed_once_per_cooldown()
    {
        var clock = new ManualClock(T0);
        var registry = new FeedHealthRegistry(clock, Options.Create(Defaults));
        var monitor = new FeedHealthMonitor(registry, NullLogger<FeedHealthMonitor>.Instance);
        var reconnects = 0;

        var feed = registry.Register("Mark prices", "Funding", FeedKind.MessageAge);
        feed.Reconnect = () =>
        {
            reconnects++;
            return Task.CompletedTask;
        };
        feed.SetConnection(FeedConnection.Connected);
        feed.MarkMessage();

        clock.Advance(TimeSpan.FromSeconds(15)); // stale, but not yet long enough to reconnect
        monitor.Check();
        Assert.Equal(0, reconnects);

        clock.Advance(TimeSpan.FromSeconds(20)); // silent 35s
        monitor.Check();
        monitor.Check();
        Assert.Equal(1, reconnects);

        clock.Advance(TimeSpan.FromSeconds(121)); // still silent, cooldown elapsed
        monitor.Check();
        Assert.Equal(2, reconnects);
    }
}
