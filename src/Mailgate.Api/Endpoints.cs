using System.Threading.RateLimiting;
using Mailgate.Core.Sites;
using Mailgate.Core.Submission;
using Mailgate.Core.Webhooks;
using System.Text;
using Microsoft.AspNetCore.Mvc;

namespace Mailgate.Api;

public sealed record AcceptedResponse(Guid Id, string Status);

/// <summary>The body of a 422 answer. Documentation type: the real body is standard problem details plus the reason.</summary>
public sealed record SuppressedProblem(string? Type, string? Title, int? Status, string Reason);

public sealed record StatusResponse(
    Guid Id,
    string Status,
    int Attempts,
    string? Provider,
    DateTimeOffset? SentAt,
    string? LastError,
    string? Delivery,
    string? DeliveryDetail,
    DateTimeOffset? DeliveryUpdatedAt,
    IReadOnlyList<RecipientStatusResponse> Recipients);

/// <summary>One recipient, in request order (send-api.md API-021). It deliberately has no address.</summary>
public sealed record RecipientStatusResponse(
    string Kind,
    bool Suppressed,
    string? Delivery,
    string? DeliveryDetail,
    DateTimeOffset? DeliveryUpdatedAt);

/// <summary>Finds the calling site from its X-Api-Key header. It only identifies; endpoints decide what to do without a site.</summary>
public sealed class SiteResolutionMiddleware(RequestDelegate next, ILogger<SiteResolutionMiddleware> logger)
{
    public const string HeaderName = "X-Api-Key";
    public const string ItemKey = "mailgate.site";

    public Task InvokeAsync(HttpContext context, SiteDirectory directory)
    {
        var site = directory.Authenticate(context.Request.Headers[HeaderName].FirstOrDefault());
        if (site is not null && !IsAllowedFromHere(site, context))
        {
            // A real key, used from the wrong place: answer exactly like an unknown key (401) so nothing is revealed,
            // and say so in the log (site and address only, never the key).
            logger.LogWarning(
                "A key for site {Site} was refused: caller {Address} is not in that site's allowed networks",
                site.Id,
                context.Connection.RemoteIpAddress?.ToString() ?? "local");
            site = null;
        }

        if (site is not null)
        {
            context.Items[ItemKey] = site;
        }

        return next(context);
    }

    /// <summary>A site with no network list works from anywhere the global rules allow. One with a list needs a caller inside it.</summary>
    private static bool IsAllowedFromHere(Site site, HttpContext context) =>
        site.AllowedNetworks is null
        || (context.Connection.RemoteIpAddress is { } address && site.AllowedNetworks.Contains(address));
}

public static class Endpoints
{
    private const int UnauthenticatedRequestsPerMinute = 30;
    private const int WebhookRequestsPerMinute = 300;
    private const int AdminRequestsPerMinute = 120;

