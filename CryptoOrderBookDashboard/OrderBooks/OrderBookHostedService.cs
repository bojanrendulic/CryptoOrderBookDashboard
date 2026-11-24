using Binance.Net.Interfaces.Clients;
using Binance.Net.Objects.Options;
using Binance.Net.SymbolOrderBooks;
using CryptoExchange.Net.Interfaces;
using CryptoExchange.Net.Objects;
using CryptoOrderBookDashboard.FeedHealth;
using CryptoOrderBookDashboard.OrderBooks.Configuration;
using Microsoft.Extensions.Options;

namespace CryptoOrderBookDashboard.OrderBooks;

public sealed class OrderBookHostedService(
    IOptions<OrderBookDashboardOptions> options,
    OrderBookStore store,
    ILoggerFactory loggerFactory,
    IBinanceRestClient restClient,
    IBinanceSocketClient socketClient,
    FeedHealthRegistry feedHealth,
    ILogger<OrderBookHostedService> logger) : BackgroundService
{
    private readonly List<(OrderBookKey Key, ISymbolOrderBook Book)> _books = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;

        foreach (var tracked in settings.Symbols)
        {
            foreach (var market in tracked.GetMarkets())
            {
                var key = new OrderBookKey(market, tracked.Symbol);
                ISymbolOrderBook book = market switch
                {
                    MarketType.Spot => new BinanceSpotSymbolOrderBook(
                        tracked.Symbol,
                        Configure(settings),
                        loggerFactory,
                        restClient,
                        socketClient),
                    MarketType.UsdFutures => new BinanceFuturesUsdtSymbolOrderBook(
                        tracked.Symbol,
                        Configure(settings),
                        loggerFactory,
                        restClient,
                        socketClient),
                    _ => throw new NotSupportedException($"Unsupported market type '{market}'")
                };

                book.OnStatusChange += (oldStatus, newStatus) =>
                    logger.LogInformation("Order book {Key} status changed: {Old} -> {New}", key, oldStatus, newStatus);

                TrackHealth(key, book, stoppingToken);
                store.Register(key, book);
                _books.Add((key, book));
            }
        }

        await Task.WhenAll(_books.Select(b => StartWithRetryAsync(b.Key, b.Book, stoppingToken)));

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // expected on shutdown
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var (key, book) in _books)
        {
            await book.StopAsync();
            (book as IDisposable)?.Dispose();
            store.Unregister(key);
        }

        await base.StopAsync(cancellationToken);
    }

    // Book updates and status changes feed the health registry. A book that stays "Synced" but
    // stops updating is force-restarted by FeedHealthMonitor through Reconnect.
    private void TrackHealth(OrderBookKey key, ISymbolOrderBook book, CancellationToken ct)
    {
        var handle = feedHealth.Register(FeedHealthRegistry.OrderBookFeed(key.Market, key.Symbol), "Order books", FeedKind.MessageAge);
        book.OnOrderBookUpdate += _ => handle.MarkMessage();
        book.OnStatusChange += (_, status) => handle.SetConnection(status switch
        {
            OrderBookStatus.Connecting => FeedConnection.Connecting,
            OrderBookStatus.Syncing => FeedConnection.Syncing,
            OrderBookStatus.Synced => FeedConnection.Connected,
            OrderBookStatus.Reconnecting => FeedConnection.Reconnecting,
            _ => FeedConnection.Disconnected,
        });
        handle.Reconnect = async () =>
        {
            await book.StopAsync();
            await StartWithRetryAsync(key, book, ct);
        };
    }

    // The library reconnects a book that was synced once, but if the very first start fails
    // the book just sits in Disconnected forever - so keep retrying with a capped backoff.
    private async Task StartWithRetryAsync(OrderBookKey key, ISymbolOrderBook book, CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(2);
        var maxDelay = TimeSpan.FromMinutes(1);

        while (!ct.IsCancellationRequested)
        {
            var result = await book.StartAsync(ct);
            if (result.Success)
            {
                return;
            }

            logger.LogWarning("Failed to start order book {Key}: {Error}. Retrying in {Delay}", key, result.Error, delay);

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks));
        }
    }

    private static Action<BinanceOrderBookOptions> Configure(OrderBookDashboardOptions settings) => o =>
    {
        // Leave Limit unset (null) so the library does a full diff-stream sync instead of the
        // fixed-levels partial-depth stream (which only allows 5/10/20) - needed so the size
        // filter can find large orders that sit deeper than the top N levels shown by default.
        o.UpdateInterval = 100;
    };
}
