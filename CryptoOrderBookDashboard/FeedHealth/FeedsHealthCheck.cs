using System.Text.Json;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CryptoOrderBookDashboard.FeedHealth;

// /health: Unhealthy (HTTP 503) if any feed is stale or down; Degraded (200) while feeds are still
// connecting or syncing (startup, a normal reconnect); otherwise Healthy (200).
public sealed class FeedsHealthCheck(FeedHealthRegistry registry) : IHealthCheck
{
    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var feeds = registry.EvaluateAll();
        var data = feeds.ToDictionary(
            f => f.Name,
            f => (object)new
            {
                group = f.Group,
                kind = f.Kind.ToString(),
                connection = f.Connection.ToString(),
                state = f.Health.State.ToString(),
                lastMessageAgeSeconds = f.Health.Age is { } age ? Math.Round(age.TotalSeconds, 1) : (double?)null,
                reason = f.Health.Reason,
            });

        var problems = feeds.Where(f => f.Health.IsProblem).ToList();
        if (problems.Count > 0)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy(
                $"{problems.Count} of {feeds.Count} feed(s) stale or down: {string.Join(", ", problems.Select(p => p.Name))}",
                data: data));
        }

        var degraded = feeds.Count(f => f.Health.State == FeedHealthState.Degraded);
        return Task.FromResult(degraded > 0
            ? HealthCheckResult.Degraded($"{degraded} of {feeds.Count} feed(s) connecting or syncing", data: data)
            : HealthCheckResult.Healthy($"{feeds.Count} feed(s) healthy", data));
    }

    // JSON body for /health, with every feed's state.
    public static Task WriteResponseAsync(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var body = new
        {
            status = report.Status.ToString(),
            checkedAtUtc = DateTime.UtcNow,
            checks = report.Entries.ToDictionary(
                e => e.Key,
                e => new { status = e.Value.Status.ToString(), description = e.Value.Description, feeds = e.Value.Data }),
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(body, new JsonSerializerOptions { WriteIndented = true }));
    }
}