    /// <summary>One window per site (its own limit); callers without a valid key share a small window per address.</summary>
    public static PartitionedRateLimiter<HttpContext> CreateRateLimiter() =>
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
            context.Request.Path.StartsWithSegments("/webhooks")
                ? RateLimitPartition.GetFixedWindowLimiter(
                    "webhook:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"), _ => Window(WebhookRequestsPerMinute))
            : context.Request.Path.StartsWithSegments(AdminSetup.PathBase)
                ? RateLimitPartition.GetFixedWindowLimiter(
                    "admin:" + (context.Connection.RemoteIpAddress?.ToString() ?? "unknown"), _ => Window(AdminRequestsPerMinute))
            : context.Items[SiteResolutionMiddleware.ItemKey] is Site site
                ? RateLimitPartition.GetFixedWindowLimiter($"site:{site.Id}:{site.RatePerMinute}", _ => Window(site.RatePerMinute))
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

        v1.MapPost("/emails", async (
            HttpContext http,
            SendEmailRequest body,
            EmailSubmissionService service,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            CancellationToken ct) =>
        {
            var result = await service.SubmitAsync(CurrentSite(http), body, idempotencyKey, ct);
            return result switch
            {
                SubmissionResult.Accepted accepted => Results.Accepted($"/v1/emails/{accepted.Id}", new AcceptedResponse(accepted.Id, "Queued")),
                SubmissionResult.Replayed replayed => ReplayedResponse(http, replayed),
                SubmissionResult.Suppressed suppressed => Results.Problem(
                    statusCode: StatusCodes.Status422UnprocessableEntity,
                    title: "The recipient is suppressed and will not be mailed.",
                    extensions: new Dictionary<string, object?> { ["reason"] = suppressed.Reason.ToString() }),
                SubmissionResult.Rejected rejected => Results.ValidationProblem(
                    rejected.Errors.ToDictionary(e => e.Key, e => new[] { e.Value })),
                _ => throw new InvalidOperationException("Unknown submission result."),
            };
        })
        .WithName("sendEmail")
        .WithTags("Emails")
        .WithSummary("Queue an email for sending")
        .WithDescription(
            "Hands one message to mailgate. A 202 means it was queued, not delivered; follow it with getEmailStatus. " +
            "Give a subject and an HTML body, a text body or both; or give template (the name of one of the site's templates in mailgate) " +
            "and values (an object of text, numbers or true/false for its {{name}} placeholders) instead. " +
            "to is one address or an array; cc and bcc are arrays; at most 50 addresses in all, none twice. " +
            "attachments is an array of up to 32 files {filename, contentType, content (base64)}, at most 10 MB together once decoded, " +
            "each with an allowed extension (such as pdf, png, csv, zip); the whole request may be up to 15 MB (413 above that). " +
            "Suppressed addresses are left out and shown in the status; 422 only when no to address is left. " +
            "Send an Idempotency-Key (1 to 128 visible ASCII characters) so a repeated request returns the original message " +
            "(answer header Idempotent-Replayed: true) instead of sending twice. 422 means every to address is on the suppression list. " +
            "429 (rate limit) has an empty body.")
        .Produces<AcceptedResponse>(StatusCodes.Status202Accepted)
        .ProducesValidationProblem(StatusCodes.Status400BadRequest)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status413PayloadTooLarge)
        .Produces<SuppressedProblem>(StatusCodes.Status422UnprocessableEntity, "application/problem+json")
        .Produces(StatusCodes.Status429TooManyRequests);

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
                    status.DeliveryUpdatedAt,
                    (status.Recipients ?? [])
                        .Select(r => new RecipientStatusResponse(r.Kind.ToString(), r.Suppressed, r.Delivery?.ToString(), r.DeliveryDetail, r.DeliveryUpdatedAt))
                        .ToList()));
        })
        .WithName("getEmailStatus")
        .WithTags("Emails")
        .WithSummary("Read what happened to a message")
        .WithDescription(
            "Returns the status, attempts, provider and last error of a message this site sent, plus what the provider later reported " +
            "(delivery, deliveryDetail, deliveryUpdatedAt), and the same for each recipient in recipients, in request order (to, cc, bcc), " +
            "with its kind and whether it was left out as suppressed. It never returns an address, the subject or the body. " +
            "Another site's message and an unknown id both answer 404. 429 (rate limit) has an empty body.")
        .Produces<StatusResponse>(StatusCodes.Status200OK)
        .ProducesProblem(StatusCodes.Status401Unauthorized)
        .Produces(StatusCodes.Status404NotFound)
        .Produces(StatusCodes.Status429TooManyRequests);

        return app;
    }

    /// <summary>
    /// Where providers report what happened to a message. No API key: each provider is verified by its own receiver
    /// (shared secret or signature). Providers retry anything that is not 200, so a server error is deliberate when storage fails.
    /// </summary>
    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/webhooks/{provider}", async (
            string provider,
            HttpContext http,
            Mailgate.Core.Providers.ProviderRoster roster,
            DeliveryEventProcessor processor,
            TimeProvider time,
            ILoggerFactory loggers,
            CancellationToken ct) =>
        {
            // Only a stored, readable provider with a webhook secret has a receiver (PRV-016); changes apply to the next call.
            var receiver = roster.FindReceiver(provider);
            if (receiver is null)
            {
                return Results.NotFound();
            }

            var logger = loggers.CreateLogger("Mailgate.Webhooks");
            using var reader = new StreamReader(http.Request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct);
            var headers = http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);

            switch (receiver.Receive(new WebhookRequest(headers, body, time.GetUtcNow())))
            {
                case WebhookOutcome.Events events:
                    var summary = await processor.ProcessAsync(events.Items, ct);
                    logger.LogInformation(
                        "Webhook {Provider}: {Events} events, {Matched} matched a message, {Suppressed} addresses suppressed",
                        receiver.Provider, summary.Events, summary.Matched, summary.Suppressed);
                    return Results.Ok(new { events = summary.Events });

                case WebhookOutcome.Malformed:
                    logger.LogWarning("Webhook {Provider}: the body could not be read", receiver.Provider);
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The webhook body could not be read.");

                default:
                    logger.LogWarning("Webhook {Provider}: verification failed", receiver.Provider);
                    return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Verification failed.");
            }
        }).ExcludeFromDescription();

        return app;
    }

    private static IResult ReplayedResponse(HttpContext http, SubmissionResult.Replayed replayed)
    {
        http.Response.Headers["Idempotent-Replayed"] = "true";
        return Results.Accepted($"/v1/emails/{replayed.Id}", new AcceptedResponse(replayed.Id, "Queued"));
    }

    private static Site CurrentSite(HttpContext http) => (Site)http.Items[SiteResolutionMiddleware.ItemKey]!;
}
