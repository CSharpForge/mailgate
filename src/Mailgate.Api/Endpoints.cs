using System.Threading.RateLimiting;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;

namespace Mailgate.Api;

public sealed record AcceptedResponse(Guid Id, string Status);

public sealed record StatusResponse(
    Guid Id,
    string Status,
    int Attempts,
    string? Provider,
    DateTimeOffset? SentAt,
    string? LastError,
    string? Delivery,
    string? DeliveryDetail,
    DateTimeOffset? DeliveryUpdatedAt);

/// <summary>Finds the calling site from its X-Api-Key header. It only identifies; endpoints decide what to do without a site.</summary>
public sealed class SiteResolutionMiddleware(RequestDelegate next)
{
    public const string HeaderName = "X-Api-Key";
    public const string ItemKey = "mailgate.site";

    public Task InvokeAsync(HttpContext context, ApiKeyAuthenticator authenticator)
    {
        var site = authenticator.Authenticate(context.Request.Headers[HeaderName].FirstOrDefault());
        if (site is not null)
        {
            context.Items[ItemKey] = site;
        }

        return next(context);
    }
}

public static class Endpoints
{
    private const int UnauthenticatedRequestsPerMinute = 30;

    /// <summary>One window per site (its own limit); callers without a valid key share a small window per address.</summary>
    public static PartitionedRateLimiter<HttpContext> CreateRateLimiter() =>
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
            context.Items[SiteResolutionMiddleware.ItemKey] is Site site
                ? RateLimitPartition.GetFixedWindowLimiter("site:" + site.Id, _ => Window(site.RatePerMinute))
                : RateLimitPartition.GetFixedWindowLimiter(
                    "anonymous:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"),
                    _ => Window(UnauthenticatedRequestsPerMinute)));

    private static FixedWindowRateLimiterOptions Window(int permits) => new()
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0,
    };

    public static IEndpointRouteBuilder MapEmailEndpoints(this IEndpointRouteBuilder app)
    {
        var v1 = app.MapGroup("/v1").AddEndpointFilter(async (context, next) =>
            context.HttpContext.Items[SiteResolutionMiddleware.ItemKey] is Site
                ? await next(context)
                : Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Missing or invalid API key."));

        v1.MapPost("/emails", async (HttpContext http, SendEmailRequest body, EmailSubmissionService service, CancellationToken ct) =>
        {
            var result = await service.SubmitAsync(CurrentSite(http), body, ct);
            return result switch
            {
                SubmissionResult.Accepted accepted => Results.Accepted($"/v1/emails/{accepted.Id}", new AcceptedResponse(accepted.Id, "Queued")),
                SubmissionResult.Suppressed suppressed => Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "The recipient is suppressed and will not be mailed.",
                    extensions: new Dictionary<string, object?> { ["reason"] = suppressed.Reason.ToString() }),
                SubmissionResult.Rejected rejected => Results.ValidationProblem(
                    rejected.Errors.ToDictionary(e => e.Key, e => new[] { e.Value })),
                _ => throw new InvalidOperationException("Unknown submission result."),
            };
        });

        v1.MapGet("/emails/{id:guid}", async (HttpContext http, Guid id, EmailSubmissionService service, CancellationToken ct) =>
        {
            var status = await service.GetStatusAsync(CurrentSite(http), id, ct);
            return status is null
                ? Results.NotFound()
                : Results.Ok(new StatusResponse(
                    status.Id,
                    status.Status.ToString(),
                    status.Attempts,
                    status.Provider,
                    status.SentAt,
                    status.LastError,
                    status.Delivery?.ToString(),
                    status.DeliveryDetail,
                    status.DeliveryUpdatedAt));
        });

        return app;
    }

    private static Site CurrentSite(HttpContext http) => (Site)http.Items[SiteResolutionMiddleware.ItemKey]!;
}
