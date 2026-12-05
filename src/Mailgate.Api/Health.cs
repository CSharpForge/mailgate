using Mailgate.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Mailgate.Api;

/// <summary>Is mailgate able to do its job right now? Today that means: can it reach its database.</summary>
public interface IReadinessCheck
{
    Task<bool> IsReadyAsync(CancellationToken ct = default);
}

public sealed class SqlReadinessCheck(IDbContextFactory<MailgateDbContext> factory) : IReadinessCheck
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);

    public async Task<bool> IsReadyAsync(CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Limit);
        try
        {
            await using var context = factory.CreateDbContext();
            return await context.Database.CanConnectAsync(timeout.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Any failure (including the timeout) means "not ready"; the details stay out of the answer.
            return false;
        }
    }
}

public static class HealthEndpoint
{
    /// <summary>The container health check. Answers only "ok" or "unavailable".</summary>
    public static IEndpointRouteBuilder MapHealthEndpoint(this IEndpointRouteBuilder app)
    {
        app.MapGet("/healthz", async (IReadinessCheck check, CancellationToken ct) =>
            await check.IsReadyAsync(ct)
                ? Results.Text("""{"status":"ok"}""", "application/json")
                : Results.Text("""{"status":"unavailable"}""", "application/json", statusCode: StatusCodes.Status503ServiceUnavailable))
            .ExcludeFromDescription();
        return app;
    }
}
